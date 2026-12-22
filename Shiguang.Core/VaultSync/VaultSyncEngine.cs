using System.Security.Cryptography;
using System.Text.Json;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;

namespace Shiguang.Core.VaultSync;

/// <summary>
/// Vault WebDAV sync engine (P1 MVP, decision pack 2026-12-17):
/// per-device snapshot shards + entry-level merge after download.
/// Reuses the diary-sync transport (<see cref="IWebDavClient"/>,
/// shared credential custody and request gate at the coordinator
/// layer) but none of its merge semantics — concurrent losers are
/// retained, delete-vs-edit keeps the edit, tombstones never
/// expire. Runs only inside an unlocked vault session; every
/// failure before the atomic apply leaves local data untouched
/// (fail-closed — a broken/hostile server can stall sync, never
/// clear the vault).
/// </summary>
public sealed class VaultSyncEngine
{
    private const int MaxShardBytes = 16 * 1024 * 1024;
    private const int MaxEntriesPerSnapshot = 100_000;
    private const int MaxBlobBytes = 4 * 1024 * 1024;
    private const int MaxAncestors = 100_000;

    private readonly IWebDavClient _client;
    private readonly IVaultSyncLocalStore _store;
    private readonly IPasswordVaultRepository _repository;
    private readonly IVaultSession _session;
    private readonly SemaphoreSlim _roundLock = new(1, 1);

    /// <summary>
    /// One shard for the merge: either freshly downloaded, or
    /// synthesized from the local shard cache when the listing
    /// ETag is unchanged (<see cref="FromCache"/> — header,
    /// meta candidate and ack only; entries/conflicts are
    /// already merged locally and must not be re-fed).
    /// </summary>
    private sealed record DownloadedShard(
        VaultShardDto Shard, string RawHash, string? ETag,
        bool FromCache = false,
        IReadOnlyDictionary<string, long>? CachedAck = null,
        long CachedLogicalClock = 0);

    private sealed record ShardListing(IReadOnlyList<WebDavResourceEntry>? Entries);

    private sealed class DownloadedShards(bool directoryExists) : List<DownloadedShard>
    {
        public bool DirectoryExists { get; } = directoryExists;
    }

    public VaultSyncEngine(
        IWebDavClient client,
        IVaultSyncLocalStore store,
        IPasswordVaultRepository repository,
        IVaultSession session)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    // ---- assessment (headers only, no key needed) ----

    /// <summary>
    /// Reads shard headers from the server: which vault(s) live
    /// there, at what meta generation. Used before enable (foreign
    /// check), on the create page (join availability), and by join.
    /// </summary>
    public async Task<VaultSyncServerAssessment> AssessServerAsync(
        CancellationToken cancellationToken = default) =>
        (await AssessServerCoreAsync(cancellationToken).ConfigureAwait(false)).Assessment;

    /// <summary>
    /// Assessment plus the shards it downloaded, so join/enable
    /// can validate and merge the SAME bytes instead of
    /// downloading every shard three times (assess → dry-run →
    /// formal round; 2026-12-21 first-sync perf pass). Reusing
    /// the validated bytes is also the safer order: what was
    /// dry-run checked is exactly what gets applied.
    /// </summary>
    public async Task<VaultSyncServerAssessment> AssessServerAfterAsync(
        Func<Task> beforeDownload, CancellationToken cancellationToken) =>
        (await AssessServerCoreAsync(cancellationToken, beforeDownload).ConfigureAwait(false)).Assessment;

    private async Task<(VaultSyncServerAssessment Assessment,
        DownloadedShards Shards)> AssessServerCoreAsync(
        CancellationToken cancellationToken, Func<Task>? beforeDownload = null)
    {
        var listing = await PrepareListingAsync(beforeDownload, cancellationToken).ConfigureAwait(false);
        var shards = await DownloadShardHeadersAsync(null, null, cancellationToken, listing)
            .ConfigureAwait(false);
        var fingerprints = shards.Select(s => s.Shard.VaultFingerprint)
            .Distinct(StringComparer.Ordinal).ToList();
        var maxMetaGeneration = shards.Count == 0 ? 0 : shards.Max(s => s.Shard.MetaGeneration);
        var candidates = shards
            .Where(s => s.Shard.MetaGeneration == maxMetaGeneration)
            .GroupBy(s => VaultSyncCrypto.ComputeMetaHash(s.Shard.Meta), StringComparer.Ordinal)
            .Select(g => g.First().Shard.Meta)
            .ToList();
        return (new VaultSyncServerAssessment(
            shards.Count > 0, fingerprints, maxMetaGeneration, shards.Count, candidates),
            shards);
    }

    // ---- enable / disable ----

