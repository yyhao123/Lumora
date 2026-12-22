using System.Security.Cryptography;
using System.Text.Json;
using Shiguang.Core.Sync;

namespace Shiguang.Core.Accounting;

/// <summary>
/// V2 single-writer mirrors. V1 paths are read-only migration inputs.
/// </summary>
public static class AccountingSyncLayout
{
    public const string Root = SyncLayout.Root + "/accounting";
    public const string V1Directory = Root + "/v1";
    public const string ManifestPath = V1Directory + "/manifest.json";
    public const string DevicesDirectory = V1Directory + "/devices";
    public const int BucketCount = 32;
    public const int LegacySchemaVersion = 1;
    public const string ManifestFormat = "shiguang-accounting-sync/v1";
    public const string BucketFormat = "shiguang-accounting-bucket/v1";

    public const string V2Directory = Root + "/v2";
    public const string V2ManifestPath = V2Directory + "/manifest.json";
    public const string V2DevicesDirectory = V2Directory + "/devices";
    public const string V2ManifestFormat = "shiguang-accounting-sync/v2";
    public const string MirrorFormat = "shiguang-accounting-mirror/v2";
    // Schema 2 is P2-B. Schema 3 requires mirror-only writers and full legacy import.
    public const int MirrorSchemaVersion = 3;

    /// <summary>Hard cap for one mirror download; larger = corrupt/foreign, never merged.</summary>
    public const int MaxMirrorBytes = 64 * 1024 * 1024;
    public const int MaxMirrorRecords = 200_000;

    public static string MirrorPath(string deviceId) =>
        $"{V2DevicesDirectory}/{deviceId}.json";

    public static string DeviceDirectory(string deviceId) => $"{DevicesDirectory}/{deviceId}";

    public static string BucketPath(string deviceId, int bucket) =>
        $"{DeviceDirectory(deviceId)}/bucket-{bucket:00}.json";

    public static int BucketOf(Guid id) =>
        SHA256.HashData(id.ToByteArray())[0] % BucketCount;
}

public sealed class AccountingManifestDto
{
    // Only a freshly initialized V2 tree can assert there was no legacy source.
    public bool? LegacySource { get; set; }
    [System.Text.Json.Serialization.JsonRequired]
    public string Format { get; set; } = AccountingSyncLayout.ManifestFormat;
    [System.Text.Json.Serialization.JsonRequired]
    public int SchemaVersion { get; set; } = AccountingSyncLayout.LegacySchemaVersion;

    /// <summary>HKDF fingerprint of the ledger key; empty/mismatched = hard reject before merge.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class AccountingBucketDto
{
    [System.Text.Json.Serialization.JsonRequired]
    public string Format { get; set; } = AccountingSyncLayout.BucketFormat;
    public string DeviceId { get; set; } = string.Empty;
    [System.Text.Json.Serialization.JsonRequired]
    public int Bucket { get; set; }
    public long Generation { get; set; }
    [System.Text.Json.Serialization.JsonRequired]
    public List<AccountingEnvelopeDto> Records { get; set; } = [];
}

/// <summary>
/// V2 per-device complete mirror: the same envelope set the V1
/// buckets carry (winners + conflict copies, original authors
/// preserved), in one file. <see cref="ContentHash"/> is the
/// SHA-256 of the canonical records serialization; a mirror
/// whose hash, identity, fingerprint or schema does not check
/// out is never treated as an empty ledger.
/// </summary>
public sealed class AccountingMirrorDto
{
    [System.Text.Json.Serialization.JsonRequired]
    public string Format { get; set; } = AccountingSyncLayout.MirrorFormat;
    [System.Text.Json.Serialization.JsonRequired]
    public int SchemaVersion { get; set; } = AccountingSyncLayout.MirrorSchemaVersion;
    public string DeviceId { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public long Generation { get; set; }
    [System.Text.Json.Serialization.JsonRequired]
    public int RecordCount { get; set; }
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>
    /// When the owning device last synced (activity stamp for
    /// automatic orphan cleanup, refreshed at most weekly on
    /// idle rounds and piggybacking content publishes). Null
    /// on mirrors written by older versions; older readers
    /// ignore the field. Not covered by <see cref="ContentHash"/>,
    /// which hashes records only.
    /// </summary>
    public DateTimeOffset? LastSeen { get; set; }
    [System.Text.Json.Serialization.JsonRequired]
    public List<AccountingEnvelopeDto> Records { get; set; } = [];
}

/// <summary>
/// The manifest schema gate: a newer accounting schema stops the
/// accounting line only — diary and vault sync keep running.
/// </summary>
public sealed class AccountingSyncSchemaException(int remoteSchemaVersion)
    : Exception($"Accounting sync schema v{remoteSchemaVersion} is unsupported.")
{
    public int RemoteSchemaVersion { get; } = remoteSchemaVersion;
}

/// <summary>
/// The server ledger belongs to a different Diary Key (or predates
/// the fingerprint gate, e.g. a 1.0.43 manifest). Hard reject
/// before any merge: foreign ciphertext must never enter the
/// local ledger or the conflict inbox.
/// </summary>
public sealed class AccountingSyncFingerprintException()
    : Exception("Accounting sync fingerprint mismatch: the server ledger belongs to a different diary book (or predates the fingerprint gate). Sync stopped; nothing was merged.");

/// <summary>The remote manifest is malformed (bad format/shape/JSON).</summary>
public sealed class AccountingSyncManifestException(string message)
    : Exception(message);

public sealed record AccountingSyncResult(
    int DownloadedBuckets,
    int UploadedBuckets,
    int MergedRecords,
    int NewConflicts,
    int UnresolvedConflicts,
    int SkippedRemoteRecords = 0,
    int DownloadedMirrors = 0,
    int UploadedMirrors = 0,
    DateTimeOffset? ScanBackoffUntil = null);

/// <summary>
/// Entry-level merge (vault档， deliberately not diary
/// last-sync-wins: a silently overwritten amount is a wrong
/// ledger). Pure function of the presented version set —
/// commutative, idempotent, union-preserving:
/// ancestors fast-forward; among maximal versions a live row
/// beats a tombstone (delete-vs-edit keeps the edit, the delete
/// lands in the inbox); remaining ties break deterministically
/// by (logical clock, device, version); every other maximal
/// version is a conflict-inbox loser and counts nowhere.
/// Both-sides-deleted is agreement, not a conflict.
/// </summary>
public static class AccountingSyncMerge
{
    public sealed record Result(
        IReadOnlyDictionary<Guid, AccountingEnvelopeDto> Winners,
        IReadOnlyList<(AccountingEnvelopeDto Winner, AccountingEnvelopeDto Loser)> Losers);

