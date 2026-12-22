using System.Security.Cryptography;
using System.Text.Json;
using Shiguang.Core.Sync;

namespace Shiguang.Core.Accounting;

/// <summary>
/// Server layout: <c>shiguang-sync/accounting/v1/</c> — its own
/// subtree under the shared WebDAV root, independent opt-in,
/// reusing the diary-sync WebDAV configuration and transport
/// (including the坚果云 degraded tier: every file below is
/// single-writer, so no conditional write is ever needed).
/// Records shard into 32 buckets by id hash under each device's
/// own directory; an incremental round uploads only changed
/// buckets (typically 1) and downloads only buckets whose ETag
/// moved. Bucket files carry envelopes verbatim — payloads stay
/// AES-256-GCM ciphertext, the server sees counts/sizes only,
/// and bucketing hides the date distribution.
///
/// Round order (PR #57 review): manifest schema+fingerprint gate
/// FIRST (before any MKCOL/merge), then download, merge+persist
/// under the shared service gate (network phases stay outside it
/// so quick entry never waits on WebDAV), ETag acks only after the merge is
/// durable, then publish (verifying own buckets still exist on
/// the server before trusting the publish hash). Collections are
/// created once and remembered in kv; a 404 anywhere clears the
/// marker and rebuilds. Steady-state idle round = manifest GET +
/// devices PROPFIND + own-directory PROPFIND (+1 PROPFIND per
/// other device directory).
/// </summary>
public static class AccountingSyncLayout
{
    public const string Root = SyncLayout.Root + "/accounting";
    public const string V1Directory = Root + "/v1";
    public const string ManifestPath = V1Directory + "/manifest.json";
    public const string DevicesDirectory = V1Directory + "/devices";
    public const int BucketCount = 32;
    public const int SupportedSchemaVersion = 1;
    public const string ManifestFormat = "shiguang-accounting-sync/v1";
    public const string BucketFormat = "shiguang-accounting-bucket/v1";

    public static string DeviceDirectory(string deviceId) => $"{DevicesDirectory}/{deviceId}";

    public static string BucketPath(string deviceId, int bucket) =>
        $"{DeviceDirectory(deviceId)}/bucket-{bucket:00}.json";

    public static int BucketOf(Guid id) =>
        SHA256.HashData(id.ToByteArray())[0] % BucketCount;
}

public sealed class AccountingManifestDto
{
    public string Format { get; set; } = AccountingSyncLayout.ManifestFormat;
    public int SchemaVersion { get; set; } = AccountingSyncLayout.SupportedSchemaVersion;