    /// <summary>
    /// Turns vault sync on for the existing local vault after the
    /// disclosure + master-password re-entry (the caller shows the
    /// disclosure and weak-password warning first). Refuses when
    /// the server holds a different vault — that path is
    /// keep-local or explicit destroy-and-join, never a merge.
    /// </summary>
    public async Task<VaultSyncResult> EnableAsync(
        string masterPassword, CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (meta, vaultKey) = await RequireUnlockedMetaAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                VerifyMasterPassword(meta, masterPassword, vaultKey);
                var fingerprint = VaultSyncCrypto.ComputeFingerprint(vaultKey);
                var (assessment, prefetchedShards) = await AssessServerCoreAsync(
                    cancellationToken).ConfigureAwait(false);
                if (assessment.Fingerprints.Any(f => f != fingerprint))
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.ForeignVault, "server-holds-different-vault");
                }

                var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
                var deviceId = state.Get(VaultSyncKeys.DeviceId) ?? NewDeviceId();
                var localMetaHash = VaultSyncCrypto.ComputeMetaHash(VaultMetaDto.FromRecord(meta));
                var kv = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [VaultSyncKeys.Enabled] = "1",
                    [VaultSyncKeys.DeviceId] = deviceId,
                };
                if (assessment.HasServerVault)
                {
                    // Same vault already on the server. If the metas
                    // differ we cannot know which side changed the
                    // password, so record the local hash as the
                    // synced base: the tie surfaces as a meta
                    // conflict for the user to adjudicate instead of
                    // silently reverting someone's new password.
                    kv[VaultSyncKeys.MetaGeneration] =
                        assessment.MaxMetaGeneration.ToString();
                    kv[VaultSyncKeys.MetaHash] = localMetaHash;
                }
                else if (state.Get(VaultSyncKeys.MetaHash) is null)
                {
                    kv[VaultSyncKeys.MetaGeneration] = "1";
                    kv[VaultSyncKeys.MetaHash] = localMetaHash;
                }

                await _store.SetKvAsync(kv, cancellationToken).ConfigureAwait(false);
                return await SyncRoundLockedAsync(prefetchedShards, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(vaultKey);
            }
        }
        finally
        {
            _roundLock.Release();
        }
    }

    /// <summary>
    /// Turns the opt-in off locally. The server copy remains
    /// (deleting it is P2; the disclosure says so).
    /// </summary>
    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        await _store.SetKvAsync(
            new Dictionary<string, string?> { [VaultSyncKeys.Enabled] = null },
            cancellationToken).ConfigureAwait(false);
    }

    // ---- join ----

    /// <summary>
    /// New-device join: pull meta, verify the master password
    /// unwraps it, create the local vault from it, pull entries.
    /// Local vault must not exist. When concurrent password
    /// changes left several meta candidates and more than one
    /// unwraps with the given password, the caller must pass
    /// <paramref name="chosenMetaHash"/> — never a silent pick.
    /// </summary>
    public async Task<VaultSyncResult> JoinAsync(
        string masterPassword,
        string? chosenMetaHash = null,
        CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _session.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_session.HasVault)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.ForeignVault, "local-vault-exists");
            }

            return await JoinLockedAsync(masterPassword, chosenMetaHash, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _roundLock.Release();
        }
    }

    /// <summary>
    /// Explicit destroy-local-and-join for the异指纹 case. The UI
    /// must have shown the destructive confirmation + export hint;
    /// this wipes the local vault and sync state, mints a fresh
    /// device id (the old identity may have published a shard of
    /// the destroyed vault), then joins the server vault.
    /// Destruction requires re-entering the LOCAL master password
    /// (should-fix: an unlocked-but-unattended session must not be
    /// enough to wipe the vault), and the server payloads are
    /// fully dry-run validated before anything is wiped (M4) —
    /// a wrong password or a corrupt server copy must not cost
    /// the local vault.
    /// </summary>
    public async Task<VaultSyncResult> DestroyLocalAndJoinAsync(
        string masterPassword,
        string localMasterPassword,
        string? chosenMetaHash = null,
        CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _session.InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_session.HasVault)
            {
                var (localMeta, localKey) = await RequireUnlockedMetaAsync(
                    cancellationToken).ConfigureAwait(false);
                try
                {
                    VerifyMasterPassword(localMeta, localMasterPassword, localKey);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(localKey);
                }
            }

            // Validate the server side BEFORE destroying anything.
            var (metaDto, vaultKey, metaGeneration, prefetchedShards) =
                await UnwrapServerMetaAsync(
                masterPassword, chosenMetaHash, cancellationToken).ConfigureAwait(false);
            try
            {
                await _store.ApplyAsync(
                    new VaultSyncApply { WipeVaultFirst = true }, cancellationToken)
                    .ConfigureAwait(false);
                _session.ResetAfterDestroy();
                return await AdoptAndSyncLockedAsync(
                    metaDto, vaultKey, metaGeneration, prefetchedShards, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(vaultKey);
            }
        }
        finally
        {
            _roundLock.Release();
        }
    }

    private async Task<VaultSyncResult> JoinLockedAsync(
        string masterPassword, string? chosenMetaHash, CancellationToken cancellationToken)
    {
        var (metaDto, vaultKey, metaGeneration, prefetchedShards) =
            await UnwrapServerMetaAsync(
            masterPassword, chosenMetaHash, cancellationToken).ConfigureAwait(false);
        try
        {
            return await AdoptAndSyncLockedAsync(
                metaDto, vaultKey, metaGeneration, prefetchedShards, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultKey);
        }
    }

    private async Task<(VaultMetaDto Meta, byte[] VaultKey, long MetaGeneration,
        DownloadedShards Shards)>
        UnwrapServerMetaAsync(
            string masterPassword, string? chosenMetaHash, CancellationToken cancellationToken)
    {
        var (assessment, shards) = await AssessServerCoreAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!assessment.HasServerVault)
        {
            throw new VaultSyncException(VaultSyncErrorKind.NoServerVault, "no-shards");
        }

        if (assessment.Fingerprints.Count > 1)
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.ForeignVault, "server-holds-multiple-vaults");
        }

        var successes = new List<(VaultMetaDto Meta, byte[] Key)>();
        foreach (var candidate in assessment.MetaCandidates)
        {
            if (chosenMetaHash is not null
                && VaultSyncCrypto.ComputeMetaHash(candidate) != chosenMetaHash)
            {
                continue;
            }

            // KDF bounds BEFORE any Argon2 derivation on server data.
            var boundsError = VaultSyncCrypto.ValidateServerMeta(candidate);
            if (boundsError is not null)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.KdfOutOfBounds, boundsError);
            }

            if (!VaultKdfParameters.TryParse(candidate.KdfParameters, out var parameters)
                || parameters is null)
            {
                throw new VaultSyncException(VaultSyncErrorKind.KdfOutOfBounds, "kdf-parse");
            }

            var key = VaultCrypto.Unlock(
                new VaultKeyMaterial(
                    parameters, candidate.WrappedVaultKey, candidate.VerificationBlob),
                masterPassword);
            if (key is not null)
            {
                // The unwrapped key must be the vault the header claims.
                if (VaultSyncCrypto.ComputeFingerprint(key) != assessment.Fingerprints[0])
                {
                    CryptographicOperations.ZeroMemory(key);
                    throw new VaultSyncException(
                        VaultSyncErrorKind.Tampered, "meta-fingerprint-mismatch");
                }

                successes.Add((candidate, key));
            }
        }

        if (successes.Count == 0)
        {
            throw new VaultSyncException(VaultSyncErrorKind.WrongPassword, "unwrap-failed");
        }

        if (successes.Count > 1)
        {
            foreach (var (_, key) in successes)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            throw new VaultSyncException(
                VaultSyncErrorKind.MetaConflict, "ambiguous-meta-candidates");
        }

        var (chosenMeta, chosenKey) = successes[0];
        try
        {
            // M4 dry-run: authenticate + semantically validate
            // EVERY shard payload before the caller wipes the
            // local vault or creates a new one. A corrupt server
            // copy must surface here, while local data is still
            // intact — not after destruction. The bytes checked
            // are the assessment's own download, handed to the
            // formal round afterwards (no re-download).
            DryRunValidateServerPayloads(
                shards, chosenKey, assessment.Fingerprints[0]);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(chosenKey);
            throw;
        }

        return (chosenMeta, chosenKey, assessment.MaxMetaGeneration, shards);
    }

    private static void DryRunValidateServerPayloads(
        DownloadedShards shards, byte[] vaultKey, string fingerprint)
    {
        var snapshotKey = VaultSyncCrypto.DeriveSnapshotKey(vaultKey);
        var entryHashKey = VaultSyncCrypto.DeriveEntryHashKey(vaultKey);
        try
        {
            if (shards.Count == 0)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.NoServerVault, "shards-vanished");
            }

            foreach (var downloaded in shards)
            {
                var shard = downloaded.Shard;
                if (shard.VaultFingerprint != fingerprint)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.ForeignVault,
                        "shard-fingerprint-mismatch");
                }

                var boundsError = VaultSyncCrypto.ValidateServerMeta(shard.Meta);
                if (boundsError is not null)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.KdfOutOfBounds, boundsError);
                }

                var payload = DecryptPayload(shard, snapshotKey);
                ValidatePayload(payload, entryHashKey, vaultKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(snapshotKey);
            CryptographicOperations.ZeroMemory(entryHashKey);
        }
    }

    private async Task<VaultSyncResult> AdoptAndSyncLockedAsync(
        VaultMetaDto metaDto, byte[] vaultKey, long metaGeneration,
        DownloadedShards prefetchedShards,
        CancellationToken cancellationToken)
    {
        var metaRecord = metaDto.ToRecord();
        await _store.ApplyAsync(
            new VaultSyncApply
            {
                Meta = metaRecord,
                Kv = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [VaultSyncKeys.Enabled] = "1",
                    [VaultSyncKeys.DeviceId] = NewDeviceId(),
                    [VaultSyncKeys.MetaGeneration] = metaGeneration.ToString(),
                    [VaultSyncKeys.MetaHash] = VaultSyncCrypto.ComputeMetaHash(metaDto),
                },
            },
            cancellationToken).ConfigureAwait(false);
        await _session.AdoptJoinedVaultAsync(
            metaRecord, vaultKey.ToArray(), cancellationToken).ConfigureAwait(false);
        return await SyncRoundLockedAsync(prefetchedShards, cancellationToken)
            .ConfigureAwait(false);
    }

    // ---- sync round ----

    /// <summary>
    /// One pull-merge-publish round. Requires the opt-in and an
    /// unlocked session — locked vaults never background-merge.
    /// </summary>
    public Task<VaultSyncResult> SyncNowAsync(CancellationToken cancellationToken = default) =>
        SyncAfterAsync(null, cancellationToken);

    public async Task<VaultSyncResult> SyncAfterAsync(
        Func<Task>? beforeDownload, CancellationToken cancellationToken)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!state.Enabled)
            {
                throw new VaultSyncException(VaultSyncErrorKind.Disabled, "opt-in-off");
            }

            ShardListing? listing = null;
            if (beforeDownload is not null && _session.IsUnlocked)
            {
                listing = await PrepareListingAsync(beforeDownload, cancellationToken).ConfigureAwait(false);
            }
            return await SyncRoundLockedAsync(null, cancellationToken, listing).ConfigureAwait(false);
        }
        finally
        {
            _roundLock.Release();
        }
    }

    // Bounded retries when local rows/meta change mid-round (M3):
    // each attempt re-reconciles from fresh local state, so an
    // edit made during download merges instead of being
    // overwritten by Apply. Exhaustion aborts BEFORE apply —
    // local edits are never lost to a sync round.
    private const int MaxRoundAttempts = 3;

    private async Task<VaultSyncResult> SyncRoundLockedAsync(
        CancellationToken cancellationToken) =>
        await SyncRoundLockedAsync(null, cancellationToken).ConfigureAwait(false);

    private async Task<VaultSyncResult> SyncRoundLockedAsync(
        DownloadedShards? prefetchedShards,
        CancellationToken cancellationToken, ShardListing? prepared = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            // Prefetched (join/enable) shards serve the first
            // attempt only; a local-changed retry re-downloads
            // so it merges the server's current truth.
            var result = await SyncRoundAttemptAsync(
                attempt == 1 ? prefetchedShards : null, cancellationToken,
                attempt == 1 ? prepared : null)
                .ConfigureAwait(false);
            if (result is not null)
            {
                return result;
            }

            if (attempt >= MaxRoundAttempts)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.LocalChanged,
                    "local-changed-during-round");
            }
        }
    }

    /// <summary>One round attempt; null means local state moved mid-round — retry.</summary>
    private async Task<VaultSyncResult?> SyncRoundAttemptAsync(
        DownloadedShards? prefetchedShards,
        CancellationToken cancellationToken, ShardListing? prepared = null)
    {
        var (meta, vaultKey) = await RequireUnlockedMetaAsync(cancellationToken)
            .ConfigureAwait(false);
        var snapshotKey = VaultSyncCrypto.DeriveSnapshotKey(vaultKey);
        var entryHashKey = VaultSyncCrypto.DeriveEntryHashKey(vaultKey);
        try
        {
            var fingerprint = VaultSyncCrypto.ComputeFingerprint(vaultKey);
            var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var deviceId = state.Get(VaultSyncKeys.DeviceId) ?? NewDeviceId();
            var logicalClock = state.GetInt64(VaultSyncKeys.LogicalClock);

            // 1. Reconcile local rows into versions (baseline +
            //    edits made through any surface since last round).
            var rows = await _repository.ListAllEntriesAsync(cancellationToken)
                .ConfigureAwait(false);
            var localFingerprint = LocalStateFingerprint(rows, meta);
            var localVersions = ReconcileLocal(
                rows, state.EntryStates, deviceId, entryHashKey, ref logicalClock);

            // 2. Download + authenticate every shard. Any failure
            //    aborts before local state changes (fail-closed).
            //    Join/enable hand over their already-validated
            //    download; steady rounds skip other devices'
            //    shards whose listing ETag matches the last
            //    merged one (own shard always downloaded).
            var shards = prefetchedShards
                ?? await DownloadShardHeadersAsync(
                    state, deviceId, cancellationToken, prepared).ConfigureAwait(false);
            var remoteVersions = new List<VaultEntryVersionDto>();
            var remoteConflicts = new List<VaultConflictDto>();
            var ackVectors = new List<IReadOnlyDictionary<string, long>>();
            var highWaterWrites = new Dictionary<string, string?>(StringComparer.Ordinal);
            long ownServerGeneration = 0;
            var metaCandidates = new List<(long Generation, VaultMetaDto Meta)>();

            foreach (var downloaded in shards)
            {
                var shard = downloaded.Shard;
                var rawHash = downloaded.RawHash;
                if (shard.VaultFingerprint != fingerprint)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.ForeignVault,
                        "shard-fingerprint-mismatch");
                }

                var boundsError = VaultSyncCrypto.ValidateServerMeta(shard.Meta);
                if (boundsError is not null)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.KdfOutOfBounds, boundsError);
                }

                if (downloaded.FromCache)
                {
                    // ETag-unchanged other shard: contents were
                    // authenticated and merged in an earlier
                    // round. Feed only the meta candidate and
                    // ack vector — omitting the candidate would
                    // let DecideMeta's no-candidates branch
                    // silently clear a pending meta conflict.
                    metaCandidates.Add((shard.MetaGeneration, shard.Meta));
                    var cachedAck = new Dictionary<string, long>(
                        downloaded.CachedAck ?? new Dictionary<string, long>(),
                        StringComparer.Ordinal)
                    {
                        [shard.DeviceId] = shard.Generation,
                    };
                    ackVectors.Add(cachedAck);
                    logicalClock = Math.Max(
                        logicalClock, downloaded.CachedLogicalClock);
                    continue;
                }

                // Authenticate first, then the rollback high-water:
                // a tampered payload must classify as tamper, while
                // a genuine old shard (valid GCM, lower generation)
                // classifies as rollback. Both abort before merge.
                // M1: the OWN shard is authenticated exactly the
                // same way before its header meta is trusted — a
                // tampered own header (meta swapped under the same
                // device id) must fail AAD, never feed DecideMeta.
                var payload = DecryptPayload(shard, snapshotKey);
                ValidatePayload(payload, entryHashKey, vaultKey);
                metaCandidates.Add((shard.MetaGeneration, shard.Meta));

                if (shard.DeviceId == deviceId)
                {
                    ownServerGeneration = shard.Generation;
                    if (shard.Generation > state.GetInt64(VaultSyncKeys.Generation))
                    {
                        throw new VaultSyncException(
                            VaultSyncErrorKind.DeviceIdCollision,
                            "own-shard-generation-ahead");
                    }

                    continue; // own view is already local; don't re-merge it
                }

                CheckHighWater(state, shard, rawHash);
                highWaterWrites[VaultSyncKeys.HighWater(shard.DeviceId)] =
                    $"{shard.Generation}:{rawHash}";
                if (downloaded.ETag is not null
                    && !downloaded.ETag.StartsWith("W/", StringComparison.Ordinal))
                {
                    // Recorded in the same atomic apply as the
                    // merge below: next round may skip this shard
                    // while its (strong) ETag is unchanged. Weak
                    // ETags only promise semantic equivalence, so
                    // they never authorise a skip.
                    highWaterWrites[VaultSyncKeys.ShardCache(shard.DeviceId)] =
                        JsonSerializer.Serialize(
                            new VaultShardCacheDto
                            {
                                ETag = downloaded.ETag,
                                VaultFingerprint = shard.VaultFingerprint,
                                Generation = shard.Generation,
                                RawHash = rawHash,
                                MetaGeneration = shard.MetaGeneration,
                                Meta = shard.Meta,
                                Ack = new Dictionary<string, long>(
                                    payload.Ack, StringComparer.Ordinal),
                                LogicalClock = payload.LogicalClock,
                            },
                            VaultSyncJsonContext.Default.VaultShardCacheDto);
                }
                remoteVersions.AddRange(payload.Entries);
                remoteConflicts.AddRange(payload.Conflicts);
                var ack = new Dictionary<string, long>(payload.Ack, StringComparer.Ordinal)
                {
                    [shard.DeviceId] = shard.Generation,
                };
                ackVectors.Add(ack);
                logicalClock = Math.Max(logicalClock, payload.LogicalClock);
            }

            // 3. Merge (pure, order-independent).
            var merged = VaultSyncMerge.Merge(
                localVersions.Concat(remoteVersions),
                state.Conflicts.Concat(remoteConflicts),
                ackVectors,
                (entryId, winner, loser, kind) => VaultSyncCrypto.ComputeConflictId(
                    entryHashKey, entryId, winner, loser, kind));
            logicalClock = Math.Max(logicalClock, merged.LogicalClock);

            // Trivial-difference conflicts (only LastUsedAt moved —
            // opening/copying an entry re-encrypts its blob) are
            // auto-superseded so the inbox only holds real choices.
            var conflicts = AutoSupersedeTrivialConflicts(merged, vaultKey);

            // 4. Meta decision (master-password propagation).
            var metaDecision = DecideMeta(state, meta, metaCandidates, vaultKey);

            // 5. Atomic apply of the merged view.
            var ackMerged = new Dictionary<string, long>(merged.Ack, StringComparer.Ordinal);
            var kv = new Dictionary<string, string?>(highWaterWrites, StringComparer.Ordinal)
            {
                [VaultSyncKeys.DeviceId] = deviceId,
                [VaultSyncKeys.LogicalClock] = logicalClock.ToString(),
                [VaultSyncKeys.LastSyncAtUtc] =
                    DateTimeOffset.UtcNow.ToString("O"),
            };
            if (metaDecision.AdoptedMeta is { } adopted)
            {
                kv[VaultSyncKeys.MetaGeneration] = metaDecision.Generation.ToString();
                kv[VaultSyncKeys.MetaHash] =
                    VaultSyncCrypto.ComputeMetaHash(VaultMetaDto.FromRecord(adopted));
                kv[VaultSyncKeys.PendingMetaJson] = null;
                kv[VaultSyncKeys.PendingMetaGeneration] = null;
            }
            else if (metaDecision.Conflict && metaDecision.PendingRemoteMetas.Count > 0)
            {
                // M5: persist ALL candidates, not just the first —
                // a three-way concurrent password change must keep
                // every option adjudicable.
                kv[VaultSyncKeys.PendingMetaJson] =
                    VaultSyncPendingMeta.Serialize(metaDecision.PendingRemoteMetas);
                kv[VaultSyncKeys.PendingMetaGeneration] =
                    metaDecision.PendingRemoteGeneration.ToString();
            }
            else if (!metaDecision.Conflict)
            {
                kv[VaultSyncKeys.PendingMetaJson] = null;
                kv[VaultSyncKeys.PendingMetaGeneration] = null;
            }

            // M3: re-read local rows/meta immediately before
            // Apply. Anything edited while shards downloaded
            // (blob / DeletedAt / EntryType / meta hash) aborts
            // this attempt for a bounded retry that re-reconciles
            // the edit — Apply must never silently overwrite it.
            // A vault locked mid-round aborts outright.
            if (!_session.IsUnlocked)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Locked, "locked-during-round");
            }

            var freshRows = await _repository.ListAllEntriesAsync(cancellationToken)
                .ConfigureAwait(false);
            var freshMeta = await _repository.GetMetaAsync(cancellationToken)
                .ConfigureAwait(false);
            if (freshMeta is null
                || LocalStateFingerprint(freshRows, freshMeta) != localFingerprint)
            {
                return null;
            }

            var entryRows = BuildEntryRows(merged.Entries.Values, rows);
            await _store.ApplyAsync(
                new VaultSyncApply
                {
                    EntryRows = entryRows,
                    EntryStates = merged.Entries.Values.ToList(),
                    Conflicts = conflicts,
                    Kv = kv,
                    Meta = metaDecision.AdoptedMeta,
                },
                cancellationToken).ConfigureAwait(false);
            if (metaDecision.AdoptedMeta is { } adoptedMeta)
            {
                _session.ReplaceMeta(adoptedMeta);
                meta = adoptedMeta;
            }

            // 6. Publish own shard when anything changed.
            var publishMeta = VaultMetaDto.FromRecord(meta);
            var payloadDto = new VaultSnapshotPayloadDto
            {
                Entries = merged.Entries.Values
                    .OrderBy(v => v.EntryId.ToString(), StringComparer.Ordinal).ToList(),
                Conflicts = conflicts,
                Ack = ackMerged,
                LogicalClock = logicalClock,
            };
            var publishHash = ComputePublishHash(payloadDto, publishMeta, metaDecision.Generation);
            var published = false;
            // M1: own shard rolled back below the locally reserved
            // generation (server restored from backup) forces a
            // republish even when content is unchanged — otherwise
            // the stale shard would linger as this device's view.
            var ownShardRolledBack =
                ownServerGeneration < state.GetInt64(VaultSyncKeys.Generation);
            if (publishHash != state.Get(VaultSyncKeys.LastPublishedHash)
                || ownServerGeneration == 0
                || ownShardRolledBack)
            {
                // M3: never publish from a session locked mid-round.
                // The merged view is already applied locally; the
                // next unlock round republishes (LastPublishedHash
                // was not advanced).
                if (!_session.IsUnlocked)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.Locked, "locked-before-publish");
                }

                var generation = Math.Max(
                    state.GetInt64(VaultSyncKeys.Generation), ownServerGeneration) + 1;
                // Reserve the generation BEFORE the PUT: a crash
                // after PUT must never reuse it with other bytes
                // (same-generation-different-hash reads as tamper).
                await _store.SetKvAsync(
                    new Dictionary<string, string?>
                    {
                        [VaultSyncKeys.Generation] = generation.ToString(),
                    },
                    cancellationToken).ConfigureAwait(false);

                ackMerged[deviceId] = generation;
                payloadDto.Ack = ackMerged;
                var shard = new VaultShardDto
                {
                    Format = VaultSyncFormat.ShardV1,
                    VaultFingerprint = fingerprint,
                    DeviceId = deviceId,
                    Generation = generation,
                    MetaGeneration = metaDecision.Generation,
                    Meta = publishMeta,
                };
                shard.Payload = VaultSyncCrypto.EncryptWithAad(
                    snapshotKey,
                    JsonSerializer.SerializeToUtf8Bytes(
                        payloadDto, VaultSyncJsonContext.Default.VaultSnapshotPayloadDto),
                    VaultSyncCrypto.BuildHeaderAad(shard));
                var shardBytes = JsonSerializer.SerializeToUtf8Bytes(
                    shard, VaultSyncJsonContext.Default.VaultShardDto);

                if (!shards.DirectoryExists)
                {
                    await EnsureCollectionsAsync(cancellationToken).ConfigureAwait(false);
                }
                await PutShardAsync(deviceId, shardBytes, cancellationToken)
                    .ConfigureAwait(false);

                var afterKv = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [VaultSyncKeys.LastPublishedHash] = publishHash,
                };
                if (!metaDecision.Conflict)
                {
                    // My meta is now the synced base at this generation.
                    afterKv[VaultSyncKeys.MetaGeneration] =
                        metaDecision.Generation.ToString();
                    afterKv[VaultSyncKeys.MetaHash] =
                        VaultSyncCrypto.ComputeMetaHash(publishMeta);
                }

                await _store.SetKvAsync(afterKv, cancellationToken).ConfigureAwait(false);
                published = true;
            }

            return new VaultSyncResult(
                published,
                merged.Entries.Values.Count(v => !v.Deleted),
                conflicts.Count(c => c.State == VaultConflictState.Unresolved),
                merged.NewConflictCount,
                merged.DeleteVsEditCount,
                metaDecision.Conflict,
                metaDecision.AdoptedMeta is not null,
                DateTimeOffset.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            CryptographicOperations.ZeroMemory(snapshotKey);
            CryptographicOperations.ZeroMemory(entryHashKey);
        }
    }

    // ---- conflict / meta adjudication ----

    /// <summary>
    /// Resolves one inbox conflict. Keep-loser mints a new version
    /// descending from BOTH sides (so every device fast-forwards);
    /// keep-winner just marks the record. Caller triggers a sync
    /// round to publish the resolution.
    /// </summary>
    public async Task ResolveConflictAsync(
        string conflictId, bool keepLoser, CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (_, vaultKey) = await RequireUnlockedMetaAsync(cancellationToken)
                .ConfigureAwait(false);
            var entryHashKey = VaultSyncCrypto.DeriveEntryHashKey(vaultKey);
            try
            {
                var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
                var conflict = state.Conflicts.FirstOrDefault(c => c.ConflictId == conflictId)
                    ?? throw new VaultSyncException(
                        VaultSyncErrorKind.Tampered, "conflict-not-found");
                if (conflict.State != VaultConflictState.Unresolved)
                {
                    return;
                }

                var deviceId = state.Get(VaultSyncKeys.DeviceId) ?? NewDeviceId();
                var logicalClock = state.GetInt64(VaultSyncKeys.LogicalClock) + 1;
                conflict.State = keepLoser
                    ? VaultConflictState.ResolvedKeepLoser
                    : VaultConflictState.ResolvedKeepWinner;
                conflict.ResolutionDeviceId = deviceId;
                conflict.ResolvedLogicalClock = logicalClock;

                var apply = new VaultSyncApply
                {
                    Conflicts = [conflict],
                    Kv = new Dictionary<string, string?>
                    {
                        [VaultSyncKeys.LogicalClock] = logicalClock.ToString(),
                        // Force republish even if the entry set is unchanged.
                        [VaultSyncKeys.LastPublishedHash] = null,
                    },
                };

                if (keepLoser)
                {
                    var winner = state.EntryStates.FirstOrDefault(
                        v => v.EntryId == conflict.EntryId);
                    var loser = conflict.Loser;
                    var ancestors = new List<string>();
                    if (winner is not null)
                    {
                        ancestors.AddRange(winner.Ancestors);
                        ancestors.Add(winner.VersionId);
                    }

                    ancestors.AddRange(loser.Ancestors);
                    ancestors.Add(loser.VersionId);
                    var version = new VaultEntryVersionDto
                    {
                        EntryId = conflict.EntryId,
                        EntryType = loser.EntryType,
                        CipherBlob = loser.Deleted ? [] : loser.CipherBlob.ToArray(),
                        CreatedAt = loser.CreatedAt,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        Deleted = loser.Deleted,
                        ParentVersionId = winner?.VersionId,
                        Ancestors = ancestors.Distinct(StringComparer.Ordinal).ToList(),
                        LogicalClock = logicalClock,
                        DeviceId = deviceId,
                    };
                    version.VersionId = VaultSyncCrypto.ComputeVersionId(entryHashKey, version);
                    apply.EntryStates.Add(version);
                    var rows = await _repository.ListAllEntriesAsync(cancellationToken)
                        .ConfigureAwait(false);
                    apply.EntryRows.AddRange(BuildEntryRows([version], rows));
                }

                await _store.ApplyAsync(apply, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(vaultKey);
                CryptographicOperations.ZeroMemory(entryHashKey);
            }
        }
        finally
        {
            _roundLock.Release();
        }
    }

    /// <summary>
    /// Adjudicates a concurrent master-password change by meta
    /// hash (M5): the chosen candidate — mine or any of the
    /// persisted remote candidates — is republished at generation
    /// max+1 so every device converges on the user's pick.
    /// Never called implicitly; an unknown hash is refused.
    /// </summary>
    public async Task<VaultSyncResult> ResolveMetaConflictAsync(
        string chosenMetaHash, CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
            var pending = VaultSyncPendingMeta.Candidates(state);
            if (pending.Count == 0)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.MetaConflict, "no-pending-meta");
            }

            var pendingGeneration = state.GetInt64(VaultSyncKeys.PendingMetaGeneration);
            var (meta, vaultKey) = await RequireUnlockedMetaAsync(cancellationToken)
                .ConfigureAwait(false);
            try
            {
                var mine = VaultMetaDto.FromRecord(meta);
                var keepMine = VaultSyncCrypto.ComputeMetaHash(mine) == chosenMetaHash;
                var chosen = keepMine
                    ? mine
                    : pending.FirstOrDefault(
                        c => VaultSyncCrypto.ComputeMetaHash(c) == chosenMetaHash)
                      ?? throw new VaultSyncException(
                          VaultSyncErrorKind.MetaConflict, "unknown-meta-candidate");
                if (!keepMine)
                {
                    var boundsError = VaultSyncCrypto.ValidateServerMeta(chosen);
                    if (boundsError is not null)
                    {
                        throw new VaultSyncException(
                            VaultSyncErrorKind.KdfOutOfBounds, boundsError);
                    }

                    if (!VaultCrypto.MatchesVaultKey(chosen.VerificationBlob, vaultKey))
                    {
                        throw new VaultSyncException(
                            VaultSyncErrorKind.Tampered, "pending-meta-key-mismatch");
                    }
                }

                var newGeneration = Math.Max(
                    state.GetInt64(VaultSyncKeys.MetaGeneration), pendingGeneration) + 1;
                var chosenRecord = chosen.ToRecord();
                await _store.ApplyAsync(
                    new VaultSyncApply
                    {
                        Meta = keepMine ? null : chosenRecord,
                        Kv = new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            [VaultSyncKeys.MetaGeneration] = newGeneration.ToString(),
                            [VaultSyncKeys.MetaHash] =
                                VaultSyncCrypto.ComputeMetaHash(chosen),
                            [VaultSyncKeys.PendingMetaJson] = null,
                            [VaultSyncKeys.PendingMetaGeneration] = null,
                            [VaultSyncKeys.LastPublishedHash] = null,
                        },
                    },
                    cancellationToken).ConfigureAwait(false);
                if (!keepMine)
                {
                    _session.ReplaceMeta(chosenRecord);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(vaultKey);
            }

            return await SyncRoundLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _roundLock.Release();
        }
    }

    /// <summary>
    /// Mints a fresh device identity after a device-id collision
    /// (restored backup / cloned install). The old shard stays on
    /// the server as another device's view; tombstone/conflict
    /// merge makes that safe.
    /// </summary>
    public async Task ResetDeviceIdentityAsync(CancellationToken cancellationToken = default)
    {
        // Engine-layer unlock check (should-fix): identity reset
        // is a sync-state mutation, not a locked-session action.
        var (_, vaultKey) = await RequireUnlockedMetaAsync(cancellationToken)
            .ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(vaultKey);
        await _store.SetKvAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [VaultSyncKeys.DeviceId] = NewDeviceId(),
                [VaultSyncKeys.Generation] = "0",
                [VaultSyncKeys.LastPublishedHash] = null,
            },
            cancellationToken).ConfigureAwait(false);
    }

    // ---- internals ----

    private sealed record MetaDecision(
        long Generation,
        PasswordVaultMetaRecord? AdoptedMeta,
        bool Conflict,
        IReadOnlyList<VaultMetaDto> PendingRemoteMetas,
        long PendingRemoteGeneration);

    private MetaDecision DecideMeta(
        VaultSyncLocalState state,
        PasswordVaultMetaRecord localMeta,
        List<(long Generation, VaultMetaDto Meta)> remoteCandidates,
        byte[] vaultKey)
    {
        var syncedGeneration = state.GetInt64(VaultSyncKeys.MetaGeneration);
        var syncedHash = state.Get(VaultSyncKeys.MetaHash);
        var localDto = VaultMetaDto.FromRecord(localMeta);
        var localHash = VaultSyncCrypto.ComputeMetaHash(localDto);
        var localChanged = syncedHash is not null && localHash != syncedHash;
        var effectiveLocalGeneration = localChanged ? syncedGeneration + 1 : syncedGeneration;

        if (remoteCandidates.Count == 0)
        {
            return new MetaDecision(
                Math.Max(effectiveLocalGeneration, 1), null, false, [], 0);
        }

        var remoteGeneration = remoteCandidates.Max(c => c.Generation);
        var remoteMetas = remoteCandidates
            .Where(c => c.Generation == remoteGeneration)
            .GroupBy(c => VaultSyncCrypto.ComputeMetaHash(c.Meta), StringComparer.Ordinal)
            .Select(g => g.First().Meta)
            .ToList();

        if (remoteGeneration > effectiveLocalGeneration)
        {
            if (remoteMetas.Count > 1)
            {
                // Concurrent changes on other devices: prompt with
                // ALL candidates (M5), keep mine for now.
                return new MetaDecision(
                    effectiveLocalGeneration, null, true, remoteMetas, remoteGeneration);
            }

            var candidate = remoteMetas[0];
            if (VaultSyncCrypto.ComputeMetaHash(candidate) == localHash)
            {
                return new MetaDecision(remoteGeneration, null, false, [], 0);
            }

            // Adopt only after proving the meta wraps THIS vault key.
            if (!VaultCrypto.MatchesVaultKey(candidate.VerificationBlob, vaultKey))
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "remote-meta-key-mismatch");
            }

            return new MetaDecision(
                remoteGeneration, candidate.ToRecord(), false, [], 0);
        }

        if (remoteGeneration == effectiveLocalGeneration
            && remoteMetas.Any(m => VaultSyncCrypto.ComputeMetaHash(m) != localHash))
        {
            // Every distinct remote candidate that is not already
            // mine stays adjudicable (M5 three-way changes).
            var pending = remoteMetas
                .Where(m => VaultSyncCrypto.ComputeMetaHash(m) != localHash)
                .ToList();
            return new MetaDecision(
                effectiveLocalGeneration, null, true, pending, remoteGeneration);
        }

        return new MetaDecision(
            Math.Max(effectiveLocalGeneration, 1), null, false, [], 0);
    }

    private List<VaultEntryVersionDto> ReconcileLocal(
        IReadOnlyList<PasswordEntryRecord> rows,
        IReadOnlyList<VaultEntryVersionDto> states,
        string deviceId,
        byte[] entryHashKey,
        ref long logicalClock)
    {
        var stateById = states.ToDictionary(s => s.EntryId);
        var versions = new List<VaultEntryVersionDto>();
        var seen = new HashSet<Guid>();

        foreach (var row in rows)
        {
            seen.Add(row.Id);
            var deleted = row.DeletedAt is not null;
            if (!stateById.TryGetValue(row.Id, out var state))
            {
                // Baseline: first sight of this entry (sync just
                // enabled, or created while sync was off).
                var genesis = new VaultEntryVersionDto
                {
                    EntryId = row.Id,
                    EntryType = row.EntryType,
                    CipherBlob = deleted ? [] : row.CipherBlob.ToArray(),
                    CreatedAt = row.CreatedAt,
                    UpdatedAt = row.UpdatedAt,
                    Deleted = deleted,
                    ParentVersionId = null,
                    Ancestors = [],
                    LogicalClock = ++logicalClock,
                    DeviceId = deviceId,
                };
                genesis.VersionId = VaultSyncCrypto.ComputeVersionId(entryHashKey, genesis);
                versions.Add(genesis);
                continue;
            }

            var unchanged = state.Deleted == deleted
                && state.EntryType == row.EntryType
                && (deleted || state.CipherBlob.AsSpan().SequenceEqual(row.CipherBlob));
            if (unchanged)
            {
                versions.Add(state);
                continue;
            }

            var next = new VaultEntryVersionDto
            {
                EntryId = row.Id,
                EntryType = row.EntryType,
                CipherBlob = deleted ? [] : row.CipherBlob.ToArray(),
                CreatedAt = row.CreatedAt,
                UpdatedAt = row.UpdatedAt,
                Deleted = deleted,
                ParentVersionId = state.VersionId,
                Ancestors = [.. state.Ancestors, state.VersionId],
                LogicalClock = ++logicalClock,
                DeviceId = deviceId,
            };
            next.VersionId = VaultSyncCrypto.ComputeVersionId(entryHashKey, next);
            versions.Add(next);
        }

        // State without a row: hard-removed locally — tombstone it
        // rather than letting another device resurrect it silently.
        foreach (var state in states)
        {
            if (seen.Contains(state.EntryId))
            {
                continue;
            }

            if (state.Deleted)
            {
                versions.Add(state);
                continue;
            }

            var tombstone = new VaultEntryVersionDto
            {
                EntryId = state.EntryId,
                EntryType = state.EntryType,
                CipherBlob = [],
                CreatedAt = state.CreatedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
                Deleted = true,
                ParentVersionId = state.VersionId,
                Ancestors = [.. state.Ancestors, state.VersionId],
                LogicalClock = ++logicalClock,
                DeviceId = deviceId,
            };
            tombstone.VersionId = VaultSyncCrypto.ComputeVersionId(entryHashKey, tombstone);
            versions.Add(tombstone);
        }

        return versions;
    }

    private static List<PasswordEntryRecord> BuildEntryRows(
        IEnumerable<VaultEntryVersionDto> versions,
        IReadOnlyList<PasswordEntryRecord> existingRows)
    {
        var existingById = existingRows.ToDictionary(r => r.Id);
        var rows = new List<PasswordEntryRecord>();
        foreach (var version in versions)
        {
            existingById.TryGetValue(version.EntryId, out var existing);
            rows.Add(new PasswordEntryRecord
            {
                Id = version.EntryId,
                EntryType = version.EntryType,
                // Tombstones keep whatever blob the row already had
                // locally (sync payloads carry none); a fresh
                // tombstone row stores an empty blob.
                CipherBlob = version.Deleted
                    ? existing?.CipherBlob ?? []
                    : version.CipherBlob.ToArray(),
                CreatedAt = existing?.CreatedAt ?? version.CreatedAt,
                UpdatedAt = version.UpdatedAt,
                DeletedAt = version.Deleted ? version.UpdatedAt : null,
            });
        }

        return rows;
    }

    private List<VaultConflictDto> AutoSupersedeTrivialConflicts(
        VaultSyncMergeResult merged, byte[] vaultKey)
    {
        var conflicts = merged.Conflicts.Select(c => c.Clone()).ToList();
        foreach (var conflict in conflicts)
        {
            if (conflict.State != VaultConflictState.Unresolved
                || conflict.Kind != VaultConflictKind.ConcurrentEdit
                || !merged.Entries.TryGetValue(conflict.EntryId, out var winner)
                || winner.Deleted || conflict.Loser.Deleted)
            {
                continue;
            }

            try
            {
                var winnerPlain = VaultCrypto.Decrypt(vaultKey, winner.CipherBlob);
                var loserPlain = VaultCrypto.Decrypt(vaultKey, conflict.Loser.CipherBlob);
                try
                {
                    if (PayloadsEqualModuloLastUsed(winner.EntryType, winnerPlain, loserPlain))
                    {
                        conflict.State = VaultConflictState.Superseded;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(winnerPlain);
                    CryptographicOperations.ZeroMemory(loserPlain);
                }
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException
                                       or InvalidDataException)
            {
                // Undecryptable loser stays in the inbox — never
                // auto-discard what we cannot inspect.
            }
        }

        return conflicts;
    }

    private static bool PayloadsEqualModuloLastUsed(
        string entryType, byte[] a, byte[] b)
    {
        if (entryType == VaultEntryTypes.Login)
        {
            var pa = PasswordEntryPayload.Deserialize(a);
            var pb = PasswordEntryPayload.Deserialize(b);
            pa.LastUsedAt = null;
            pb.LastUsedAt = null;
            return pa.Serialize().AsSpan().SequenceEqual(pb.Serialize());
        }

        if (entryType == VaultEntryTypes.SshHost)
        {
            var pa = SshHostEntryPayload.Deserialize(a);
            var pb = SshHostEntryPayload.Deserialize(b);
            return pa.Serialize().AsSpan().SequenceEqual(pb.Serialize());
        }

        return a.AsSpan().SequenceEqual(b);
    }

    /// <summary>
    /// Lists the shards directory and downloads shard files
    /// concurrently (the shared request gate caps in-flight
    /// HTTP). When <paramref name="state"/> carries a merged
    /// ETag for another device and the listing still shows it,
    /// that shard is skipped — its contents are already merged
    /// locally, and the ETag was recorded in the same atomic
    /// apply as that merge. The own shard is never skipped:
    /// its generation/rollback checks must see current truth.
    /// Assessment/join pass no state and download everything.
    /// </summary>
    private async Task<DownloadedShards> DownloadShardHeadersAsync(
        VaultSyncLocalState? state, string? ownDeviceId,
        CancellationToken cancellationToken, ShardListing? prepared = null)
    {
        var listing = prepared ?? await PrepareListingAsync(null, cancellationToken).ConfigureAwait(false);
        if (listing.Entries is null)
        {
            return new DownloadedShards(directoryExists: false);
        }

        var allEntries = listing.Entries.Where(e => !e.IsCollection
                && e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var entries = new List<WebDavResourceEntry>();
        var cached = new DownloadedShards(directoryExists: true);
        foreach (var entry in allEntries)
        {
            var deviceId = entry.Name[..^".json".Length];
            var cache = state is not null
                && entry.ETag is not null
                && !entry.ETag.StartsWith("W/", StringComparison.Ordinal)
                && deviceId != ownDeviceId
                ? TryParseShardCache(state.Get(VaultSyncKeys.ShardCache(deviceId)))
                : null;
            if (cache is not null && cache.ETag == entry.ETag)
            {
                cached.Add(new DownloadedShard(
                    new VaultShardDto
                    {
                        Format = VaultSyncFormat.ShardV1,
                        VaultFingerprint = cache.VaultFingerprint,
                        DeviceId = deviceId,
                        Generation = cache.Generation,
                        MetaGeneration = cache.MetaGeneration,
                        Meta = cache.Meta,
                    },
                    cache.RawHash, cache.ETag,
                    FromCache: true, CachedAck: cache.Ack,
                    CachedLogicalClock: cache.LogicalClock));
            }
            else
            {
                entries.Add(entry);
            }
        }
        var slots = new DownloadedShard?[entries.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, entries.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var entry = entries[index];
                byte[] bytes;
                string? getETag;
                try
                {
                    var result = await _client.GetAsync(
                        $"{VaultSyncLayout.ShardsDirectory}/{entry.Name}", token)
                        .ConfigureAwait(false);
                    bytes = result.Content;
                    getETag = result.ETag;
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    return; // vanished between list and get; next round sees truth
                }
                catch (WebDavSyncException ex)
                {
                    throw Transport(ex);
                }

                if (bytes.Length > MaxShardBytes)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.Tampered, "shard-too-large");
                }

                VaultShardDto? shard;
                try
                {
                    shard = JsonSerializer.Deserialize(
                        bytes, VaultSyncJsonContext.Default.VaultShardDto);
                }
                catch (JsonException ex)
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.Tampered, "shard-unparseable", ex);
                }

                if (shard is null
                    || shard.Format != VaultSyncFormat.ShardV1
                    || string.IsNullOrWhiteSpace(shard.VaultFingerprint)
                    || shard.Generation < 1
                    || shard.MetaGeneration < 1
                    || entry.Name != shard.DeviceId + ".json")
                {
                    throw new VaultSyncException(
                        VaultSyncErrorKind.Tampered, "shard-header-invalid");
                }

                // 坚果云 GET carries no ETag; the PROPFIND
                // getetag is the skip token (same channel the
                // diary/accounting syncs already rely on).
                slots[index] = new DownloadedShard(
                    shard, SyncKeyDerivation.Sha256Hex(bytes),
                    getETag ?? entry.ETag);
            }).ConfigureAwait(false);
        cached.AddRange(slots.OfType<DownloadedShard>());
        return cached;
    }

    private static VaultShardCacheDto? TryParseShardCache(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            var cache = JsonSerializer.Deserialize(
                json, VaultSyncJsonContext.Default.VaultShardCacheDto);
            return cache is { Generation: >= 1, MetaGeneration: >= 1 }
                && !string.IsNullOrEmpty(cache.ETag)
                && !string.IsNullOrEmpty(cache.VaultFingerprint)
                ? cache
                : null;
        }
        catch (JsonException)
        {
            return null; // corrupt cache only costs a re-download
        }
    }

    private static void CheckHighWater(
        VaultSyncLocalState state, VaultShardDto shard, string rawHash)
    {
        var recorded = state.Get(VaultSyncKeys.HighWater(shard.DeviceId));
        if (recorded is null)
        {
            return;
        }

        var parts = recorded.Split(':', 2);
        if (parts.Length != 2 || !long.TryParse(parts[0], out var seenGeneration))
        {
            return;
        }

        if (shard.Generation < seenGeneration)
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.Rollback, "generation-went-backwards");
        }

        if (shard.Generation == seenGeneration && parts[1] != rawHash)
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.Rollback, "same-generation-different-bytes");
        }
    }

    private static VaultSnapshotPayloadDto DecryptPayload(
        VaultShardDto shard, byte[] snapshotKey)
    {
        byte[] plaintext;
        try
        {
            plaintext = VaultSyncCrypto.DecryptWithAad(
                snapshotKey, shard.Payload, VaultSyncCrypto.BuildHeaderAad(shard));
        }
        catch (CryptographicException ex)
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.Tampered, "payload-authentication-failed", ex);
        }

        try
        {
            return JsonSerializer.Deserialize(
                       plaintext, VaultSyncJsonContext.Default.VaultSnapshotPayloadDto)
                   ?? throw new VaultSyncException(
                       VaultSyncErrorKind.Tampered, "payload-empty");
        }
        catch (JsonException ex)
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.Tampered, "payload-unparseable", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void ValidatePayload(
        VaultSnapshotPayloadDto payload, byte[] entryHashKey, byte[] vaultKey)
    {
        if (payload.Entries.Count > MaxEntriesPerSnapshot
            || payload.Conflicts.Count > MaxEntriesPerSnapshot
            || payload.LogicalClock < 0)
        {
            throw new VaultSyncException(VaultSyncErrorKind.Tampered, "payload-too-large");
        }

        foreach (var (deviceId, generation) in payload.Ack)
        {
            if (string.IsNullOrWhiteSpace(deviceId) || generation < 0)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "ack-vector-invalid");
            }
        }

        var seenEntries = new HashSet<Guid>();
        foreach (var version in payload.Entries)
        {
            if (!seenEntries.Add(version.EntryId))
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "duplicate-entry-version");
            }

            ValidateVersion(version, entryHashKey, vaultKey);
        }

        var seenConflicts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var conflict in payload.Conflicts)
        {
            if (!seenConflicts.Add(conflict.ConflictId)
                || conflict.EntryId != conflict.Loser.EntryId
                || conflict.DetectedLogicalClock < 0
                || conflict.ResolvedLogicalClock < 0)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "conflict-record-invalid");
            }

            ValidateVersion(conflict.Loser, entryHashKey, vaultKey);
            var expected = VaultSyncCrypto.ComputeConflictId(
                entryHashKey, conflict.EntryId, conflict.WinnerVersionId,
                conflict.Loser.VersionId, conflict.Kind);
            if (expected != conflict.ConflictId)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "conflict-id-mismatch");
            }
        }
    }

    private static void ValidateVersion(
        VaultEntryVersionDto version, byte[] entryHashKey, byte[] vaultKey)
    {
        if (version.EntryId == Guid.Empty
            || !VaultEntryTypes.IsKnown(version.EntryType)
            || version.CipherBlob.Length > MaxBlobBytes
            || version.Ancestors.Count > MaxAncestors
            || version.Ancestors.Distinct(StringComparer.Ordinal).Count()
               != version.Ancestors.Count
            || version.LogicalClock < 0
            || string.IsNullOrWhiteSpace(version.DeviceId)
            || (version.Deleted && version.CipherBlob.Length != 0)
            || (!version.Deleted && version.CipherBlob.Length == 0)
            || (version.ParentVersionId is null && version.Ancestors.Count != 0)
            || (version.ParentVersionId is not null
                && !version.Ancestors.Contains(version.ParentVersionId)))
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.Tampered, "entry-version-invalid");
        }

        var expected = VaultSyncCrypto.ComputeVersionId(entryHashKey, version);
        if (expected != version.VersionId)
        {
            throw new VaultSyncException(
                VaultSyncErrorKind.Tampered, "entry-version-hash-mismatch");
        }

        if (!version.Deleted)
        {
            // Semantic check (should-fix): the inner blob must
            // decrypt under the vault key and parse as its entry
            // type — a payload that is outer-valid but inner-
            // garbage must fail closed here, not at first open.
            byte[] plaintext;
            try
            {
                plaintext = VaultCrypto.Decrypt(vaultKey, version.CipherBlob);
            }
            catch (CryptographicException ex)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "entry-blob-undecryptable", ex);
            }

            try
            {
                if (version.EntryType == VaultEntryTypes.Login)
                {
                    _ = PasswordEntryPayload.Deserialize(plaintext);
                }
                else if (version.EntryType == VaultEntryTypes.SshHost)
                {
                    _ = SshHostEntryPayload.Deserialize(plaintext);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException
                                       or FormatException)
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Tampered, "entry-blob-unparseable", ex);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    /// <summary>
    /// Fingerprint of everything Apply could overwrite: per-row
    /// blob / DeletedAt / EntryType plus the meta hash (M3).
    /// </summary>
    private static string LocalStateFingerprint(
        IReadOnlyList<PasswordEntryRecord> rows, PasswordVaultMetaRecord meta)
    {
        var writer = new CanonicalPayloadWriter()
            .StringField("metaHash",
                VaultSyncCrypto.ComputeMetaHash(VaultMetaDto.FromRecord(meta)));
        foreach (var row in rows.OrderBy(r => r.Id))
        {
            writer
                .GuidField("entryId", row.Id)
                .StringField("entryType", row.EntryType)
                .Field("cipherBlob", row.CipherBlob)
                .BoolField("deleted", row.DeletedAt is not null);
            if (row.DeletedAt is { } deletedAt)
            {
                writer.TimestampField("deletedAt", deletedAt);
            }
        }

        return SyncKeyDerivation.Sha256Hex(writer.ToArray());
    }

    private async Task<ShardListing> PrepareListingAsync(Func<Task>? beforeDownload, CancellationToken token)
    {
        var entries = await ListShardsAsync(token).ConfigureAwait(false);
        if (beforeDownload is not null)
        {
            await beforeDownload().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        return new ShardListing(entries);
    }

    private async Task<IReadOnlyList<WebDavResourceEntry>?> ListShardsAsync(CancellationToken token)
    {
        try
        {
            return await _client.ListAsync(VaultSyncLayout.ShardsDirectory, token).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
        catch (WebDavSyncException ex)
        {
            throw Transport(ex);
        }
    }

    private async Task EnsureCollectionsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _client.CreateCollectionAsync(SyncLayout.Root, cancellationToken).ConfigureAwait(false);
            await _client.CreateCollectionAsync(VaultSyncLayout.Root, cancellationToken).ConfigureAwait(false);
            await _client.CreateCollectionAsync(VaultSyncLayout.V1Directory, cancellationToken).ConfigureAwait(false);
            await _client.CreateCollectionAsync(VaultSyncLayout.ShardsDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex)
        {
            throw Transport(ex);
        }
    }

    private async Task PutShardAsync(
        string deviceId, byte[] shardBytes, CancellationToken cancellationToken)
    {
        var path = VaultSyncLayout.ShardPath(deviceId);
        try
        {
            // Own shard, single writer: unconditional write is the
            // sharded-tier contract (坚果云 ignores preconditions).
            try
            {
                await _client.PutAsync(
                    path, shardBytes, WebDavWriteCondition.None,
                    "application/json", cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound || ex.StatusCode == 409)
            {
                // Parent disappeared after the listing. Retry the PUT once.
                await EnsureCollectionsAsync(cancellationToken)
                    .ConfigureAwait(false);
                await _client.PutAsync(
                    path, shardBytes, WebDavWriteCondition.None,
                    "application/json", cancellationToken).ConfigureAwait(false);
            }

            // Read-back verification: a server that silently drops
            // or mangles the write must surface now, not as a
            // phantom rollback on the next round.
            var readBack = await _client.GetAsync(path, cancellationToken)
                .ConfigureAwait(false);
            if (!readBack.Content.AsSpan().SequenceEqual(shardBytes))
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.Transport, "read-back-mismatch");
            }
        }
        catch (WebDavSyncException ex)
        {
            throw Transport(ex);
        }
    }

    private async Task<(PasswordVaultMetaRecord Meta, byte[] VaultKey)>
        RequireUnlockedMetaAsync(CancellationToken cancellationToken)
    {
        await _session.InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (!_session.HasVault)
        {
            throw new VaultSyncException(VaultSyncErrorKind.NoServerVault, "no-local-vault");
        }

        if (!_session.TryCopyVaultKey(out var vaultKey))
        {
            throw new VaultSyncException(VaultSyncErrorKind.Locked, "vault-locked");
        }

        var meta = await _repository.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        if (meta is null)
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            throw new VaultSyncException(VaultSyncErrorKind.NoServerVault, "meta-missing");
        }

        return (meta, vaultKey);
    }

    private static void VerifyMasterPassword(
        PasswordVaultMetaRecord meta, string masterPassword, byte[] sessionKey)
    {
        if (!VaultKdfParameters.TryParse(meta.KdfParameters, out var parameters)
            || parameters is null)
        {
            throw new VaultSyncException(VaultSyncErrorKind.Tampered, "local-meta-unparseable");
        }

        var unwrapped = VaultCrypto.Unlock(
            new VaultKeyMaterial(parameters, meta.WrappedVaultKey, meta.VerificationBlob),
            masterPassword);
        if (unwrapped is null)
        {
            throw new VaultSyncException(VaultSyncErrorKind.WrongPassword, "re-entry-mismatch");
        }

        try
        {
            if (!CryptographicOperations.FixedTimeEquals(unwrapped, sessionKey))
            {
                throw new VaultSyncException(
                    VaultSyncErrorKind.WrongPassword, "re-entry-key-mismatch");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(unwrapped);
        }
    }

    private static string ComputePublishHash(
        VaultSnapshotPayloadDto payload, VaultMetaDto meta, long metaGeneration)
    {
        // The ack vector is excluded (should-fix): another device
        // publishing a new generation must not by itself force a
        // republish churn round on every device. Ack propagation
        // rides along with the next content change.
        var hashPayload = new VaultSnapshotPayloadDto
        {
            Entries = payload.Entries,
            Conflicts = payload.Conflicts,
            Ack = [],
            LogicalClock = payload.LogicalClock,
        };
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(
            hashPayload, VaultSyncJsonContext.Default.VaultSnapshotPayloadDto);
        var writer = new CanonicalPayloadWriter()
            .Field("payload", payloadBytes)
            .StringField("metaHash", VaultSyncCrypto.ComputeMetaHash(meta))
            .Int64Field("metaGeneration", metaGeneration);
        return SyncKeyDerivation.Sha256Hex(writer.ToArray());
    }

    private static VaultSyncException Transport(WebDavSyncException ex) =>
        new(VaultSyncErrorKind.Transport, ex.Kind.ToString(), ex);

    private static string NewDeviceId() => Guid.NewGuid().ToString("N");
}
