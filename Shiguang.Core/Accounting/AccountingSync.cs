using System.Security.Cryptography;
using System.Text.Json;
using Shiguang.Core.Sync;

namespace Shiguang.Core.Accounting;

/// <summary>
/// Accounting sync is V2-only in production: one complete
/// single-writer mirror per device under <c>accounting/v2</c>.
/// Any pre-V2 tree left on the server is residue — it is never
/// probed, read, written or reclaimed by a sync round, and a
/// library that only ever had that tree is out of migration
/// scope (a fresh V2 tree is initialized from the local ledger).
/// </summary>
public static class AccountingSyncLayout
{
    public const string Root = SyncLayout.Root + "/accounting";
    public const string V2Directory = Root + "/v2";
    public const string V2ManifestPath = V2Directory + "/manifest.json";
    public const string V2DevicesDirectory = V2Directory + "/devices";
    public const string V2ManifestFormat = "shiguang-accounting-sync/v2";
    public const string MirrorFormat = "shiguang-accounting-mirror/v2";
    // Manifest schema 3 is the only accepted manifest schema:
    // schema 2 (P2-B dual-read era) and anything newer stop the
    // accounting line with an explicit schema diagnostic rather
    // than being treated as a complete V2 library. Mirror files
    // at schema 2 carry the same envelope set and stay readable.
    public const int MirrorSchemaVersion = 3;

    /// <summary>Hard cap for one mirror download; larger = corrupt/foreign, never merged.</summary>
    public const int MaxMirrorBytes = 64 * 1024 * 1024;
    public const int MaxMirrorRecords = 200_000;

    public static string MirrorPath(string deviceId) =>
        $"{V2DevicesDirectory}/{deviceId}.json";
}

public sealed class AccountingManifestDto
{
    // Manifests written by the migration-era build may carry a
    // "legacySource" field; it is deliberately not modelled, so
    // the deserializer ignores it and such a manifest (true,
    // false or absent) is accepted purely on format, schema and
    // fingerprint — nobody has to hand-edit the manifest, and
    // the missing pre-V2 tree never blocks a join.
    [System.Text.Json.Serialization.JsonRequired]
    public string Format { get; set; } = AccountingSyncLayout.V2ManifestFormat;
    [System.Text.Json.Serialization.JsonRequired]
    public int SchemaVersion { get; set; } = AccountingSyncLayout.MirrorSchemaVersion;

    /// <summary>HKDF fingerprint of the ledger key; empty/mismatched = hard reject before merge.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

/// <summary>
/// V2 per-device complete mirror: the device's whole envelope
/// set (winners + conflict copies, original authors preserved)
/// in one file. <see cref="ContentHash"/> is the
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
    /// While skipped remote records block confirmation, the
    /// retry of the bad mirrors is scheduled this far out. A
    /// skipped record is never acked, so without this every
    /// trigger re-downloaded every mirror. The expiry is a
    /// fixed appointment: rounds that merely defer to it (the
    /// bad mirror is skipped by signature, not re-read) never
    /// move it, so a trigger cadence shorter than the interval
    /// cannot postpone the retry forever. Only a round that
    /// actually re-reads and re-validates at or after the
    /// expiry (or with no appointment standing) and still
    /// fails sets a new appointment.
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
            // A malformed/incomplete remote tree must not rescan
            // every mirror on every trigger. Record the retry
            // appointment; rounds before it return the stored
            // skip state instead of rescanning. An appointment
            // already standing is kept as-is — this failure was
            // not the scheduled retry, so it must not push the
            // retry out. The failure itself still surfaces.
            var store = _service.Store;
            var standing = ParseBackoffUntil(await store.GetKvAsync(
                AccountingKvKeys.SyncV2ScanBackoffUntil, CancellationToken.None)
                .ConfigureAwait(false));
            if (standing is null || _now() >= standing.Value)
            {
                await store.SetKvAsync(
                    AccountingKvKeys.SyncV2ScanBackoffUntil,
                    (_now() + ScanBackoffInterval).ToString(
                        "O", System.Globalization.CultureInfo.InvariantCulture),
                    CancellationToken.None).ConfigureAwait(false);
            }