    public static Result Merge(IEnumerable<AccountingEnvelopeDto> versions)
    {
        var byId = new Dictionary<Guid, Dictionary<string, AccountingEnvelopeDto>>();
        foreach (var version in versions)
        {
            if (version.Kind == AccountingRecordKind.Conflict)
            {
                continue; // conflict copies merge by state, in the engine
            }

            if (!byId.TryGetValue(version.Id, out var map))
            {
                map = new Dictionary<string, AccountingEnvelopeDto>(StringComparer.Ordinal);
                byId[version.Id] = map;
            }

            map.TryAdd(version.VersionId, version.Clone());
        }

        var winners = new Dictionary<Guid, AccountingEnvelopeDto>();
        var losers = new List<(AccountingEnvelopeDto, AccountingEnvelopeDto)>();

        foreach (var (id, map) in byId)
        {
            var candidates = map.Values.ToList();
            var maximal = candidates
                .Where(v => !candidates.Any(other =>
                    other.VersionId != v.VersionId && other.Ancestors.Contains(v.VersionId)))
                .ToList();
            var winner = maximal
                .OrderByDescending(v => v.Deleted ? 0 : 1)
                .ThenByDescending(v => v.LogicalClock)
                .ThenByDescending(v => v.DeviceId, StringComparer.Ordinal)
                .ThenByDescending(v => v.VersionId, StringComparer.Ordinal)
                .First();
            winners[id] = winner;

            foreach (var loser in maximal)
            {
                if (loser.VersionId == winner.VersionId)
                {
                    continue;
                }

                if (loser.Deleted && winner.Deleted)
                {
                    continue;
                }

                losers.Add((winner, loser));
            }
        }

        return new Result(winners, losers);
    }
}

/// <summary>One accounting sync round over the shared WebDAV transport.</summary>
public sealed class AccountingSyncEngine
{
    /// <summary>
    /// While skipped remote records block confirmation, automatic
    /// rounds rescan at most this often. A skipped record is
    /// never acked, so without this every trigger re-downloaded
    /// every legacy bucket and mirror.
    /// </summary>
    public static readonly TimeSpan ScanBackoffInterval = TimeSpan.FromMinutes(30);

    private readonly IWebDavClient _client;
    private readonly AccountingService _service;
    private readonly Func<DateTimeOffset> _now;

