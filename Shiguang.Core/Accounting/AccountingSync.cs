using System.Security.Cryptography;
using System.Text;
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
/// </summary>
public static class AccountingSyncLayout
{
    public const string Root = SyncLayout.Root + "/accounting";
    public const string V1Directory = Root + "/v1";
    public const string ManifestPath = V1Directory + "/manifest.json";
    public const string DevicesDirectory = V1Directory + "/devices";
    public const int BucketCount = 32;
    public const int SupportedSchemaVersion = 1;

    public static string DeviceDirectory(string deviceId) => $"{DevicesDirectory}/{deviceId}";

    public static string BucketPath(string deviceId, int bucket) =>
        $"{DeviceDirectory(deviceId)}/bucket-{bucket:00}.json";

    public static int BucketOf(Guid id) =>
        SHA256.HashData(id.ToByteArray())[0] % BucketCount;
}

public sealed class AccountingManifestDto
{
    public string Format { get; set; } = "shiguang-accounting-sync/v1";
    public int SchemaVersion { get; set; } = AccountingSyncLayout.SupportedSchemaVersion;
    public DateTimeOffset UpdatedAt { get; set; }
    public string DeviceId { get; set; } = string.Empty;
}

public sealed class AccountingBucketDto
{
    public string Format { get; set; } = "shiguang-accounting-bucket/v1";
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

public sealed record AccountingSyncResult(
    int DownloadedBuckets,
    int UploadedBuckets,
    int MergedRecords,
    int NewConflicts,
    int UnresolvedConflicts);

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

    public async Task<AccountingSyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        if (!_service.IsUnlocked)
        {
            throw new DiaryEncryption.DiaryEncryptionLockedException(
                "Accounting sync runs only inside an unlocked session.");
        }

        var store = _service.Store;
        var deviceId = await _service.DeviceIdAsync(cancellationToken).ConfigureAwait(false);

        await _client.CreateCollectionAsync(SyncLayout.Root, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.Root, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.V1Directory, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(AccountingSyncLayout.DevicesDirectory, cancellationToken).ConfigureAwait(false);
        await _client.CreateCollectionAsync(
            AccountingSyncLayout.DeviceDirectory(deviceId), cancellationToken).ConfigureAwait(false);

        await EnsureManifestAsync(deviceId, cancellationToken).ConfigureAwait(false);

        // Download other devices' changed buckets.
        var remote = new List<AccountingEnvelopeDto>();
        var downloaded = 0;
        var devices = await ListOrEmptyAsync(AccountingSyncLayout.DevicesDirectory, cancellationToken)
            .ConfigureAwait(false);
        foreach (var device in devices.Where(d => d.IsCollection && d.Name != deviceId))
        {
            var buckets = await ListOrEmptyAsync(
                AccountingSyncLayout.DeviceDirectory(device.Name), cancellationToken)
                .ConfigureAwait(false);
            foreach (var bucketFile in buckets.Where(b => !b.IsCollection))
            {
                var path = $"{AccountingSyncLayout.DeviceDirectory(device.Name)}/{bucketFile.Name}";
                var ackKey = AccountingKvKeys.SyncAckEtagPrefix + path;
                var ackedEtag = await store.GetKvAsync(ackKey, cancellationToken).ConfigureAwait(false);
                if (bucketFile.ETag is not null && bucketFile.ETag == ackedEtag)
                {
                    continue;
                }

                WebDavGetResult got;
                try
                {
                    got = await _client.GetAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    continue;
                }

                var bucket = JsonSerializer.Deserialize(
                    got.Content, AccountingJsonContext.Default.AccountingBucketDto);
                if (bucket is null)
                {
                    continue;
                }

                remote.AddRange(bucket.Records);
                downloaded++;
                var etag = got.ETag ?? bucketFile.ETag;
                if (etag is not null)
                {
                    await store.SetKvAsync(ackKey, etag, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        // Merge local + remote (conflict copies included as candidates
        // so a loser re-presented reproduces the same inbox row).
        var local = await store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        var localConflicts = local
            .Where(e => e.Kind == AccountingRecordKind.Conflict)
            .Select(e => _service.Decrypt(e))
            .ToList();
        var candidates = new List<AccountingEnvelopeDto>();
        candidates.AddRange(local);
        candidates.AddRange(remote);
        foreach (var conflict in localConflicts)
        {
            if (conflict.Payload.ConflictLoser is { } loser)
            {
                candidates.Add(loser);
            }
        }

        var merge = AccountingSyncMerge.Merge(candidates);
        foreach (var winner in merge.Winners.Values)
        {
            await store.UpsertAsync(winner, cancellationToken).ConfigureAwait(false);
        }

        // Conflict copies: union local + remote by deterministic id;
        // resolved beats unresolved; then add freshly detected losers.
        var conflictById = new Dictionary<Guid, AccountingRecord>();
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
            ConsiderConflict(_service.Decrypt(envelope));
        }

        var newConflicts = 0;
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
                Cipher = _service.EncryptPayload(conflictId, payload),
            };
            conflictById[conflictId] = new AccountingRecord(envelope, payload);
            newConflicts++;
        }

        // A conflict whose loser is now an ancestor of the winner
        // (resolved keep-loser elsewhere) auto-clears.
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
                envelope.Cipher = _service.EncryptPayload(conflict.Id, payload);
                conflictById[conflict.Id] = new AccountingRecord(envelope, payload);
            }

            await store.UpsertAsync(conflictById[conflict.Id].Envelope, cancellationToken)
                .ConfigureAwait(false);
        }

        // Publish own buckets (winners + conflict copies), changed only.
        var publish = merge.Winners.Values
            .Concat(conflictById.Values.Select(c => c.Envelope))
            .ToList();
        var uploaded = 0;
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
            if (await store.GetKvAsync(hashKey, cancellationToken).ConfigureAwait(false) == hash)
            {
                continue;
            }

            await _client.PutAsync(
                AccountingSyncLayout.BucketPath(deviceId, group.Key),
                bytes,
                WebDavWriteCondition.None,
                "application/json",
                cancellationToken).ConfigureAwait(false);
            await store.SetKvAsync(hashKey, hash, cancellationToken).ConfigureAwait(false);
            uploaded++;
        }

        var unresolved = conflictById.Values.Count(
            c => c.Payload.ConflictState == AccountingConflictState.Unresolved);
        return new AccountingSyncResult(
            downloaded, uploaded, merge.Winners.Count, newConflicts, unresolved);
    }

    public static Guid ConflictIdFor(AccountingEnvelopeDto loser) =>
        AccountingDeterministicId.For($"conflict:{loser.Id}:{loser.VersionId}");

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

    private async Task EnsureManifestAsync(string deviceId, CancellationToken cancellationToken)
    {
        try
        {
            var got = await _client.GetAsync(AccountingSyncLayout.ManifestPath, cancellationToken)
                .ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize(
                got.Content, AccountingJsonContext.Default.AccountingManifestDto);
            if (manifest is not null
                && manifest.SchemaVersion > AccountingSyncLayout.SupportedSchemaVersion)
            {
                throw new AccountingSyncSchemaException(manifest.SchemaVersion);
            }

            return;
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // First device creates it; create-only so a racing
            // device never overwrites a newer manifest.
        }

        var created = new AccountingManifestDto
        {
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
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Another device created it first; next round reads it.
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
}