            var existing = await store.GetKvAsync(
                AccountingKvKeys.SyncV2SkippedRemote, CancellationToken.None)
                .ConfigureAwait(false);
            if (!int.TryParse(existing, out var skipped) || skipped <= 0)
            {
                await store.SetKvAsync(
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

        // Mirrors without a manifest are not a valid V2 library
        // (a deleted/lost gate, or a foreign tree): diagnose
        // explicitly instead of recreating a manifest over
        // content whose identity was never verified, and never
        // fall back to probing any pre-V2 tree.
        if (manifest is null && mirrorEntries.Count > 0)
        {
            throw new AccountingSyncManifestException(
                "Accounting mirrors exist without a V2 manifest; sync stopped, nothing was merged or written.");
        }

        string Scope(AccountingManifestDto m) => SyncKeyDerivation.Sha256Hex(
            System.Text.Encoding.UTF8.GetBytes(
                $"{_client.ServerBindingFingerprint}|{deviceId}|{m.Fingerprint}|{m.DeviceId}|{m.UpdatedAt:O}|{m.SchemaVersion}"));
        var scope = manifest is null ? null : Scope(manifest);
        // Set before our own mirror PUT, cleared after it (and
        // its read-back on a full-scan round) succeeds. A round
        // that finds it standing knows the previous publish may
        // have torn, so it full-scans — including our own
        // mirror — instead of trusting the confirmed shortcut.
        var pendingKey = scope is null
            ? null
            : AccountingKvKeys.SyncV2PublishPending + scope;
        var retryOwnUpload = pendingKey is not null &&
            await store.GetKvAsync(pendingKey, cancellationToken).ConfigureAwait(false) == "1";
        // One complete scan per (manifest scope, local identity):
        // joining, a recreated manifest, a moved server or an
        // interrupted publish all re-read every mirror including
        // our own, so records only our previous identity's
        // mirror carries are merged before we overwrite it.
        var confirmed = ownMirrorListed && scope is not null && !retryOwnUpload &&
            await store.GetKvAsync(AccountingKvKeys.SyncV2Confirmed, cancellationToken).ConfigureAwait(false) == scope;

        // Backoff state, read once. Signatures only defer
        // downloads while the appointment is still ahead; at or
        // after expiry every bad mirror is re-read even when
        // its signature is unchanged (no reliable ETag and a
        // same-length repair are indistinguishable by listing).
        var scanBackoffUntil = ParseBackoffUntil(await store.GetKvAsync(
            AccountingKvKeys.SyncV2ScanBackoffUntil, cancellationToken)
            .ConfigureAwait(false));
        var backoffActive = scanBackoffUntil is { } standingUntil && _now() < standingUntil;
        var storedSkipped = int.TryParse(await store.GetKvAsync(
            AccountingKvKeys.SyncV2SkippedRemote, cancellationToken)
            .ConfigureAwait(false), out var parsedSkipped)
            ? parsedSkipped : 0;
        var skippedSignatures = new HashSet<string>(StringComparer.Ordinal);
        if (backoffActive)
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

        if (!confirmed && backoffActive
            && SkippedMirrorsUnchanged(skippedSignatures, mirrorEntries))
        {
            // Deferred round: confirmation cannot land while a
            // bad mirror stands, and a rescan would re-download
            // everything. This round costs only the manifest GET
            // + mirror listing above, reports the stored skip
            // count and the ORIGINAL expiry, and publishes
            // nothing. It must not move the expiry — that is
            // what used to postpone the retry forever under a
            // shorter trigger cadence.
            return new AccountingSyncResult(0, 0, 0,
                storedSkipped, 0, 0, scanBackoffUntil);
        }

        // Remote envelopes stay tagged with their source mirror
        // signature so a merge-level skip (undecryptable record
        // inside an otherwise valid mirror) defers exactly that
        // mirror, not every peer.
        var remote = new List<(AccountingEnvelopeDto Envelope, string Signature)>();
        var pendingAcks = new Dictionary<string, (string Key, string ETag)>(
            StringComparer.Ordinal);
        var downloadedMirrors = 0;
        var freshSkipped = 0;
        var deferredSkipped = 0;
        var freshBadSignatures = new HashSet<string>(StringComparer.Ordinal);

        // V2 mirrors: one GET per peer whose listing ETag moved
        // (missing/weak ETag = always GET, never skip on a guess).
        // A mirror that failed validation last round is not
        // re-downloaded while its listing signature is unchanged
        // AND the retry appointment is still ahead; it counts as
        // deferred (never acked, never merged) and — crucially —
        // does not move the appointment. Once the appointment
        // passes, the signature no longer defers anything: the
        // mirror is re-read even if a same-length repair left
        // the listing identical.
        var mirrorTargets = new List<(string DeviceName, string Path,
            string AckKey, string? ListingETag, string Signature)>();
        foreach (var entry in mirrorEntries)
        {
            var peerId = MirrorDeviceId(entry.Name);
            if (!confirmed && (peerId is null || entry.IsCollection))
            {
                // A full scan must account for every entry: an
                // unidentifiable file could be a mirror this
                // device cannot name, so confirmation must not
                // land over it. Steady-state rounds ignore
                // foreign entries instead of bricking sync.
                throw new AccountingSyncManifestException(
                    "Invalid entry in the accounting mirror listing; sync stopped.");
            }

            if (peerId is null || (peerId == deviceId && confirmed) || entry.IsCollection)
            {
                continue;
            }

            var path = AccountingSyncLayout.MirrorPath(peerId);
            var signature = MirrorSignature(path, entry);
            if (skippedSignatures.Contains(signature))
            {
                deferredSkipped++;
                continue;
            }

            var ackKey = AccountingKvKeys.SyncV2AckEtagPrefix + scope + "." + path;
            var ackedEtag = await store.GetKvAsync(ackKey, cancellationToken)
                .ConfigureAwait(false);
            if (confirmed && WebDavCapabilityProbe.IsStrongETag(entry.ETag) && entry.ETag == ackedEtag)
            {
                continue;
            }

            mirrorTargets.Add((peerId, path, ackKey, entry.ETag, signature));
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
                catch (WebDavSizeLimitException) when (target.DeviceName != deviceId)
                {
                    fetchedMirrors[index] = ([], 1, target.AckKey, null,
                        target.Signature);
                    return;
                }
                catch (WebDavSyncException ex) when (confirmed && ex.Kind == WebDavErrorKind.NotFound)
                {
                    return;
                }

                var (records, skipped) = ParseMirror(got.Content, target.DeviceName);
                // A torn PUT can leave a truncated file. Only our
                // own interrupted publish (pending flag standing,
                // complete input already persisted locally before
                // the PUT) may be ignored and republished; any
                // other invalid own mirror is a hard diagnostic,
                // never silently overwritten.
                if (skipped != 0 && target.DeviceName == deviceId && retryOwnUpload
                    && IsTruncatedJson(got.Content))
                    return;
                if (skipped != 0 && target.DeviceName == deviceId)
                    throw new AccountingSyncManifestException(
                        "Own accounting mirror is incomplete or invalid; sync stopped, it was not overwritten.");
                fetchedMirrors[index] = (records, skipped, target.AckKey,
                    got.ETag ?? target.ListingETag, target.Signature);
            }).ConfigureAwait(false);
        foreach (var mirror in fetchedMirrors)
        {
            if (mirror is not { } present)
            {
                continue;
            }

            downloadedMirrors++;
            foreach (var envelope in present.Records)
            {
                remote.Add((envelope, present.Signature));
            }

            freshSkipped += present.Skipped;
            if (present.Skipped > 0)
            {
                freshBadSignatures.Add(present.Signature);
            }
            else if (present.ETag is not null
                     && WebDavCapabilityProbe.IsStrongETag(present.ETag))
            {
                pendingAcks[present.Signature] = (present.AckKey, present.ETag);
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
        foreach (var envelope in local)
        {
            if (envelope.Kind == AccountingRecordKind.Conflict
                || _service.TryDecrypt(envelope, out _))
            {
                candidates.Add(envelope);
            }
        }

        foreach (var (envelope, signature) in remote)
        {
            if (envelope.Kind == AccountingRecordKind.Conflict
                || _service.TryDecrypt(envelope, out _))
            {
                candidates.Add(envelope);
            }
            else
            {
                // Fresh validation failure of a mirror read this
                // round: defer exactly that mirror to the retry
                // appointment and never ack it.
                freshSkipped++;
                freshBadSignatures.Add(signature);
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

        foreach (var (envelope, signature) in remote.Where(
                     r => r.Envelope.Kind == AccountingRecordKind.Conflict))
        {
            if (_service.TryDecrypt(envelope, out var record)
                && (record.Payload.ConflictLoser is null
                    || IsValidEnvelopeShape(record.Payload.ConflictLoser)))
            {
                ConsiderConflict(record);
            }
            else
            {
                freshSkipped++;
                freshBadSignatures.Add(signature);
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
        }

        // Persist ONLY what actually changed (2026-12-23 exit
        // freeze): the old code re-upserted every winner and
        // conflict each round, and each upsert opens a SQLite
        // connection + fsyncs, so the merge held the shared
        // accounting gate for seconds on a phone and every
        // open/close queued behind it. An unchanged envelope
        // (same version AND same stored bytes) is already
        // durable; skipping it loses nothing and a replay after
        // an interruption still converges. Conflict copies are
        // written before winners so a local loser is preserved
        // before it is replaced.
        var localById = new Dictionary<Guid, AccountingEnvelopeDto>();
        foreach (var envelope in local)
        {
            localById.TryAdd(envelope.Id, envelope);
        }

        foreach (var conflict in conflictById.Values)
        {
            if (!localById.TryGetValue(conflict.Id, out var existingConflict)
                || !EnvelopeEquals(existingConflict, conflict.Envelope))
            {
                await store.UpsertAsync(conflict.Envelope, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        foreach (var winner in merge.Winners.Values)
        {
            if (!localById.TryGetValue(winner.Id, out var existingWinner)
                || !EnvelopeEquals(existingWinner, winner))
            {
                await store.UpsertAsync(winner, cancellationToken).ConfigureAwait(false);
            }
        }

        // Merge is durable — only now ack downloaded ETags, and
        // only for mirrors that validated whole this round. A
        // bad mirror is never acked (its records must not be
        // stranded behind an acked ETag); a good peer mirror
        // still acks even while another peer is bad.
        if (scope is not null)
        {
            foreach (var (signature, (key, etag)) in pendingAcks)
            {
                if (!freshBadSignatures.Contains(signature))
                {
                    await store.SetKvAsync(key, etag, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        } // shared gate released; publish below is network-only

        // Deferred-only rounds re-validated nothing, so the
        // stored record count is still the honest skip count.
        var skippedRemote = freshSkipped == 0 && deferredSkipped > 0
                && storedSkipped > 0
            ? storedSkipped
            : freshSkipped + deferredSkipped;
        if (skippedRemote != 0 && !confirmed)
        {
            // A joining/full-scan device does not publish or
            // confirm over a bad mirror: the peer file stays
            // untouched, local merge results stay local, and the
            // retry appointment governs the next scan. Deferred
            // skips keep the original expiry; only a fresh
            // re-read failure with no appointment standing (or
            // at/after it) sets a new one.
            var until = await RecordBackoffAsync(
                store, scanBackoffUntil, backoffActive,
                freshSkipped, deferredSkipped, storedSkipped,
                freshBadSignatures, skippedSignatures, mirrorEntries,
                cancellationToken).ConfigureAwait(false);
            return new AccountingSyncResult(merge.Winners.Count, newConflicts,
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
            if (manifest is null)
            {
                // Fresh V2 tree (no manifest, no mirrors — the
                // mirrors-without-manifest case already stopped
                // above): the manifest lands first so an
                // interrupted mirror PUT retries against a known
                // scope with the pending flag standing.
                manifest = await CreateV2ManifestAsync(deviceId, cancellationToken).ConfigureAwait(false);
                scope = Scope(manifest);
                pendingKey = AccountingKvKeys.SyncV2PublishPending + scope;
            }
            await store.SetKvAsync(pendingKey!, "1", cancellationToken).ConfigureAwait(false);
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

            if (!confirmed)
            {
                // Full-scan publish is read back byte-for-byte
                // before confirmation lands: a torn PUT must not
                // become the mirror other devices join from.
                // The pending flag stays standing on failure, so
                // the retry may ignore its own truncated file.
                var readBack = await _client.GetBoundedAsync(AccountingSyncLayout.MirrorPath(deviceId),
                    mirrorBytes.Length, cancellationToken).ConfigureAwait(false);
                if (!mirrorBytes.AsSpan().SequenceEqual(readBack.Content)
                    || ParseMirror(readBack.Content, deviceId).Skipped != 0)
                    throw new AccountingSyncManifestException("Accounting mirror read-back failed.");
            }
            await store.SetKvAsync(
                AccountingKvKeys.SyncV2PublishHash, scope + ":" + mirrorHash, cancellationToken)
                .ConfigureAwait(false);
            await store.SetKvAsync(pendingKey!, "", cancellationToken).ConfigureAwait(false);
            if (skippedRemote == 0)
                await store.SetKvAsync(AccountingKvKeys.SyncV2Confirmed, scope!, cancellationToken).ConfigureAwait(false);
            uploadedMirrors = 1;
        }

        DateTimeOffset? resultBackoffUntil = null;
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
            // Confirmed device with a bad peer mirror: local
            // changes above still published; the bad mirror is
            // deferred to the retry appointment. Deferred-only
            // rounds keep the original expiry — only a fresh
            // re-read failure with no appointment standing (or
            // at/after it) sets a new one.
            resultBackoffUntil = await RecordBackoffAsync(
                store, scanBackoffUntil, backoffActive,
                freshSkipped, deferredSkipped, storedSkipped,
                freshBadSignatures, skippedSignatures, mirrorEntries,
                cancellationToken).ConfigureAwait(false);
        }

        var unresolved = conflictById.Values.Count(
            c => c.Payload.ConflictState == AccountingConflictState.Unresolved);
        return new AccountingSyncResult(
            merge.Winners.Count, newConflicts, unresolved,
            skippedRemote, downloadedMirrors, uploadedMirrors,
            resultBackoffUntil);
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
    /// True while every recorded skipped mirror still lists
    /// with the same signature. No recorded signatures (a
    /// manifest-level failure) keeps the backoff; a signature
    /// that vanished or changed means the tree moved and the
    /// round must look again, appointment or not.
    /// </summary>
    private static bool SkippedMirrorsUnchanged(
        HashSet<string> signatures,
        IReadOnlyList<WebDavResourceEntry> mirrorEntries)
    {
        if (signatures.Count == 0)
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

    /// <summary>
    /// Persists the retry appointment for skipped remote
    /// records and returns its expiry. The invariant: an
    /// appointment already standing never moves. A round that
    /// only deferred to it (bad mirrors skipped by signature,
    /// not re-read) keeps the original expiry and stored skip
    /// count; a round that re-read a mirror and failed
    /// validation while an appointment stood (its signature
    /// had changed) also keeps the earlier expiry, so the
    /// retry is never postponed. Only a fresh failure with no
    /// appointment standing — including the scheduled retry at
    /// or after expiry re-reading and still failing — sets a
    /// new appointment one interval out.
    /// </summary>
    private async Task<DateTimeOffset> RecordBackoffAsync(
        IAccountingStore store,
        DateTimeOffset? standingUntil,
        bool backoffActive,
        int freshSkipped,
        int deferredSkipped,
        int storedSkipped,
        HashSet<string> freshBadSignatures,
        HashSet<string> deferredSignatures,
        IReadOnlyList<WebDavResourceEntry> mirrorEntries,
        CancellationToken cancellationToken)
    {
        var until = backoffActive && standingUntil is { } standing
            ? standing
            : _now() + ScanBackoffInterval;
        await store.SetKvAsync(
            AccountingKvKeys.SyncV2ScanBackoffUntil,
            until.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        // Deferred-only: nothing was re-validated, so the stored
        // count (records, not mirrors) is still the honest one.
        var skipped = freshSkipped == 0 && deferredSkipped > 0 && storedSkipped > 0
            ? storedSkipped
            : freshSkipped + deferredSkipped;
        await store.SetKvAsync(
            AccountingKvKeys.SyncV2SkippedRemote,
            skipped.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        // Keep only deferred signatures that still match the
        // listing: a signature superseded by a changed mirror
        // would otherwise defeat the deferred-round shortcut
        // for the rest of the appointment.
        var current = mirrorEntries
            .Where(e => !e.IsCollection && MirrorDeviceId(e.Name) is not null)
            .Select(e => MirrorSignature(
                AccountingSyncLayout.MirrorPath(MirrorDeviceId(e.Name)!), e))
            .ToHashSet(StringComparer.Ordinal);
        await store.SetKvAsync(
            AccountingKvKeys.SyncV2SkippedMirrors,
            string.Join(";", freshBadSignatures
                .Concat(deferredSignatures.Where(current.Contains))
                .Distinct(StringComparer.Ordinal)),
            cancellationToken).ConfigureAwait(false);
        return until;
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

    /// <summary>
    /// Stored-bytes equality for merge-persist diffing: every
    /// persisted field must match, cipher included (a resolved
    /// conflict copy keeps its VersionId but re-encrypts, and
    /// that change must still be written).
    /// </summary>
    internal static bool EnvelopeEquals(AccountingEnvelopeDto a, AccountingEnvelopeDto b) =>
        a.Id == b.Id
        && a.Kind == b.Kind
        && string.Equals(a.VersionId, b.VersionId, StringComparison.Ordinal)
        && string.Equals(a.ParentVersionId, b.ParentVersionId, StringComparison.Ordinal)
        && a.Ancestors.SequenceEqual(b.Ancestors, StringComparer.Ordinal)
        && a.LogicalClock == b.LogicalClock
        && string.Equals(a.DeviceId, b.DeviceId, StringComparison.Ordinal)
        && a.Deleted == b.Deleted
        && a.UpdatedAt == b.UpdatedAt
        && string.Equals(a.Cipher, b.Cipher, StringComparison.Ordinal);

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
            // Unknown format (including a pre-V2 manifest shape
            // sitting at the V2 path): explicit diagnostic,
            // never treated as a fresh library.
            throw new AccountingSyncManifestException(
                "Accounting sync V2 manifest has an unexpected format; sync stopped.");
        }

        if (manifest.SchemaVersion != AccountingSyncLayout.MirrorSchemaVersion)
        {
            // Known-old (schema 2 dual-read era, or older) and
            // newer schemas alike stop the accounting line with
            // a schema diagnostic. Schema 3 manifests from the
            // migration era are accepted whatever their ignored
            // legacySource field says.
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
        string deviceId, CancellationToken cancellationToken)
    {
        var created = new AccountingManifestDto
        {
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

    /// <summary>Device ids are Guid "N" format: 32 hex chars.</summary>
    internal static bool IsDeviceDirectoryName(string name) =>
        name.Length == 32 && name.All(Uri.IsHexDigit);

}