    public AccountingSyncEngine(
        IWebDavClient client, AccountingService service,
        Func<DateTimeOffset>? now = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public Task<AccountingSyncResult> SyncAsync(CancellationToken cancellationToken = default) =>
        SyncAfterAsync(null, cancellationToken);

    // Only the manifest GET may overlap another line. Even minting a local
    // device id waits until the caller rechecks authorization and binding.
    public async Task<AccountingSyncResult> SyncAfterAsync(
        Func<Task>? beforeApply, CancellationToken cancellationToken)
    {
        try
        {
            return await SyncAfterCoreAsync(beforeApply, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AccountingSyncManifestException)
        {
            // Migration/authentication failures used to rescan
            // every bucket and mirror on every trigger. Record
            // the backoff; the next automatic round returns the
            // stored skip state instead of rescanning. The
            // failure itself still surfaces this round.
            var until = _now() + ScanBackoffInterval;
            await _service.Store.SetKvAsync(
                AccountingKvKeys.SyncV2ScanBackoffUntil,
                until.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None).ConfigureAwait(false);
            var existing = await _service.Store.GetKvAsync(
                AccountingKvKeys.SyncV2SkippedRemote, CancellationToken.None)
                .ConfigureAwait(false);
            if (!int.TryParse(existing, out var skipped) || skipped <= 0)
            {
                await _service.Store.SetKvAsync(
                    AccountingKvKeys.SyncV2SkippedRemote, "1",
                    CancellationToken.None).ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task<AccountingSyncResult> SyncAfterCoreAsync(
        Func<Task>? beforeApply, CancellationToken cancellationToken)
    {
        if (!_service.IsUnlocked)
        {
            throw new DiaryEncryption.DiaryEncryptionLockedException(
                "Accounting sync runs only inside an unlocked session.");
        }

        var manifest = await TryReadV2ManifestAsync(cancellationToken).ConfigureAwait(false);
        if (beforeApply is not null) await beforeApply().ConfigureAwait(false);
        if (manifest is not null && !string.Equals(manifest.Fingerprint, _service.Fingerprint(),
                StringComparison.OrdinalIgnoreCase))
            throw new AccountingSyncFingerprintException();

        var store = _service.Store;
        var deviceId = await _service.DeviceIdAsync(cancellationToken).ConfigureAwait(false);
        var (mirrorEntries, mirrorTreeMissing) =
            await ListMirrorsAsync(cancellationToken).ConfigureAwait(false);
        var ownMirrorListed = mirrorEntries.Any(e => !e.IsCollection && MirrorDeviceId(e.Name) == deviceId);

        // Never infer V1 coverage from another writer's mirror. Old trees need one
        // complete scan per local identity, including our own and mirrored devices.
        string Scope(AccountingManifestDto m) => SyncKeyDerivation.Sha256Hex(
            System.Text.Encoding.UTF8.GetBytes(
                $"{_client.ServerBindingFingerprint}|{deviceId}|{m.Fingerprint}|{m.DeviceId}|{m.UpdatedAt:O}|{m.SchemaVersion}"));
        var scope = manifest is null ? null : Scope(manifest);
        var confirmed = ownMirrorListed && scope is not null &&
            await store.GetKvAsync(AccountingKvKeys.SyncV2Confirmed, cancellationToken).ConfigureAwait(false) == scope;
        if (!confirmed)
        {
            // Scan backoff: a previous round left skipped remote
            // records, so confirmation cannot land and a rescan
            // would re-download everything. Until the backoff
            // expires this round costs only the manifest GET +
            // mirror listing above and reports the stored skip
            // count honestly; nothing is acked or published.
            var backoffRaw = await store.GetKvAsync(
                AccountingKvKeys.SyncV2ScanBackoffUntil, cancellationToken)
                .ConfigureAwait(false);
            if (DateTimeOffset.TryParse(backoffRaw,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var backoffUntil)
                && _now() < backoffUntil
                && await SkippedMirrorsUnchangedAsync(
                    store, mirrorEntries, cancellationToken).ConfigureAwait(false))
            {
                var storedSkipped = int.TryParse(await store.GetKvAsync(
                    AccountingKvKeys.SyncV2SkippedRemote, cancellationToken)
                    .ConfigureAwait(false), out var parsedSkipped)
                    ? parsedSkipped : 0;
                return new AccountingSyncResult(0, 0, 0, 0, 0,
                    storedSkipped, 0, 0, backoffUntil);
            }
        }

        var checkLegacy = !confirmed && (manifest is null || manifest.SchemaVersion == 2 || manifest.LegacySource != false);
        var legacy = checkLegacy ? await TryReadManifestAsync(cancellationToken).ConfigureAwait(false) : null;
        if (checkLegacy && manifest?.LegacySource == true && legacy is null)
            throw new AccountingSyncManifestException("Legacy accounting manifest missing.");

        if (checkLegacy && legacy is null)
        {
            // A lost gate must not turn an existing V1 tree into a fresh V2 library.
            try
            {
                if ((await _client.ListAsync(AccountingSyncLayout.DevicesDirectory, cancellationToken)
                        .ConfigureAwait(false)).Count > 0)
                    throw new AccountingSyncManifestException("Accounting buckets exist without a legacy manifest.");
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound) { }
        }
        var devices = legacy is null ? Array.Empty<WebDavResourceEntry>()
            : await _client.ListAsync(AccountingSyncLayout.DevicesDirectory, cancellationToken).ConfigureAwait(false);
        var importing = legacy is not null || (mirrorEntries.Count > 0 && checkLegacy);
        var pendingScope = importing ? manifest ?? legacy : null;
        var pendingKey = pendingScope is null ? null : AccountingKvKeys.SyncV2ImportPending + Scope(pendingScope);
        var retryOwnUpload = pendingKey is not null &&
            await store.GetKvAsync(pendingKey, cancellationToken).ConfigureAwait(false) == "1";
        var remote = new List<AccountingEnvelopeDto>();
        var pendingAcks = new List<(string Key, string ETag)>();
        var downloaded = 0;
        var downloadedMirrors = 0;
        var skippedRemote = 0;
        if (legacy is not null)
            downloaded = await ReadLegacyBucketsAsync(devices, remote, cancellationToken).ConfigureAwait(false);

        // V2 mirrors: one GET per peer whose listing ETag moved
        // (missing/weak ETag = always GET, never skip on a guess).
        // Mirrors that failed to parse last round are not
        // re-downloaded while their listing signature is
        // unchanged and the scan backoff is active; they still
        // count as skipped (never acked, never merged).
        var skippedSignatures = new HashSet<string>(StringComparer.Ordinal);
        var scanBackoffUntil = ParseBackoffUntil(await store.GetKvAsync(
            AccountingKvKeys.SyncV2ScanBackoffUntil, cancellationToken)
            .ConfigureAwait(false));
        if (scanBackoffUntil is { } activeUntil && _now() < activeUntil)
        {
            var rawSignatures = await store.GetKvAsync(
                AccountingKvKeys.SyncV2SkippedMirrors, cancellationToken)
                .ConfigureAwait(false);
            foreach (var signature in (rawSignatures ?? string.Empty)
                         .Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                skippedSignatures.Add(signature);
            }
        }

        var mirrorTargets = new List<(string DeviceName, string Path,
            string AckKey, string? ListingETag)>();
        foreach (var entry in mirrorEntries)
        {
            var peerId = MirrorDeviceId(entry.Name);
            if (importing && (peerId is null || entry.IsCollection))
                throw new AccountingSyncManifestException("Invalid mirror listing.");
            if (peerId is null || (peerId == deviceId && confirmed) || entry.IsCollection)
            {
                continue;
            }

            var path = AccountingSyncLayout.MirrorPath(peerId);
            var ackKey = AccountingKvKeys.SyncV2AckEtagPrefix + scope + "." + path;
            var ackedEtag = await store.GetKvAsync(ackKey, cancellationToken)
                .ConfigureAwait(false);
            if (confirmed && WebDavCapabilityProbe.IsStrongETag(entry.ETag) && entry.ETag == ackedEtag)
            {
                continue;
            }

            if (skippedSignatures.Contains(MirrorSignature(path, entry)))
            {
                skippedRemote++;
                continue;
            }

            mirrorTargets.Add((peerId, path, ackKey, entry.ETag));
        }

        var fetchedMirrors = new (List<AccountingEnvelopeDto> Records, int Skipped,
            string AckKey, string? ETag, string Signature)?[mirrorTargets.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, mirrorTargets.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var target = mirrorTargets[index];
                WebDavGetResult got;
                try
                {
                    got = await _client.GetBoundedAsync(target.Path, AccountingSyncLayout.MaxMirrorBytes, token).ConfigureAwait(false);
                }
                catch (WebDavSizeLimitException) when (!importing && target.DeviceName != deviceId)
                {
                    fetchedMirrors[index] = ([], 1, target.AckKey, null,
                        MirrorSignature(target.Path, null, null));
                    return;
                }
                catch (WebDavSyncException ex) when (confirmed && ex.Kind == WebDavErrorKind.NotFound)
                {
                    return;
                }

                var (records, skipped) = ParseMirror(got.Content, target.DeviceName);
                // A torn PUT can leave a truncated file. Only our own interrupted
                // import has already persisted its complete input before the PUT.
                if (skipped != 0 && target.DeviceName == deviceId && retryOwnUpload
                    && IsTruncatedJson(got.Content))
                    return;
                if (skipped != 0 && (importing || target.DeviceName == deviceId))
                    throw new AccountingSyncManifestException("Incomplete accounting mirror.");
                fetchedMirrors[index] = (records, skipped, target.AckKey,
                    got.ETag ?? target.ListingETag,
                    MirrorSignature(target.Path, target.ListingETag, got.Content.Length));
            }).ConfigureAwait(false);
        foreach (var mirror in fetchedMirrors)
        {
            if (mirror is not { } present)
            {
                continue;
            }

            downloadedMirrors++;
            remote.AddRange(present.Records);
            skippedRemote += present.Skipped;
            if (present.ETag is not null && WebDavCapabilityProbe.IsStrongETag(present.ETag) && present.Skipped == 0)
            {
                pendingAcks.Add((present.AckKey, present.ETag));
            }
        }


        // 3. Merge local + remote under the shared service gate:
        //    merge-persist is mutually exclusive with local writes
        //    (must-fix 4), while the network phases above/below do
        //    not block quick entry. Conflict copies are included
        //    as candidates so a loser re-presented reproduces the
        //    same inbox row. Undecryptable local/remote conflict
        //    rows are skipped, never fatal.
        AccountingSyncMerge.Result merge;
        Dictionary<Guid, AccountingRecord> conflictById;
        int newConflicts;
        using (await _service.AcquireGateAsync(cancellationToken).ConfigureAwait(false))
        {
        var local = await store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        if (importing && local.Concat(remote).Any(e => !IsValidEnvelopeShape(e)
            || !_service.TryDecrypt(e, out var record)
            || (record.Payload.ConflictLoser is { } loser && !IsValidEnvelopeShape(loser))))
            throw new AccountingSyncManifestException("Cannot authenticate every migration record.");
        var localConflicts = new List<AccountingRecord>();
        foreach (var envelope in local.Where(e => e.Kind == AccountingRecordKind.Conflict))
        {
            if (_service.TryDecrypt(envelope, out var record))
            {
                localConflicts.Add(record);
            }
        }

        // Only authenticated envelopes may merge or be published:
        // a tampered/foreign row (local or remote) is skipped and
        // counted, never propagated to other devices.
        var candidates = new List<AccountingEnvelopeDto>();
        foreach (var (envelope, isRemote) in
                 local.Select(e => (e, false)).Concat(remote.Select(e => (e, true))))
        {
            if (envelope.Kind == AccountingRecordKind.Conflict
                || _service.TryDecrypt(envelope, out _))
            {
                candidates.Add(envelope);
            }
            else if (isRemote)
            {
                skippedRemote++;
            }
        }
        foreach (var conflict in localConflicts)
        {
            if (conflict.Payload.ConflictLoser is { } loser && IsValidEnvelopeShape(loser))
            {
                candidates.Add(loser);
            }
        }

        merge = AccountingSyncMerge.Merge(candidates);
        // Conflict copies: union local + remote by deterministic id;
        // resolved beats unresolved; then add freshly detected losers.
        conflictById = new Dictionary<Guid, AccountingRecord>();
        void ConsiderConflict(AccountingRecord record)
        {
            if (!conflictById.TryGetValue(record.Id, out var existing)
                || CompareConflict(record, existing) > 0)
            {
                conflictById[record.Id] = record;
            }
        }

        foreach (var conflict in localConflicts)
        {
            ConsiderConflict(conflict);
        }

        foreach (var envelope in remote.Where(e => e.Kind == AccountingRecordKind.Conflict))
        {
            if (_service.TryDecrypt(envelope, out var record)
                && (record.Payload.ConflictLoser is null
                    || IsValidEnvelopeShape(record.Payload.ConflictLoser)))
            {
                ConsiderConflict(record);
            }
            else
            {
                skippedRemote++;
            }
        }

        newConflicts = 0;
        foreach (var (winner, loser) in merge.Losers)
        {
            var conflictId = ConflictIdFor(loser);
            if (conflictById.ContainsKey(conflictId))
            {
                continue;
            }

            var payload = new AccountingPayloadDto
            {
                ConflictEntryId = loser.Id,
                ConflictWinnerVersionId = winner.VersionId,
                ConflictLoser = loser.Clone(),
                ConflictState = AccountingConflictState.Unresolved,
                ConflictDeleteVsEdit = loser.Deleted && !winner.Deleted,
            };
            var envelope = new AccountingEnvelopeDto
            {
                Id = conflictId,
                Kind = AccountingRecordKind.Conflict,
                VersionId = AccountingDeterministicId
                    .For($"conflict-version:{conflictId}").ToString("N"),
                Ancestors = [],
                LogicalClock = Math.Max(winner.LogicalClock, loser.LogicalClock),
                DeviceId = deviceId,
                Deleted = false,
                UpdatedAt = DateTimeOffset.Now,
            };
            envelope.Cipher = _service.EncryptPayload(envelope, payload);
            conflictById[conflictId] = new AccountingRecord(envelope, payload);
            newConflicts++;
        }

        // A conflict whose loser is now an ancestor of the winner
        // (resolved keep-loser elsewhere) auto-clears. The header
        // is unchanged, so the AAD still authenticates the
        // re-encrypted payload.
        foreach (var conflict in conflictById.Values.ToList())
        {
            if (conflict.Payload.ConflictState == AccountingConflictState.Unresolved
                && conflict.Payload.ConflictLoser is { } loser
                && merge.Winners.TryGetValue(loser.Id, out var current)
                && current.Ancestors.Contains(loser.VersionId))
            {
                var payload = conflict.Payload.Clone();
                payload.ConflictState = AccountingConflictState.ResolvedKeepLoser;
                var envelope = conflict.Envelope.Clone();
                envelope.Cipher = _service.EncryptPayload(envelope, payload);
                conflictById[conflict.Id] = new AccountingRecord(envelope, payload);
            }

            await store.UpsertAsync(conflictById[conflict.Id].Envelope, cancellationToken)
                .ConfigureAwait(false);
        }

        // Preserve a local loser before replacing it. Interrupted writes can safely replay.
        foreach (var winner in merge.Winners.Values)
        {
            await store.UpsertAsync(winner, cancellationToken).ConfigureAwait(false);
        }

        // Merge is durable — only now ack the downloaded ETags.
        // If any remote record was skipped during merge
        // (undecryptable), ack nothing: the next round must
        // re-download rather than strand those records behind
        // an acked ETag.
        if (skippedRemote == 0 && !importing && scope is not null)
        {
            foreach (var (key, etag) in pendingAcks)
            {
                await store.SetKvAsync(key, etag, cancellationToken).ConfigureAwait(false);
            }
        }
        } // shared gate released; publish below is network-only

        if (skippedRemote != 0 && !confirmed)
        {
            var until = _now() + ScanBackoffInterval;
            await store.SetKvAsync(AccountingKvKeys.SyncV2ScanBackoffUntil,
                until.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            await store.SetKvAsync(AccountingKvKeys.SyncV2SkippedRemote,
                skippedRemote.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            await store.SetKvAsync(AccountingKvKeys.SyncV2SkippedMirrors,
                string.Join(";", fetchedMirrors
                    .Where(m => m is { Skipped: > 0 })
                    .Select(m => m!.Value.Signature)
                    .Concat(skippedSignatures)
                    .Distinct(StringComparer.Ordinal)),
                cancellationToken).ConfigureAwait(false);
            return new AccountingSyncResult(downloaded, 0, merge.Winners.Count, newConflicts,
                conflictById.Values.Count(c => c.Payload.ConflictState == AccountingConflictState.Unresolved),
                skippedRemote, downloadedMirrors, 0, until);
        }

        var publish = merge.Winners.Values
            .Concat(conflictById.Values.Select(c => c.Envelope))
            .ToList();
        var uploadedMirrors = 0;
        if (publish.Count > AccountingSyncLayout.MaxMirrorRecords
            || publish.Any(e => !IsValidEnvelopeShape(e))
            || publish.Select(e => e.Id).Distinct().Count() != publish.Count)
            throw new AccountingSyncManifestException("Accounting mirror exceeds reader limits.");
        var mirrorRecords = publish
            .OrderBy(e => e.Id).ThenBy(e => e.VersionId, StringComparer.Ordinal)
            .ToList();
        var mirrorContentHash = MirrorContentHash(mirrorRecords);
        var mirrorDto = new AccountingMirrorDto
        {
            DeviceId = deviceId,
            Fingerprint = _service.Fingerprint(),
            Generation = mirrorRecords.Count == 0
                ? 0 : mirrorRecords.Max(e => e.LogicalClock),
            RecordCount = mirrorRecords.Count,
            ContentHash = mirrorContentHash,
            LastSeen = await ResolveMirrorLastSeenAsync(
                store, mirrorContentHash, cancellationToken)
                .ConfigureAwait(false),
            Records = mirrorRecords,
        };
        var mirrorBytes = JsonSerializer.SerializeToUtf8Bytes(
            mirrorDto, AccountingJsonContext.Default.AccountingMirrorDto);
        if (mirrorBytes.Length > AccountingSyncLayout.MaxMirrorBytes)
            throw new AccountingSyncManifestException("Accounting mirror exceeds reader byte limit.");
        var mirrorHash = Convert.ToHexString(SHA256.HashData(mirrorBytes));
        var published = await store.GetKvAsync(AccountingKvKeys.SyncV2PublishHash, cancellationToken)
            .ConfigureAwait(false);
        if (!confirmed || published != scope + ":" + mirrorHash)
        {
            if (confirmed)
            {
                // A copied identity, rollback or future writer may have replaced our file.
                // Only pay this GET on a changed publication, never on an idle round.
                var previous = await _client.GetBoundedAsync(AccountingSyncLayout.MirrorPath(deviceId),
                    AccountingSyncLayout.MaxMirrorBytes, cancellationToken).ConfigureAwait(false);
                var previousHash = Convert.ToHexString(SHA256.HashData(previous.Content));
                if (previousHash != mirrorHash && published != scope + ":" + previousHash)
                {
                    await store.SetKvAsync(AccountingKvKeys.SyncV2Confirmed, "", cancellationToken)
                        .ConfigureAwait(false);
                    throw new AccountingSyncManifestException("Own mirror changed unexpectedly; retry full merge.");
                }
            }
            // Create the V2 tree explicitly (kv-remembered, so
            // steady-state rounds spend zero MKCOLs) instead of
            // relying on the PUT failing first.
            // A missing listing means the tree is gone (wipe /
            // moved server) whatever the kv marker says: rebuild.
            await EnsureV2CollectionsAsync(
                force: mirrorTreeMissing, treeExists: !mirrorTreeMissing,
                cancellationToken).ConfigureAwait(false);
            if (manifest is null && !importing)
            {
                manifest = await CreateV2ManifestAsync(deviceId, false, cancellationToken).ConfigureAwait(false);
                scope = Scope(manifest);
            }
            if (pendingKey is not null)
                await store.SetKvAsync(pendingKey, "1", cancellationToken).ConfigureAwait(false);
            try
            {
                await _client.PutAsync(
                    AccountingSyncLayout.MirrorPath(deviceId), mirrorBytes,
                    WebDavWriteCondition.None, "application/json",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavSyncException ex)
                when (ex.Kind == WebDavErrorKind.NotFound || ex.StatusCode == 409)
            {
                await EnsureV2CollectionsAsync(force: true, treeExists: false, cancellationToken)
                    .ConfigureAwait(false);
                await _client.PutAsync(
                    AccountingSyncLayout.MirrorPath(deviceId), mirrorBytes,
                    WebDavWriteCondition.None, "application/json",
                    cancellationToken).ConfigureAwait(false);
            }

            if (importing)
            {
                var readBack = await _client.GetBoundedAsync(AccountingSyncLayout.MirrorPath(deviceId),
                    mirrorBytes.Length, cancellationToken).ConfigureAwait(false);
                if (!mirrorBytes.AsSpan().SequenceEqual(readBack.Content)
                    || ParseMirror(readBack.Content, deviceId).Skipped != 0)
                    throw new AccountingSyncManifestException("Accounting migration read-back failed.");
                manifest ??= await CreateV2ManifestAsync(deviceId, legacy is not null, cancellationToken)
                    .ConfigureAwait(false);
                scope = Scope(manifest);
            }
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2PublishHash, scope + ":" + mirrorHash, cancellationToken)
                .ConfigureAwait(false);
            if (pendingKey is not null)
                await store.SetKvAsync(pendingKey, "", cancellationToken).ConfigureAwait(false);
            if (skippedRemote == 0)
                await store.SetKvAsync(AccountingKvKeys.SyncV2Confirmed, scope!, cancellationToken).ConfigureAwait(false);
            uploadedMirrors = 1;
        }

        if (skippedRemote == 0)
        {
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2ScanBackoffUntil, "", cancellationToken)
                .ConfigureAwait(false);
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2SkippedRemote, "0", cancellationToken)
                .ConfigureAwait(false);
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2SkippedMirrors, "", cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var until = _now() + ScanBackoffInterval;
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2ScanBackoffUntil,
                until.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2SkippedRemote,
                skippedRemote.ToString(System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            var signatures = fetchedMirrors
                .Where(m => m is { Skipped: > 0 })
                .Select(m => m!.Value.Signature)
                .Concat(skippedSignatures)
                .Distinct(StringComparer.Ordinal);
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2SkippedMirrors,
                string.Join(";", signatures), cancellationToken)
                .ConfigureAwait(false);
        }

        var unresolved = conflictById.Values.Count(
            c => c.Payload.ConflictState == AccountingConflictState.Unresolved);
        return new AccountingSyncResult(
            downloaded, 0, merge.Winners.Count, newConflicts, unresolved,
            skippedRemote, downloadedMirrors, uploadedMirrors,
            skippedRemote > 0 ? _now() + ScanBackoffInterval : null);
    }

    public static Guid ConflictIdFor(AccountingEnvelopeDto loser) =>
        AccountingDeterministicId.For($"conflict:{loser.Id}:{loser.VersionId}");

    /// <summary>
    /// Remote envelope shape validation (should-fix): anything a
    /// server could hand us that is not a well-formed envelope is
    /// skipped before merge, so malformed rows cannot poison
    /// ancestry/clock comparisons or the local store.
    /// </summary>
    public static bool IsValidEnvelopeShape(AccountingEnvelopeDto? envelope)
    {
        if (envelope is null
            || envelope.Id == Guid.Empty
            || !Enum.IsDefined(envelope.Kind)
            || string.IsNullOrWhiteSpace(envelope.VersionId)
            || envelope.VersionId.Length > 128
            || envelope.ParentVersionId is { Length: > 128 }
            || envelope.Ancestors is null
            || envelope.Ancestors.Count > 10_000
            || envelope.Ancestors.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 128)
            || envelope.Ancestors.Distinct(StringComparer.Ordinal).Count()
               != envelope.Ancestors.Count
            || envelope.LogicalClock < 0
            || string.IsNullOrWhiteSpace(envelope.DeviceId)
            || envelope.DeviceId.Length > 128
            || string.IsNullOrWhiteSpace(envelope.Cipher)
            || envelope.Cipher.Length > 1_000_000)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromBase64String(envelope.Cipher);
            return bytes.Length >= 29; // version + nonce + tag floor
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static bool IsTruncatedJson(byte[] bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            while (reader.Read()) { }
            return reader.CurrentDepth > 0 || reader.TokenType == JsonTokenType.None;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// True while every recorded skipped mirror still lists with
    /// the same signature. A repaired/replaced mirror changes
    /// its signature and must merge on the next round, backoff
    /// or not; no recorded signatures (legacy-bucket failure)
    /// keeps the backoff.
    /// </summary>
    private static async Task<bool> SkippedMirrorsUnchangedAsync(
        IAccountingStore store,
        IReadOnlyList<WebDavResourceEntry> mirrorEntries,
        CancellationToken cancellationToken)
    {
        var raw = await store.GetKvAsync(
            AccountingKvKeys.SyncV2SkippedMirrors, cancellationToken)
            .ConfigureAwait(false);
        var signatures = (raw ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        if (signatures.Length == 0)
        {
            return true;
        }

        var current = mirrorEntries
            .Where(e => !e.IsCollection && MirrorDeviceId(e.Name) is not null)
            .Select(e => MirrorSignature(
                AccountingSyncLayout.MirrorPath(MirrorDeviceId(e.Name)!), e))
            .ToHashSet(StringComparer.Ordinal);
        return signatures.All(current.Contains);
    }

    private static string MirrorSignature(
        string path, WebDavResourceEntry entry) =>
        MirrorSignature(path, entry.ETag, entry.ContentLength);

    private static string MirrorSignature(
        string path, string? etag, long? length) =>
        $"{path}|{etag ?? "-"}|{length?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-"}";

    private static DateTimeOffset? ParseBackoffUntil(string? raw) =>
        DateTimeOffset.TryParse(raw,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var until)
            ? until
            : null;

    private async Task<int> ReadLegacyBucketsAsync(
        IReadOnlyList<WebDavResourceEntry> devices, List<AccountingEnvelopeDto> remote,
        CancellationToken cancellationToken)
    {
        var targets = new List<(string DeviceName, string BucketName, string Path)>();
        if (devices.Any(d => !IsDeviceDirectoryName(d.Name)))
            throw new AccountingSyncManifestException("Unexpected legacy device directory.");
        var deviceBuckets =
            new IReadOnlyList<WebDavResourceEntry>[devices.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, devices.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                deviceBuckets[index] = await _client.ListAsync(
                    AccountingSyncLayout.DeviceDirectory(devices[index].Name),
                    token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        for (var deviceIndex = 0; deviceIndex < devices.Count; deviceIndex++)
        {
            var device = devices[deviceIndex];
            var buckets = deviceBuckets[deviceIndex];
            foreach (var bucketFile in buckets)
            {
                if (!IsBucketFileName(bucketFile.Name))
                    throw new AccountingSyncManifestException("Unexpected legacy bucket.");
                var path = $"{AccountingSyncLayout.DeviceDirectory(device.Name)}/{bucketFile.Name}";
                targets.Add((device.Name, bucketFile.Name, path));
            }
        }

        // Never reuse V1 acks (even strong ones) across an interrupted import.
        var fetched = new List<AccountingEnvelopeDto>[targets.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, targets.Count),
            new ParallelOptions
            {
                // The shared request gate caps in-flight HTTP
                // below this; the window only keeps it fed.
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var target = targets[index];
                var got = await _client.GetBoundedAsync(target.Path, AccountingSyncLayout.MaxMirrorBytes, token).ConfigureAwait(false);
                var (records, skipped) = ParseBucket(got.Content, target.DeviceName, target.BucketName);
                if (skipped != 0)
                    throw new AccountingSyncManifestException("Invalid legacy bucket; migration incomplete.");
                fetched[index] = records;
            }).ConfigureAwait(false);
        foreach (var bucket in fetched)
        {
            remote.AddRange(bucket);
        }

        return fetched.Length;
    }

    private (List<AccountingEnvelopeDto> Records, int Skipped) ParseBucket(
        byte[] content, string deviceName, string fileName)
    {
        AccountingBucketDto? bucket;
        try
        {
            bucket = JsonSerializer.Deserialize(
                content, AccountingJsonContext.Default.AccountingBucketDto);
        }
        catch (JsonException)
        {
            return ([], 1);
        }

        if (bucket is null
            || bucket.Format != AccountingSyncLayout.BucketFormat
            || bucket.DeviceId != deviceName
            || bucket.Bucket is < 0 or >= AccountingSyncLayout.BucketCount
            || fileName != $"bucket-{bucket.Bucket:00}.json"
            || bucket.Records is null)
        {
            return ([], 1);
        }

        var records = new List<AccountingEnvelopeDto>();
        var skipped = 0;
        foreach (var envelope in bucket.Records)
        {
            if (IsValidEnvelopeShape(envelope)
                && AccountingSyncLayout.BucketOf(envelope.Id) == bucket.Bucket)
            {
                records.Add(envelope);
            }
            else
            {
                skipped++;
            }
        }

        return (records, skipped);
    }

    private static int CompareConflict(AccountingRecord a, AccountingRecord b)
    {
        var aResolved = a.Payload.ConflictState != AccountingConflictState.Unresolved;
        var bResolved = b.Payload.ConflictState != AccountingConflictState.Unresolved;
        if (aResolved != bResolved)
        {
            return aResolved ? 1 : -1;
        }

        var byClock = a.Envelope.LogicalClock.CompareTo(b.Envelope.LogicalClock);
        return byClock != 0
            ? byClock
            : string.CompareOrdinal(a.Envelope.VersionId, b.Envelope.VersionId);
    }

    internal static string? MirrorDeviceId(string fileName) =>
        fileName.Length == 37
        && fileName.EndsWith(".json", StringComparison.Ordinal)
        && IsDeviceDirectoryName(fileName[..32])
            ? fileName[..32]
            : null;

    internal static string MirrorContentHash(IReadOnlyList<AccountingEnvelopeDto> records) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            records.ToList(),
            AccountingJsonContext.Default.ListAccountingEnvelopeDto)));

    /// <summary>
    /// Own mirror activity stamp: stable while content is
    /// unchanged and the stamp is under a week old (idle
    /// rounds publish nothing), refreshed when content moves
    /// (free — the mirror is being rewritten anyway) or the
    /// stamp ages past a week (one heartbeat rewrite). The
    /// kv write lands before the publish; a failed PUT leaves
    /// a stamp at most one round optimistic, which only ever
    /// delays orphan cleanup of this identity.
    /// </summary>
    private async Task<DateTimeOffset> ResolveMirrorLastSeenAsync(
        IAccountingStore store, string contentHash,
        CancellationToken cancellationToken)
    {
        var now = _now();
        var raw = await store.GetKvAsync(
            AccountingKvKeys.SyncV2LastSeen, cancellationToken)
            .ConfigureAwait(false);
        if (raw is not null)
        {
            var separator = raw.IndexOf('|');
            if (separator > 0
                && string.Equals(
                    raw[..separator], contentHash, StringComparison.Ordinal)
                && DateTimeOffset.TryParse(
                    raw[(separator + 1)..],
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var stored)
                && now - stored < TimeSpan.FromDays(7))
            {
                return stored;
            }
        }

        await store.SetKvAsync(
            AccountingKvKeys.SyncV2LastSeen,
            contentHash + "|" + now.ToString(
                "O", System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        return now;
    }

    /// <summary>
    /// Parses one peer mirror. Corrupt/truncated/oversized/
    /// identity-or-fingerprint-mismatched content is skipped and
    /// counted (never merged, never acked, never overwritten);
    /// a newer mirror schema stops the accounting line like the
    /// manifest gate, because silently ignoring it could strand
    /// records only that mirror carries.
    /// </summary>
    private (List<AccountingEnvelopeDto> Records, int Skipped) ParseMirror(
        byte[] content, string deviceName)
    {
        if (content.Length > AccountingSyncLayout.MaxMirrorBytes)
        {
            return ([], 1);
        }

        AccountingMirrorDto? mirror;
        try
        {
            mirror = JsonSerializer.Deserialize(
                content, AccountingJsonContext.Default.AccountingMirrorDto);
        }
        catch (JsonException)
        {
            return ([], 1);
        }

        if (mirror is not null
            && mirror.SchemaVersion > AccountingSyncLayout.MirrorSchemaVersion)
        {
            throw new AccountingSyncSchemaException(mirror.SchemaVersion);
        }

        if (mirror is null
            || mirror.Format != AccountingSyncLayout.MirrorFormat
            || mirror.SchemaVersion < 2
            || mirror.DeviceId != deviceName
            || string.IsNullOrWhiteSpace(mirror.Fingerprint)
            || !string.Equals(mirror.Fingerprint, _service.Fingerprint(),
                StringComparison.OrdinalIgnoreCase)
            || mirror.Records is null
            || mirror.Records.Count > AccountingSyncLayout.MaxMirrorRecords
            || mirror.RecordCount != mirror.Records.Count
            || !string.Equals(mirror.ContentHash,
                MirrorContentHash(mirror.Records), StringComparison.OrdinalIgnoreCase))
        {
            return ([], 1);
        }

        var records = new List<AccountingEnvelopeDto>();
        var ids = new HashSet<Guid>();
        var skipped = 0;
        foreach (var envelope in mirror.Records)
        {
            if (IsValidEnvelopeShape(envelope) && ids.Add(envelope.Id))
            {
                records.Add(envelope);
            }
            else
            {
                skipped++;
            }
        }

        return skipped == 0 ? (records, 0) : ([], skipped);
    }

    private async Task<(IReadOnlyList<WebDavResourceEntry> Entries, bool Missing)>
        ListMirrorsAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await _client.ListAsync(
                AccountingSyncLayout.V2DevicesDirectory, cancellationToken)
                .ConfigureAwait(false), false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return ([], true);
        }
    }

    private async Task EnsureV2CollectionsAsync(
        bool force, bool treeExists, CancellationToken cancellationToken)
    {
        var store = _service.Store;
        if (!force
            && await store.GetKvAsync(
                AccountingKvKeys.SyncV2CollectionsReady, cancellationToken)
                .ConfigureAwait(false) == "1")
        {
            return;
        }

        if (treeExists && !force)
        {
            // This round's listing already proved the tree is
            // there (another device created it): just remember.
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2CollectionsReady, "1", cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await _client.CreateCollectionAsync(SyncLayout.Root, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.Root, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.V2Directory, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.V2DevicesDirectory, cancellationToken).ConfigureAwait(false);
        await store.SetKvAsync(
            AccountingKvKeys.SyncV2CollectionsReady, "1", cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<AccountingManifestDto?> TryReadV2ManifestAsync(
        CancellationToken cancellationToken)
    {
        WebDavGetResult got;
        try
        {
            got = await _client.GetAsync(
                AccountingSyncLayout.V2ManifestPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }

        AccountingManifestDto? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(
                got.Content, AccountingJsonContext.Default.AccountingManifestDto);
        }
        catch (JsonException ex)
        {
            throw new AccountingSyncManifestException(
                $"Accounting sync V2 manifest is not valid JSON: {ex.Message}");
        }

        if (manifest is null
            || manifest.Format != AccountingSyncLayout.V2ManifestFormat
            || string.IsNullOrWhiteSpace(manifest.DeviceId))
        {
            throw new AccountingSyncManifestException(
                "Accounting sync V2 manifest has an unexpected format; sync stopped.");
        }

        if (manifest.SchemaVersion < 2
            || manifest.SchemaVersion > AccountingSyncLayout.MirrorSchemaVersion)
        {
            throw new AccountingSyncSchemaException(manifest.SchemaVersion);
        }

        if (string.IsNullOrWhiteSpace(manifest.Fingerprint)
            || !string.Equals(manifest.Fingerprint, _service.Fingerprint(),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new AccountingSyncFingerprintException();
        }

        return manifest;
    }

    private async Task<AccountingManifestDto> CreateV2ManifestAsync(
        string deviceId, bool legacySource, CancellationToken cancellationToken)
    {
        var created = new AccountingManifestDto
        {
            LegacySource = legacySource,
            Format = AccountingSyncLayout.V2ManifestFormat,
            SchemaVersion = AccountingSyncLayout.MirrorSchemaVersion,
            Fingerprint = _service.Fingerprint(),
            UpdatedAt = DateTimeOffset.Now,
            DeviceId = deviceId,
        };
        try
        {
            await _client.PutAsync(
                AccountingSyncLayout.V2ManifestPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    created, AccountingJsonContext.Default.AccountingManifestDto),
                WebDavWriteCondition.CreateOnly,
                "application/json",
                cancellationToken).ConfigureAwait(false);
            return created;
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            var raced = await TryReadV2ManifestAsync(cancellationToken)
                .ConfigureAwait(false);
            return raced ?? throw new AccountingSyncManifestException(
                "Accounting sync V2 manifest vanished during creation; sync stopped.");
        }
    }

    /// <summary>Reads + validates the manifest; null only when it does not exist yet.</summary>
    private async Task<AccountingManifestDto?> TryReadManifestAsync(
        CancellationToken cancellationToken)
    {
        WebDavGetResult got;
        try
        {
            got = await _client.GetAsync(AccountingSyncLayout.ManifestPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }

        AccountingManifestDto? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(
                got.Content, AccountingJsonContext.Default.AccountingManifestDto);
        }
        catch (JsonException ex)
        {
            throw new AccountingSyncManifestException(
                $"Accounting sync manifest is not valid JSON: {ex.Message}");
        }

        ValidateManifest(manifest);
        return manifest;
    }

    private void ValidateManifest(AccountingManifestDto? manifest)
    {
        if (manifest is null
            || manifest.Format != AccountingSyncLayout.ManifestFormat
            || string.IsNullOrWhiteSpace(manifest.DeviceId))
        {
            throw new AccountingSyncManifestException(
                "Accounting sync manifest has an unexpected format; sync stopped.");
        }

        if (manifest.SchemaVersion < 1
            || manifest.SchemaVersion > AccountingSyncLayout.LegacySchemaVersion)
        {
            throw new AccountingSyncSchemaException(manifest.SchemaVersion);
        }

        if (string.IsNullOrWhiteSpace(manifest.Fingerprint)
            || !string.Equals(
                manifest.Fingerprint, _service.Fingerprint(),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new AccountingSyncFingerprintException();
        }
    }

    /// <summary>Device ids are Guid "N" format: 32 hex chars.</summary>
    internal static bool IsDeviceDirectoryName(string name) =>
        name.Length == 32 && name.All(Uri.IsHexDigit);

    internal static bool IsBucketFileName(string name) =>
        name.Length == 14
        && name.StartsWith("bucket-", StringComparison.Ordinal)
        && char.IsAsciiDigit(name[7])
        && char.IsAsciiDigit(name[8])
        && name.EndsWith(".json", StringComparison.Ordinal);
}