    /// <summary>HKDF fingerprint of the ledger key; empty/mismatched = hard reject before merge.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class AccountingBucketDto
{
    public string Format { get; set; } = AccountingSyncLayout.BucketFormat;
    public string DeviceId { get; set; } = string.Empty;
    public int Bucket { get; set; }
    public long Generation { get; set; }
    public List<AccountingEnvelopeDto> Records { get; set; } = [];
}

/// <summary>
/// The manifest schema gate: a newer accounting schema stops the
/// accounting line only — diary and vault sync keep running.
/// </summary>
public sealed class AccountingSyncSchemaException(int remoteSchemaVersion)
    : Exception($"Accounting sync schema v{remoteSchemaVersion} is newer than supported v{AccountingSyncLayout.SupportedSchemaVersion}.")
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
    int SkippedRemoteRecords = 0);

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
    private readonly IWebDavClient _client;
    private readonly AccountingService _service;

    public AccountingSyncEngine(IWebDavClient client, AccountingService service)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public Task<AccountingSyncResult> SyncAsync(CancellationToken cancellationToken = default) =>
        SyncAfterAsync(null, cancellationToken);

    // Only the manifest GET may overlap another line. Even minting a local
    // device id waits until the caller rechecks authorization and binding.
    public async Task<AccountingSyncResult> SyncAfterAsync(
        Func<Task>? beforeApply, CancellationToken cancellationToken)
    {
        if (!_service.IsUnlocked)
        {
            throw new DiaryEncryption.DiaryEncryptionLockedException(
                "Accounting sync runs only inside an unlocked session.");
        }

        var manifest = await TryReadManifestAsync(cancellationToken).ConfigureAwait(false);
        if (beforeApply is not null)
        {
            await beforeApply().ConfigureAwait(false);
            if (manifest is not null) ValidateManifest(manifest);
        }

        var store = _service.Store;
        var deviceId = await _service.DeviceIdAsync(cancellationToken)
            .ConfigureAwait(false);

        // Schema + fingerprint gate precedes any MKCOL or merge.
        if (manifest is null)
        {
            await EnsureCollectionsAsync(deviceId, force: false, cancellationToken)
                .ConfigureAwait(false);
            manifest = await CreateManifestAsync(deviceId, cancellationToken)
                .ConfigureAwait(false);
        }

        // 2. Download other devices' changed buckets. Acks are
        //    collected, not written: they land only after the
        //    merge below is durable (must-fix 3), so a crash
        //    mid-round re-downloads instead of losing the merge.
        var remote = new List<AccountingEnvelopeDto>();
        var pendingAcks = new List<(string Key, string ETag)>();
        var downloaded = 0;
        var skippedRemote = 0;
        var devices = await ListDevicesAsync(deviceId, cancellationToken)
            .ConfigureAwait(false);
        // Device directories are recognized by name shape as
        // well as the collection flag: a server whose PROPFIND
        // hrefs omit the trailing slash (and whose resourcetype
        // the adapter could not read) must not make every other
        // device invisible — that failure mode reports a clean
        // 0/0 round while the ledgers never converge
        // (2026-12-19). The devices/ tree contains nothing but
        // device directories, so a 32-hex name IS a device.
        // Collect changed buckets first (ack checks are local),
        // then download concurrently: a first sync can face all
        // 32 buckets of another device, and serial GETs made it
        // wait one round trip per bucket (2026-12-21). Results
        // land in indexed slots so merge input order is stable;
        // acks still write only after the merge is durable.
        var targets = new List<(string DeviceName, string BucketName,
            string Path, string AckKey, string? ListingETag)>();
        // Other-device directory listings are independent
        // PROPFINDs: run them concurrently (the shared request
        // gate caps in-flight HTTP) instead of one round trip
        // per device on first join (2026-12-21 perf pass).
        // Indexed slots keep target order stable; ack checks
        // below stay sequential local reads.
        var otherDevices = devices.Where(d =>
                d.Name != deviceId
                && (d.IsCollection || IsDeviceDirectoryName(d.Name)))
            .ToList();
        var deviceBuckets =
            new IReadOnlyList<WebDavResourceEntry>[otherDevices.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, otherDevices.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                deviceBuckets[index] = await ListOrEmptyAsync(
                    AccountingSyncLayout.DeviceDirectory(otherDevices[index].Name),
                    token).ConfigureAwait(false);
            }).ConfigureAwait(false);
        for (var deviceIndex = 0; deviceIndex < otherDevices.Count; deviceIndex++)
        {
            var device = otherDevices[deviceIndex];
            var buckets = deviceBuckets[deviceIndex];
            foreach (var bucketFile in buckets.Where(b =>
                         !b.IsCollection || IsBucketFileName(b.Name)))
            {
                var path = $"{AccountingSyncLayout.DeviceDirectory(device.Name)}/{bucketFile.Name}";
                var ackKey = AccountingKvKeys.SyncAckEtagPrefix + path;
                var ackedEtag = await store.GetKvAsync(ackKey, cancellationToken)
                    .ConfigureAwait(false);
                if (bucketFile.ETag is not null && bucketFile.ETag == ackedEtag)
                {
                    continue;
                }

                targets.Add((device.Name, bucketFile.Name, path, ackKey, bucketFile.ETag));
            }
        }

        var fetched = new (List<AccountingEnvelopeDto> Records, int Skipped,
            string AckKey, string? ETag)?[targets.Count];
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
                WebDavGetResult got;
                try
                {
                    got = await _client.GetAsync(target.Path, token).ConfigureAwait(false);
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    return;
                }

                var (records, skipped) = ParseBucket(
                    got.Content, target.DeviceName, target.BucketName);
                // 坚果云 GET carries no ETag; the PROPFIND getetag
                // is the ack token (device-proven diary behaviour).
                fetched[index] = (records, skipped, target.AckKey,
                    got.ETag ?? target.ListingETag);
            }).ConfigureAwait(false);
        foreach (var bucket in fetched)
        {
            if (bucket is not { } present)
            {
                continue;
            }

            downloaded++;
            remote.AddRange(present.Records);
            skippedRemote += present.Skipped;
            // Ack only a cleanly parsed bucket: acking a bucket
            // whose records were skipped (undecryptable /
            // malformed) would suppress every future download of
            // it and strand those records forever behind a
            // successful-looking 0/0 round.
            if (present.ETag is not null && present.Skipped == 0)
            {
                pendingAcks.Add((present.AckKey, present.ETag));
            }
        }

        var skippedBeforeMerge = skippedRemote;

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
        foreach (var winner in merge.Winners.Values)
        {
            await store.UpsertAsync(winner, cancellationToken).ConfigureAwait(false);
        }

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

        // Merge is durable — only now ack the downloaded ETags.
        // If any remote record was skipped during merge
        // (undecryptable), ack nothing: the next round must
        // re-download rather than strand those records behind
        // an acked ETag.
        if (skippedRemote == skippedBeforeMerge)
        {
            foreach (var (key, etag) in pendingAcks)
            {
                await store.SetKvAsync(key, etag, cancellationToken).ConfigureAwait(false);
            }
        }
        } // shared gate released; publish below is network-only

        // 4. Publish own buckets (winners + conflict copies),
        //    changed only — but first list the own device
        //    directory: if a bucket vanished server-side (wipe /
        //    manual cleanup) the publish hash must not suppress
        //    the re-upload (must-fix 3).
        var publish = merge.Winners.Values
            .Concat(conflictById.Values.Select(c => c.Envelope))
            .ToList();
        var ownBuckets = await ListOwnBucketsAsync(deviceId,
            devices.Any(d => d.Name == deviceId), cancellationToken)
            .ConfigureAwait(false);
        // Bucket PUTs are independent (single writer, one file
        // per bucket): collect the changed buckets first, then
        // upload concurrently — first join previously paid one
        // serial round trip per bucket (2026-12-21 perf pass).
        // Publish hashes are written back sequentially after
        // the uploads land; a failed round simply re-uploads.
        var uploadJobs = new List<(int Bucket, byte[] Bytes, string Hash,
            string HashKey)>();
        foreach (var group in publish.GroupBy(e => AccountingSyncLayout.BucketOf(e.Id)))
        {
            var records = group.OrderBy(e => e.Id).ToList();
            var bucket = new AccountingBucketDto
            {
                DeviceId = deviceId,
                Bucket = group.Key,
                Generation = records.Max(e => e.LogicalClock),
                Records = records,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(
                bucket, AccountingJsonContext.Default.AccountingBucketDto);
            var hash = Convert.ToHexString(SHA256.HashData(bytes));
            var hashKey = AccountingKvKeys.SyncPublishHashPrefix + group.Key;
            var bucketName = $"bucket-{group.Key:00}.json";
            if (ownBuckets.Contains(bucketName)
                && await store.GetKvAsync(hashKey, cancellationToken).ConfigureAwait(false) == hash)
            {
                continue;
            }

            uploadJobs.Add((group.Key, bytes, hash, hashKey));
        }

        var uploaded = 0;
        if (uploadJobs.Count > 0)
        {
            // Directory rebuild on a vanished own directory is
            // serialised and done at most once per round, even
            // if several concurrent PUTs 404 together.
            using var ensureLock = new SemaphoreSlim(1, 1);
            var collectionsRebuilt = false;
            await Parallel.ForEachAsync(
                uploadJobs,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = cancellationToken,
                },
                async (job, token) =>
                {
                    try
                    {
                        await _client.PutAsync(
                            AccountingSyncLayout.BucketPath(deviceId, job.Bucket),
                            job.Bytes,
                            WebDavWriteCondition.None,
                            "application/json",
                            token).ConfigureAwait(false);
                    }
                    catch (WebDavSyncException ex)
                        when (ex.Kind == WebDavErrorKind.NotFound || ex.StatusCode == 409)
                    {
                        await ensureLock.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            if (!collectionsRebuilt)
                            {
                                await EnsureCollectionsAsync(
                                    deviceId, force: true, token)
                                    .ConfigureAwait(false);
                                collectionsRebuilt = true;
                            }
                        }
                        finally
                        {
                            ensureLock.Release();
                        }

                        await _client.PutAsync(
                            AccountingSyncLayout.BucketPath(deviceId, job.Bucket),
                            job.Bytes,
                            WebDavWriteCondition.None,
                            "application/json",
                            token).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
            foreach (var job in uploadJobs)
            {
                await store.SetKvAsync(job.HashKey, job.Hash, cancellationToken)
                    .ConfigureAwait(false);
                uploaded++;
            }
        }

        var unresolved = conflictById.Values.Count(
            c => c.Payload.ConflictState == AccountingConflictState.Unresolved);
        return new AccountingSyncResult(
            downloaded, uploaded, merge.Winners.Count, newConflicts, unresolved,
            skippedRemote);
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
            || manifest.SchemaVersion > AccountingSyncLayout.SupportedSchemaVersion)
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

    private async Task<AccountingManifestDto> CreateManifestAsync(
        string deviceId, CancellationToken cancellationToken)
    {
        var created = new AccountingManifestDto
        {
            Fingerprint = _service.Fingerprint(),
            UpdatedAt = DateTimeOffset.Now,
            DeviceId = deviceId,
        };
        try
        {
            await _client.PutAsync(
                AccountingSyncLayout.ManifestPath,
                JsonSerializer.SerializeToUtf8Bytes(
                    created, AccountingJsonContext.Default.AccountingManifestDto),
                WebDavWriteCondition.CreateOnly,
                "application/json",
                cancellationToken).ConfigureAwait(false);
            return created;
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Racing first device won: re-read and run the full
            // gate on ITS manifest before merging anything.
            var raced = await TryReadManifestAsync(cancellationToken).ConfigureAwait(false);
            return raced ?? throw new AccountingSyncManifestException(
                "Accounting sync manifest vanished during creation; sync stopped.");
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Collections marker was stale (server wipe): rebuild
            // the tree and create the manifest once more. If a
            // racing device created it meanwhile, the create-only
            // precondition routes through the re-read gate above
            // on the next round.
            await EnsureCollectionsAsync(deviceId, force: true, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                await _client.PutAsync(
                    AccountingSyncLayout.ManifestPath,
                    JsonSerializer.SerializeToUtf8Bytes(
                        created, AccountingJsonContext.Default.AccountingManifestDto),
                    WebDavWriteCondition.CreateOnly,
                    "application/json",
                    cancellationToken).ConfigureAwait(false);
                return created;
            }
            catch (WebDavSyncException retryEx)
                when (retryEx.Kind == WebDavErrorKind.PreconditionFailed)
            {
                var raced = await TryReadManifestAsync(cancellationToken)
                    .ConfigureAwait(false);
                return raced ?? throw new AccountingSyncManifestException(
                    "Accounting sync manifest vanished during creation; sync stopped.");
            }
        }
    }

    /// <summary>
    /// Creates the collection tree once, remembered in kv so idle
    /// rounds spend zero MKCOLs. A 404 later (server wipe) clears
    /// the marker via <paramref name="force"/> and rebuilds.
    /// </summary>
    private async Task EnsureCollectionsAsync(
        string deviceId, bool force, CancellationToken cancellationToken)
    {
        var store = _service.Store;
        if (!force
            && await store.GetKvAsync(
                AccountingKvKeys.SyncCollectionsReady, cancellationToken)
                .ConfigureAwait(false) == deviceId)
        {
            return;
        }

        await _client.CreateCollectionAsync(SyncLayout.Root, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.Root, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.V1Directory, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.DevicesDirectory, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(
            AccountingSyncLayout.DeviceDirectory(deviceId), cancellationToken).ConfigureAwait(false);
        await store.SetKvAsync(
            AccountingKvKeys.SyncCollectionsReady, deviceId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<WebDavResourceEntry>> ListDevicesAsync(
        string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ListAsync(
                AccountingSyncLayout.DevicesDirectory, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Manifest existed but the tree is gone (partial wipe):
            // rebuild collections, then list again.
            await EnsureCollectionsAsync(deviceId, force: true, cancellationToken)
                .ConfigureAwait(false);
            return await _client.ListAsync(
                AccountingSyncLayout.DevicesDirectory, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<HashSet<string>> ListOwnBucketsAsync(
        string deviceId, bool listed, CancellationToken cancellationToken)
    {
        if (!listed)
        {
            await CreateDeviceDirectoryAsync(deviceId, cancellationToken).ConfigureAwait(false);
            return [];
        }

        try
        {
            var entries = await _client.ListAsync(
                AccountingSyncLayout.DeviceDirectory(deviceId), cancellationToken)
                .ConfigureAwait(false);
            return entries
                .Where(e => !e.IsCollection || IsBucketFileName(e.Name))
                .Select(e => e.Name)
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            await CreateDeviceDirectoryAsync(deviceId, cancellationToken).ConfigureAwait(false);
            return [];
        }
    }

    private async Task CreateDeviceDirectoryAsync(string deviceId, CancellationToken cancellationToken)
    {
        // devices/ was listed in this round. Only rebuild ancestors if the
        // child MKCOL itself reports a missing parent.
        try
        {
            await _client.CreateCollectionAsync(
                AccountingSyncLayout.DeviceDirectory(deviceId), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound || ex.StatusCode == 409)
        {
            await EnsureCollectionsAsync(deviceId, force: true, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<WebDavResourceEntry>> ListOrEmptyAsync(
        string path, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.ListAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return [];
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
