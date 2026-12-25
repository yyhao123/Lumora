using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;

namespace Shiguang.Tests.DiaryLayoutBenchmark;

internal enum LayoutStrategy
{
    ControlPerEntry,
    MonthA,
    QuarterB,
    Bucket64C,
}

internal static class LayoutGrouping
{
    public const int MaxPackBytes = 4 * 1024 * 1024;
    public const int MaxPackEntries = 500;

    public static string Name(LayoutStrategy strategy) => strategy switch
    {
        LayoutStrategy.ControlPerEntry => "Control-PerEntry",
        LayoutStrategy.MonthA => "A-Month",
        LayoutStrategy.QuarterB => "B-Quarter",
        LayoutStrategy.Bucket64C => "C-Bucket64",
        _ => throw new ArgumentOutOfRangeException(nameof(strategy), strategy, null),
    };

    /// <summary>
    /// Pure, deterministic, timezone-independent grouping function.
    /// Uses business DateOnly for A/B and SHA-256(UTF-8 lowercase D)[0] &amp; 0x3F for C.
    /// </summary>
    public static string GroupKey(LayoutStrategy strategy, Guid entryId, DateOnly diaryDate) => strategy switch
    {
        LayoutStrategy.ControlPerEntry => $"e-{entryId:N}",
        LayoutStrategy.MonthA => $"y{diaryDate.Year:D4}-m{diaryDate.Month:D2}",
        LayoutStrategy.QuarterB => $"y{diaryDate.Year:D4}-q{((diaryDate.Month - 1) / 3) + 1}",
        LayoutStrategy.Bucket64C => $"b{BenchmarkDataset.Bucket64(entryId):D2}",
        _ => throw new ArgumentOutOfRangeException(nameof(strategy), strategy, null),
    };
}

internal sealed record PackIndexItem(
    [property: JsonPropertyName("id")] string EntryId,
    [property: JsonPropertyName("h")] string SemanticHash,
    [property: JsonPropertyName("sha")] string PayloadSha256,
    [property: JsonPropertyName("off")] int Offset,
    [property: JsonPropertyName("len")] int Length);

internal sealed record PackedEntryLocation(
    [property: JsonPropertyName("pack")] string PackPath,
    [property: JsonPropertyName("grp")] string GroupKey,
    [property: JsonPropertyName("off")] int Offset,
    [property: JsonPropertyName("len")] int Length,
    [property: JsonPropertyName("sha")] string PayloadSha256);

internal sealed record GroupedDescriptor(
    [property: JsonPropertyName("t")] string ObjectType,
    [property: JsonPropertyName("id")] string ObjectId,
    [property: JsonPropertyName("h")] string SemanticHash,
    [property: JsonPropertyName("p")] string? ParentHash,
    [property: JsonPropertyName("anc")] List<string>? Ancestors,
    [property: JsonPropertyName("d")] string DeviceId,
    [property: JsonPropertyName("hlc")] long EditHlc,
    [property: JsonPropertyName("seq")] long PublishSeq,
    [property: JsonPropertyName("del")] bool Deleted,
    [property: JsonPropertyName("loc")] PackedEntryLocation Location)
{
    public SyncObjectDescriptor ToCoreDescriptor()
    {
        Dictionary<string, JsonElement>? ext = null;
        if (Ancestors is { Count: > 0 })
        {
            ext = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [SyncMergeCore.AncestorChainExtensionKey] = JsonSerializer.SerializeToElement(Ancestors),
            };
        }

        return new SyncObjectDescriptor
        {
            ObjectType = ObjectType,
            ObjectId = ObjectId,
            SemanticHash = SemanticHash,
            ParentHash = ParentHash,
            DeviceId = DeviceId,
            EditHlc = EditHlc,
            PublishSeq = PublishSeq,
            Deleted = Deleted,
            ExtensionData = ext,
        };
    }
}

internal sealed record GroupedManifest
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("strategy")] public string Strategy { get; init; } = "";
    [JsonPropertyName("descriptors")] public List<GroupedDescriptor> Descriptors { get; init; } = [];
    [JsonPropertyName("tombstones")] public List<SyncTombstoneRecord> Tombstones { get; init; } = [];
    [JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

internal static class GroupedPackCodec
{
    private static readonly byte[] Magic = "SGPACK01"u8.ToArray();

    public static byte[] Encode(IReadOnlyList<(string EntryId, string SemanticHash, byte[] PayloadBytes)> items)
    {
        var index = new List<PackIndexItem>(items.Count);
        var offset = 0;
        foreach (var (entryId, hash, payload) in items)
        {
            index.Add(new PackIndexItem(
                entryId,
                hash,
                SyncKeyDerivation.Sha256Hex(payload),
                offset,
                payload.Length));
            offset += payload.Length;
        }

        var indexBytes = JsonSerializer.SerializeToUtf8Bytes(index);
        var total = Magic.Length + 4 + indexBytes.Length + offset;
        var buffer = new byte[total];
        var pos = 0;
        Magic.CopyTo(buffer, pos);
        pos += Magic.Length;
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(pos, 4), indexBytes.Length);
        pos += 4;
        indexBytes.CopyTo(buffer, pos);
        pos += indexBytes.Length;
        foreach (var (_, _, payload) in items)
        {
            payload.CopyTo(buffer, pos);
            pos += payload.Length;
        }

        return buffer;
    }

    public static (List<PackIndexItem> Index, int PayloadStart)? TryDecode(byte[] data)
    {
        if (data.Length < Magic.Length + 4)
        {
            return null;
        }

        if (!data.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            return null;
        }

        var indexLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(Magic.Length, 4));
        if (indexLen <= 0 || Magic.Length + 4 + indexLen > data.Length)
        {
            return null;
        }

        List<PackIndexItem>? index;
        try
        {
            index = JsonSerializer.Deserialize<List<PackIndexItem>>(
                data.AsSpan(Magic.Length + 4, indexLen));
        }
        catch (JsonException)
        {
            return null;
        }

        if (index is null)
        {
            return null;
        }

        var payloadStart = Magic.Length + 4 + indexLen;
        var payloadTotal = data.Length - payloadStart;
        foreach (var item in index)
        {
            if (item.Offset < 0 || item.Length < 0 || item.Offset + item.Length > payloadTotal)
            {
                return null;
            }
        }

        return (index, payloadStart);
    }

    public static byte[]? ExtractPayload(byte[] packData, PackedEntryLocation loc)
    {
        var decoded = TryDecode(packData);
        if (decoded is null)
        {
            return null;
        }

        var (index, payloadStart) = decoded.Value;
        var item = index.FirstOrDefault(i => i.Offset == loc.Offset && i.Length == loc.Length);
        if (item is null || !string.Equals(item.PayloadSha256, loc.PayloadSha256, StringComparison.Ordinal))
        {
            return null;
        }

        var slice = packData.AsSpan(payloadStart + loc.Offset, loc.Length).ToArray();
        if (!string.Equals(SyncKeyDerivation.Sha256Hex(slice), loc.PayloadSha256, StringComparison.Ordinal))
        {
            return null;
        }

        return slice;
    }
}

/// <summary>
/// Test-only grouped-pack sharded sync device prototype shared identically
/// across Control-PerEntry, A-Month, B-Quarter, and C-Bucket64.
/// Only the grouping function differs between strategies.
/// </summary>
internal sealed class GroupedSyncDevice
{
    public string DeviceId { get; }
    public string LibraryId { get; }
    public LayoutStrategy Strategy { get; }
    public string Root { get; }
    public BenchmarkDavClient Client { get; }
    public IDiaryEncryptionSession Session { get; }

    public string MarkerPath => $"{Root}/library.json";
    public string ManifestsDir => $"{Root}/manifests";
    public string PacksDir => $"{Root}/packs";
    public string AttachmentsDir => $"{Root}/attachments";
    public string OwnManifestPath => $"{ManifestsDir}/{DeviceId}.json";

    // Local authoritative entry state (synthetic DB replacement for prototype).
    private readonly Dictionary<Guid, SyntheticDiary> _localEntries = new();
    private readonly HashSet<Guid> _localTombstones = new();

    // Sync metadata / baselines / authored state.
    private readonly Dictionary<Guid, string> _baselineHashes = new();
    private readonly Dictionary<Guid, List<string>> _knownAncestors = new();
    private readonly Dictionary<Guid, (string GroupKey, string SemanticHash, long PublishSeq, long EditHlc, string? ParentHash, PackedEntryLocation Location)> _ownAuthored = new();
    private readonly Dictionary<Guid, (string PayloadHash, SyncEntryPayload Payload, byte[] WireBytes)> _encodedCache = new();
    private readonly HashSet<string> _ensuredDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _packCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GroupedManifest> _manifestCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _uploadedAttachments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _localAttachments = new(StringComparer.Ordinal);

    private long _lastHlc;
    private long _ownRevision;
    private long _maxObservedSeq;
    private readonly Dictionary<Guid, (string SemanticHash, long PublishSeq)> _pendingPublish = new();

    public long LastChangedBodyCipherBytes { get; private set; }
    public long LastBodyUploadCipherBytes { get; private set; }
    public int LastSplitPackCount { get; private set; }
    public bool SimulateCrashBeforeManifestPut { get; set; }
    public bool SimulateCrashAfterReadBackBeforeAck { get; set; }

    public GroupedSyncDevice(
        string deviceId,
        string libraryId,
        LayoutStrategy strategy,
        string root,
        BenchmarkDavClient client,
        IDiaryEncryptionSession session)
    {
        DeviceId = deviceId;
        LibraryId = libraryId;
        Strategy = strategy;
        Root = root.Trim('/');
        Client = client;
        Session = session;
    }

    public void PutLocal(SyntheticDiary entry)
    {
        if (!_localTombstones.Contains(entry.Id))
        {
            _localEntries[entry.Id] = entry;
            _encodedCache.Remove(entry.Id);
        }
    }

    public void PermanentlyDeleteLocal(Guid id)
    {
        _localTombstones.Add(id);
        _localEntries.Remove(id);
        _encodedCache.Remove(id);
    }

    public void ClearLocalCaches()
    {
        _packCache.Clear();
        _manifestCache.Clear();
        _ensuredDirs.Clear();
    }

    public void ClearAllLocalState()
    {
        _localEntries.Clear();
        _localTombstones.Clear();
        _baselineHashes.Clear();
        _knownAncestors.Clear();
        _ownAuthored.Clear();
        _encodedCache.Clear();
        _ensuredDirs.Clear();
        _packCache.Clear();
        _manifestCache.Clear();
        _uploadedAttachments.Clear();
        _localAttachments.Clear();
        _pendingPublish.Clear();
        _lastHlc = 0;
        _ownRevision = 0;
        _maxObservedSeq = 0;
    }

    public IReadOnlyDictionary<Guid, (string SemanticHash, string Body, DateOnly DiaryDate, bool IsDeleted, List<string> AttachmentHashes)> SnapshotView()
    {
        var result = new Dictionary<Guid, (string, string, DateOnly, bool, List<string>)>(_localEntries.Count);
        foreach (var (id, e) in _localEntries)
        {
            var attHashes = e.Attachments.Select(a => a.ContentHash).OrderBy(x => x, StringComparer.Ordinal).ToList();
            result[id] = (ComputeSemanticHash(e), e.Body, e.DiaryDate, e.IsDeleted, attHashes);
        }

        return result;
    }

    public IReadOnlySet<Guid> TombstoneView => _localTombstones;

    public string ComputeSemanticHash(SyntheticDiary e)
    {
        var attMeta = e.Attachments.Select(a => new SyncAttachmentMetadata
        {
            AttachmentId = a.AttachmentId.ToString("D").ToLowerInvariant(),
            ContentHash = a.ContentHash,
            FileName = a.FileName,
            ContentType = a.ContentType,
            Kind = a.Kind,
            SizeBytes = a.SizeBytes ?? a.PlainBytes.LongLength,
            EncryptionVersion = AttachmentCrypto.CurrentVersion,
        }).ToList();

        var canonical = SyncCanonicalPayloads.Entry(
            e.Id, e.BookId, e.Title, EntryEditorMode.Markdown, e.DiaryDate,
            e.CreatedAt, null, null, null, false, false,
            e.IsDeleted ? e.UpdatedAt : null, e.Tags, attMeta, e.Body);
        return Session.ComputeSyncSemanticHash(SyncKeyDerivation.EntryLabel, canonical);
    }

    private async Task EnsureCollectionAsync(string path, CancellationToken ct)
    {
        var norm = path.Trim('/');
        if (_ensuredDirs.Contains(norm))
        {
            return;
        }

        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current = current.Length == 0 ? part : $"{current}/{part}";
            if (_ensuredDirs.Contains(current))
            {
                continue;
            }

            await RetryTransientAsync(
                () => Client.CreateCollectionAsync(current, ct), ct).ConfigureAwait(false);
            _ensuredDirs.Add(current);
        }
    }

    private async Task<T> RetryTransientAsync<T>(Func<Task<T>> op, CancellationToken ct, int maxRetries = 3)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await op().ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (
                attempt < maxRetries &&
                ex.Kind is WebDavErrorKind.TooManyRequests or WebDavErrorKind.ServerError or WebDavErrorKind.NetworkError)
            {
                Client.RecordRetry();
                if (ex.Kind == WebDavErrorKind.TooManyRequests)
                {
                    Client.Clock.Advance(TimeSpan.FromSeconds(5 * (attempt + 1)));
                }
            }
        }
    }

    private async Task RetryTransientAsync(Func<Task> op, CancellationToken ct, int maxRetries = 3)
    {
        await RetryTransientAsync(async () =>
        {
            await op().ConfigureAwait(false);
            return true;
        }, ct, maxRetries).ConfigureAwait(false);
    }

    private byte[] SignAndSerializeManifest(GroupedManifest manifest)
    {
        var unsigned = manifest with { Hmac = "" };
        var canonical = JsonSerializer.SerializeToUtf8Bytes(unsigned);
        var hmac = Session.ComputeSyncManifestHmac(canonical);
        return JsonSerializer.SerializeToUtf8Bytes(manifest with { Hmac = hmac });
    }

    private GroupedManifest? VerifyAndDeserializeManifest(byte[] bytes, string expectedDeviceId)
    {
        GroupedManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<GroupedManifest>(bytes);
        }
        catch (JsonException)
        {
            return null;
        }

        if (manifest is null
            || manifest.Schema != 1
            || !string.Equals(manifest.LibraryId, LibraryId, StringComparison.Ordinal)
            || !string.Equals(manifest.DeviceId, expectedDeviceId, StringComparison.Ordinal)
            || !string.Equals(manifest.Strategy, LayoutGrouping.Name(Strategy), StringComparison.Ordinal))
        {
            return null;
        }

        var unsigned = manifest with { Hmac = "" };
        var canonical = JsonSerializer.SerializeToUtf8Bytes(unsigned);
        var expectedHmac = Session.ComputeSyncManifestHmac(canonical);
        return string.Equals(expectedHmac, manifest.Hmac, StringComparison.Ordinal) ? manifest : null;
    }

    private async Task<(SyncEntryPayload Payload, byte[] WireBytes, string SemanticHash)> EncodeEntryAsync(
        SyntheticDiary entry, CancellationToken ct)
    {
        var semanticHash = ComputeSemanticHash(entry);
        if (entry.Attachments.Count == 0 && _encodedCache.TryGetValue(entry.Id, out var cached) && cached.PayloadHash == semanticHash)
        {
            return (cached.Payload, cached.WireBytes, semanticHash);
        }

        var attRefs = new List<SyncAttachmentRef>(entry.Attachments.Count);
        foreach (var att in entry.Attachments)
        {
            var objId = att.AttachmentId.ToString("N").ToLowerInvariant();
            var attPath = $"{AttachmentsDir}/{objId}.bin";
            if (!_uploadedAttachments.Contains(objId))
            {
                await EnsureCollectionAsync(AttachmentsDir, ct).ConfigureAwait(false);
                var dek = new byte[32];
                System.Security.Cryptography.RandomNumberGenerator.Fill(dek);
                byte[] cipherBytes;
                using (var ms = new MemoryStream())
                using (var src = new MemoryStream(att.PlainBytes))
                {
                    await AttachmentCrypto.EncryptAsync(src, ms, dek, cancellationToken: ct).ConfigureAwait(false);
                    cipherBytes = ms.ToArray();
                }

                var wrappedDek = Session.WrapAttachmentDek(att.AttachmentId, entry.Id, dek);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(dek);

                await RetryTransientAsync(
                    () => Client.PutAsync(attPath, cipherBytes, WebDavWriteCondition.None, "application/octet-stream", ct), ct)
                    .ConfigureAwait(false);
                _localAttachments[attPath] = cipherBytes;
                _uploadedAttachments.Add(objId);

                var meta = new SyncAttachmentMetadata
                {
                    AttachmentId = att.AttachmentId.ToString("D").ToLowerInvariant(),
                    ContentHash = att.ContentHash,
                    FileName = att.FileName,
                    ContentType = att.ContentType,
                    Kind = att.Kind,
                    SizeBytes = att.PlainBytes.LongLength,
                    EncryptionVersion = AttachmentCrypto.CurrentVersion,
                    WrappedDek = Convert.ToBase64String(wrappedDek),
                };
                var encMeta = Session.EncryptAttachmentMetadata(
                    entry.Id, objId, JsonSerializer.Serialize(meta));
                attRefs.Add(new SyncAttachmentRef { Obj = objId, Enc = encMeta, Missing = false });
            }
            else
            {
                var dek = new byte[32];
                System.Security.Cryptography.RandomNumberGenerator.Fill(dek);
                var wrappedDek = Session.WrapAttachmentDek(att.AttachmentId, entry.Id, dek);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(dek);
                var meta = new SyncAttachmentMetadata
                {
                    AttachmentId = att.AttachmentId.ToString("D").ToLowerInvariant(),
                    ContentHash = att.ContentHash,
                    FileName = att.FileName,
                    ContentType = att.ContentType,
                    Kind = att.Kind,
                    SizeBytes = att.PlainBytes.LongLength,
                    EncryptionVersion = AttachmentCrypto.CurrentVersion,
                    WrappedDek = Convert.ToBase64String(wrappedDek),
                };
                var encMeta = Session.EncryptAttachmentMetadata(
                    entry.Id, objId, JsonSerializer.Serialize(meta));
                attRefs.Add(new SyncAttachmentRef { Obj = objId, Enc = encMeta, Missing = false });
            }
        }

        var envelope = Session.EncryptContent(entry.Id, entry.Body);
        var payload = new SyncEntryPayload
        {
            Id = entry.Id.ToString("D").ToLowerInvariant(),
            BookId = entry.BookId.ToString("D").ToLowerInvariant(),
            Title = entry.Title,
            EditorMode = nameof(EntryEditorMode.Markdown),
            DiaryDate = entry.DiaryDate.ToString("yyyy-MM-dd"),
            CreatedAt = SyncCanonicalPayloads.FormatTimestamp(entry.CreatedAt),
            UpdatedAt = SyncCanonicalPayloads.FormatTimestamp(entry.UpdatedAt),
            DeletedAt = entry.IsDeleted ? SyncCanonicalPayloads.FormatTimestamp(entry.UpdatedAt) : null,
            Tags = entry.Tags.ToList(),
            Attachments = attRefs,
            ContentEnvelope = envelope,
            Encryption = new SyncEncryptionInfo(),
            WordCount = entry.Body.Length,
        };
        var wireBytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        _encodedCache[entry.Id] = (semanticHash, payload, wireBytes);
        return (payload, wireBytes, semanticHash);
    }

    public async Task InitializeLibraryAsync(CancellationToken ct = default)
    {
        await EnsureCollectionAsync(Root, ct).ConfigureAwait(false);
        await EnsureCollectionAsync(ManifestsDir, ct).ConfigureAwait(false);
        await EnsureCollectionAsync(PacksDir, ct).ConfigureAwait(false);
        var marker = JsonSerializer.SerializeToUtf8Bytes(new
        {
            libraryId = LibraryId,
            strategy = LayoutGrouping.Name(Strategy),
            mode = SyncMode.Sharded,
            keyFingerprint = Session.SyncKeyFingerprint,
        });
        await RetryTransientAsync(
            () => Client.PutAsync(MarkerPath, marker, WebDavWriteCondition.None, "application/json", ct), ct)
            .ConfigureAwait(false);
    }

    public async Task SyncAsync(CancellationToken ct = default, bool reconcileOnly = false, bool allowHotCache = true)
    {
        LastChangedBodyCipherBytes = 0;
        LastBodyUploadCipherBytes = 0;
        LastSplitPackCount = 0;

        // 1. Read marker (validates library exists).
        var markerGot = await RetryTransientAsync(
            () => Client.GetAsync(MarkerPath, ct), ct).ConfigureAwait(false);
        if (markerGot.Content.Length == 0)
        {
            throw new InvalidOperationException("Empty library marker.");
        }

        // 2. List all manifests and read them (bounded concurrency 4).
        IReadOnlyList<WebDavResourceEntry> manifestEntries;
        try
        {
            manifestEntries = await RetryTransientAsync(
                () => Client.ListAsync(ManifestsDir, ct), ct).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            manifestEntries = [];
        }

        var remoteManifests = new ConcurrentDictionary<string, GroupedManifest>(StringComparer.Ordinal);
        var manifestFiles = manifestEntries
            .Where(e => !e.IsCollection && e.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();

        await Parallel.ForEachAsync(
            manifestFiles,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (file, token) =>
            {
                var devId = file.Name[..^5];
                var path = $"{ManifestsDir}/{file.Name}";
                var got = await RetryTransientAsync(() => Client.GetAsync(path, token), token).ConfigureAwait(false);
                var parsed = VerifyAndDeserializeManifest(got.Content, devId);
                if (parsed is null)
                {
                    throw new InvalidDataException($"Manifest HMAC/schema invalid: {path}");
                }

                remoteManifests[devId] = parsed;
                if (allowHotCache)
                {
                    _manifestCache[devId] = parsed;
                }
            }).ConfigureAwait(false);

        // Reconcile pending publish from a prior crashed/lost-response round!
        if (remoteManifests.TryGetValue(DeviceId, out var remoteOwn))
        {
            _ownRevision = Math.Max(_ownRevision, remoteOwn.Revision);
            foreach (var d in remoteOwn.Descriptors)
            {
                var id = Guid.Parse(d.ObjectId);
                _ownAuthored[id] = (d.Location.GroupKey, d.SemanticHash, d.PublishSeq, d.EditHlc, d.ParentHash, d.Location);
                _baselineHashes[id] = d.SemanticHash;
                _pendingPublish.Remove(id);
            }
        }

        // 3. Collect all remote candidates & tombstones.
        var candidatesById = new Dictionary<Guid, List<(GroupedDescriptor Desc, SyncObjectDescriptor Core)>>();
        var remoteTombstones = new HashSet<Guid>();
        foreach (var manifest in remoteManifests.Values)
        {
            foreach (var t in manifest.Tombstones)
            {
                if (Guid.TryParse(t.ObjectId, out var tid))
                {
                    remoteTombstones.Add(tid);
                    _lastHlc = HybridLogicalClock.Observe(_lastHlc, t.DeletedHlc);
                }
            }

            foreach (var d in manifest.Descriptors)
            {
                _maxObservedSeq = Math.Max(_maxObservedSeq, d.PublishSeq);
                _lastHlc = HybridLogicalClock.Observe(_lastHlc, d.EditHlc);
                var id = Guid.Parse(d.ObjectId);
                if (!candidatesById.TryGetValue(id, out var list))
                {
                    list = [];
                    candidatesById[id] = list;
                }

                list.Add((d, d.ToCoreDescriptor()));
            }
        }

        // Apply terminal tombstones locally.
        foreach (var tid in remoteTombstones)
        {
            _localTombstones.Add(tid);
            _localEntries.Remove(tid);
            _baselineHashes.Remove(tid);
            _ownAuthored.Remove(tid);
        }

        // 4. Plan pulls and pushes using real SyncMergeCore.
        var allIds = new HashSet<Guid>(_localEntries.Keys);
        foreach (var id in candidatesById.Keys)
        {
            if (!_localTombstones.Contains(id))
            {
                allIds.Add(id);
            }
        }

        var toPull = new List<GroupedDescriptor>();
        var toPush = new List<(Guid Id, SyntheticDiary Entry, string Hash, string? ParentHash, List<string> Anc)>();
        var converged = new List<(Guid Id, string Hash)>();

        foreach (var id in allIds.OrderBy(x => x))
        {
            var hasLocal = _localEntries.TryGetValue(id, out var localEntry);
            var localHash = hasLocal ? ComputeSemanticHash(localEntry!) : null;
            _baselineHashes.TryGetValue(id, out var baselineHash);

            SyncObjectDescriptor? remoteWinnerCore = null;
            GroupedDescriptor? remoteWinnerGrouped = null;
            if (candidatesById.TryGetValue(id, out var cands))
            {
                var reduced = SyncMergeCore.ReduceCandidates(
                    cands.Select(c => c.Core).ToList(), baselineHash);
                remoteWinnerCore = reduced.Remote;
                if (remoteWinnerCore is not null)
                {
                    remoteWinnerGrouped = cands.First(c =>
                        c.Desc.SemanticHash == remoteWinnerCore.SemanticHash
                        && c.Desc.DeviceId == remoteWinnerCore.DeviceId).Desc;
                }
            }

            var remoteHash = remoteWinnerCore?.SemanticHash;
            var cls = SyncMergeCore.Classify(localHash, baselineHash, remoteHash);
            switch (cls)
            {
                case MergeClassification.NoChange:
                    break;
                case MergeClassification.ConvergedBothChanged:
                    converged.Add((id, localHash!));
                    break;
                case MergeClassification.FastForwardPull:
                    toPull.Add(remoteWinnerGrouped!);
                    break;
                case MergeClassification.FastForwardPush:
                    if (hasLocal && !reconcileOnly)
                    {
                        var anc = BuildAncestors(id, baselineHash, remoteWinnerCore);
                        toPush.Add((id, localEntry!, localHash!, baselineHash, anc));
                    }

                    break;
                case MergeClassification.Conflict:
                    if (!hasLocal || reconcileOnly)
                    {
                        toPull.Add(remoteWinnerGrouped!);
                    }
                    else if (remoteWinnerCore is not null && SyncMergeCore.IsAncestorOf(localHash, remoteWinnerCore))
                    {
                        toPull.Add(remoteWinnerGrouped!);
                    }
                    else if (remoteWinnerCore is not null && _pendingPublish.TryGetValue(id, out var pending)
                             && pending.SemanticHash == localHash)
                    {
                        // Previously stamped local pending version — compare using real total order!
                        var localDesc = new SyncObjectDescriptor
                        {
                            ObjectType = SyncObjectType.Entry,
                            ObjectId = id.ToString("D").ToLowerInvariant(),
                            SemanticHash = localHash!,
                            DeviceId = DeviceId,
                            PublishSeq = pending.PublishSeq,
                        };
                        if (SyncMergeCore.CompareVersions(localDesc, remoteWinnerCore) >= 0)
                        {
                            var anc = BuildAncestors(id, baselineHash, remoteWinnerCore);
                            toPush.Add((id, localEntry!, localHash!, baselineHash, anc));
                        }
                        else
                        {
                            toPull.Add(remoteWinnerGrouped!);
                        }
                    }
                    else
                    {
                        // New local edit published later wins (publish-order policy).
                        var anc = BuildAncestors(id, baselineHash, remoteWinnerCore);
                        toPush.Add((id, localEntry!, localHash!, baselineHash, anc));
                    }

                    break;
            }
        }

        foreach (var (id, hash) in converged)
        {
            _baselineHashes[id] = hash;
        }

        // 5. Pull required packs (deduplicated per pack path, bounded concurrency 4).
        if (toPull.Count > 0)
        {
            var packPaths = toPull.Select(d => d.Location.PackPath).Distinct(StringComparer.Ordinal).ToList();
            var fetchedPacks = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var packsToDownload = packPaths
                .Where(p => !(allowHotCache && _packCache.TryGetValue(p, out var cached) && TryUseCachedPack(p, cached, fetchedPacks)))
                .ToList();

            await Parallel.ForEachAsync(
                packsToDownload,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (packPath, token) =>
                {
                    var got = await RetryTransientAsync(() => Client.GetAsync(packPath, token), token).ConfigureAwait(false);
                    var decoded = GroupedPackCodec.TryDecode(got.Content);
                    if (decoded is null)
                    {
                        throw new InvalidDataException($"Corrupt or truncated pack: {packPath}");
                    }

                    fetchedPacks[packPath] = got.Content;
                    if (allowHotCache)
                    {
                        _packCache[packPath] = got.Content;
                    }
                }).ConfigureAwait(false);

            foreach (var desc in toPull)
            {
                var packBytes = fetchedPacks[desc.Location.PackPath];
                var payloadBytes = GroupedPackCodec.ExtractPayload(packBytes, desc.Location)
                    ?? throw new InvalidDataException($"Pack payload missing/corrupt for {desc.ObjectId} in {desc.Location.PackPath}");

                var payload = JsonSerializer.Deserialize<SyncEntryPayload>(payloadBytes)
                    ?? throw new InvalidDataException($"Invalid entry payload JSON for {desc.ObjectId}");
                if (!SyncPayloadCrypto.IsAcceptable(payload.Encryption))
                {
                    throw new InvalidDataException($"Rejected encryption info for {desc.ObjectId}");
                }

                var entryId = Guid.Parse(payload.Id);
                var body = Session.DecryptContent(entryId, payload.ContentEnvelope);
                var atts = new List<SyntheticAttachment>();
                foreach (var attRef in payload.Attachments)
                {
                    var meta = SyncAttachmentMetadataCodec.Decode(Session, entryId, attRef);
                    var attPath = $"{AttachmentsDir}/{attRef.Obj}.bin";
                    var attBytes = allowHotCache && _localAttachments.TryGetValue(attPath, out var cachedAtt)
                        ? cachedAtt
                        : (await RetryTransientAsync(() => Client.GetAsync(attPath, ct), ct).ConfigureAwait(false)).Content;
                    await SyncAttachmentMetadataCodec.VerifyCiphertextAsync(Session, entryId, meta, attBytes, ct).ConfigureAwait(false);
                    _localAttachments[attPath] = attBytes;
                    atts.Add(new SyntheticAttachment(
                        Guid.Parse(meta.AttachmentId), meta.FileName, meta.ContentType, meta.Kind, [], meta.ContentHash!, meta.SizeBytes));
                }

                var entry = new SyntheticDiary(
                    Id: entryId,
                    BookId: Guid.Parse(payload.BookId),
                    Title: payload.Title,
                    Body: body,
                    DiaryDate: DateOnly.ParseExact(payload.DiaryDate, "yyyy-MM-dd"),
                    CreatedAt: SyncCanonicalPayloads.ParseTimestamp(payload.CreatedAt),
                    UpdatedAt: SyncCanonicalPayloads.ParseTimestamp(payload.UpdatedAt),
                    IsDeleted: payload.DeletedAt is not null,
                    Tags: payload.Tags,
                    Attachments: atts);

                var verifiedHash = ComputeSemanticHash(entry);
                if (!string.Equals(verifiedHash, desc.SemanticHash, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Semantic hash mismatch after decrypt for {desc.ObjectId}");
                }

                _localEntries[entryId] = entry;
                _baselineHashes[entryId] = verifiedHash;
                RecordAncestors(entryId, desc);
            }
        }

        // 6. Push affected groups (only this device's authored entries — never re-publishes other devices' entries!).
        var tombstoneChanged = !reconcileOnly && _localTombstones.Any(tid => !remoteTombstones.Contains(tid));
        if (toPush.Count == 0 && !tombstoneChanged)
        {
            return;
        }

        var affectedGroups = new HashSet<string>(StringComparer.Ordinal);
        var encodedChanged = new Dictionary<Guid, (SyncEntryPayload Payload, byte[] WireBytes, string Hash, string GroupKey, string? ParentHash, List<string> Anc, long Seq, long Hlc)>();

        foreach (var (id, entry, hash, parentHash, anc) in toPush)
        {
            var newGroup = LayoutGrouping.GroupKey(Strategy, id, entry.DiaryDate);
            affectedGroups.Add(newGroup);
            if (_ownAuthored.TryGetValue(id, out var prev) && prev.GroupKey != newGroup)
            {
                // Date moved across groups: must rewrite BOTH old and new groups!
                affectedGroups.Add(prev.GroupKey);
            }

            var (_, wireBytes, verifiedHash) = await EncodeEntryAsync(entry, ct).ConfigureAwait(false);
            LastChangedBodyCipherBytes += wireBytes.Length;

            long seq;
            if (_pendingPublish.TryGetValue(id, out var pending) && pending.SemanticHash == verifiedHash)
            {
                seq = pending.PublishSeq;
            }
            else
            {
                seq = ++_maxObservedSeq;
                _pendingPublish[id] = (verifiedHash, seq);
            }

            _lastHlc = HybridLogicalClock.Next(_lastHlc, Client.Clock.GetUtcNow());
            encodedChanged[id] = (default!, wireBytes, verifiedHash, newGroup, parentHash, anc, seq, _lastHlc);
        }

        // Build new immutable packs for each affected group containing ONLY this device's current entries in that group.
        var nextOwnAuthored = new Dictionary<Guid, (string GroupKey, string SemanticHash, long PublishSeq, long EditHlc, string? ParentHash, PackedEntryLocation Location)>(_ownAuthored);
        var nextAncestors = new Dictionary<Guid, List<string>>(_knownAncestors);
        var packsToUpload = new List<(string GroupKey, string PackPath, byte[] PackBytes, List<(Guid Id, PackedEntryLocation Loc)> Locations)>();

        foreach (var groupKey in affectedGroups.OrderBy(g => g, StringComparer.Ordinal))
        {
            // Gather all entries owned by THIS device that currently belong in groupKey.
            var groupEntries = new Dictionary<Guid, (string SemanticHash, byte[] WireBytes)>();
            foreach (var (id, info) in _ownAuthored)
            {
                if (info.GroupKey == groupKey && !encodedChanged.ContainsKey(id) && !_localTombstones.Contains(id))
                {
                    if (_localEntries.TryGetValue(id, out var existingEntry))
                    {
                        var (_, wireBytes, h) = await EncodeEntryAsync(existingEntry, ct).ConfigureAwait(false);
                        groupEntries[id] = (h, wireBytes);
                    }
                }
            }

            foreach (var (id, ch) in encodedChanged)
            {
                if (ch.GroupKey == groupKey)
                {
                    groupEntries[id] = (ch.Hash, ch.WireBytes);
                }
            }

            if (groupEntries.Count == 0)
            {
                continue;
            }

            // Split deterministically if exceeding MaxPackBytes or MaxPackEntries.
            var ordered = groupEntries.OrderBy(kv => kv.Key).ToList();
            var chunk = new List<(Guid Id, string Hash, byte[] Wire)>();
            long chunkBytes = 0;

            void FlushChunk()
            {
                if (chunk.Count == 0)
                {
                    return;
                }

                var packBytes = GroupedPackCodec.Encode(
                    chunk.Select(c => (c.Id.ToString("D").ToLowerInvariant(), c.Hash, c.Wire)).ToList());
                var packSha = SyncKeyDerivation.Sha256Hex(packBytes);
                var packPath = $"{PacksDir}/{groupKey}/{packSha[..16]}.pack";

                var decoded = GroupedPackCodec.TryDecode(packBytes)!;
                var locs = new List<(Guid Id, PackedEntryLocation Loc)>(chunk.Count);
                for (var i = 0; i < chunk.Count; i++)
                {
                    var idx = decoded.Value.Index[i];
                    locs.Add((chunk[i].Id, new PackedEntryLocation(packPath, groupKey, idx.Offset, idx.Length, idx.PayloadSha256)));
                }

                packsToUpload.Add((groupKey, packPath, packBytes, locs));
                chunk.Clear();
                chunkBytes = 0;
            }

            var groupChunkCount = 0;
            foreach (var (id, (hash, wire)) in ordered)
            {
                if (chunk.Count > 0 && (chunk.Count >= LayoutGrouping.MaxPackEntries || chunkBytes + wire.Length > LayoutGrouping.MaxPackBytes))
                {
                    FlushChunk();
                    groupChunkCount++;
                }

                chunk.Add((id, hash, wire));
                chunkBytes += wire.Length;
            }

            FlushChunk();
            groupChunkCount++;
            if (groupChunkCount > 1)
            {
                LastSplitPackCount += groupChunkCount - 1;
            }
        }

        // Upload immutable packs with bounded concurrency 4.
        await EnsureCollectionAsync(PacksDir, ct).ConfigureAwait(false);
        var packDirs = packsToUpload.Select(p => $"{PacksDir}/{p.GroupKey}").Distinct(StringComparer.Ordinal).ToList();
        foreach (var dir in packDirs)
        {
            await EnsureCollectionAsync(dir, ct).ConfigureAwait(false);
        }

        await Parallel.ForEachAsync(
            packsToUpload,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (pack, token) =>
            {
                await RetryTransientAsync(
                    () => Client.PutAsync(pack.PackPath, pack.PackBytes, WebDavWriteCondition.None, "application/octet-stream", token), token)
                    .ConfigureAwait(false);
                if (allowHotCache)
                {
                    _packCache[pack.PackPath] = pack.PackBytes;
                }
            }).ConfigureAwait(false);

        LastBodyUploadCipherBytes = packsToUpload.Sum(p => (long)p.PackBytes.Length);

        foreach (var pack in packsToUpload)
        {
            foreach (var (id, loc) in pack.Locations)
            {
                if (encodedChanged.TryGetValue(id, out var ch))
                {
                    nextOwnAuthored[id] = (loc.GroupKey, ch.Hash, ch.Seq, ch.Hlc, ch.ParentHash, loc);
                    nextAncestors[id] = ch.Anc;
                }
                else if (_ownAuthored.TryGetValue(id, out var prev))
                {
                    nextOwnAuthored[id] = prev with { GroupKey = loc.GroupKey, Location = loc };
                }
            }
        }

        if (SimulateCrashBeforeManifestPut)
        {
            SimulateCrashBeforeManifestPut = false;
            throw new IOException("Simulated crash before manifest PUT.");
        }

        // Build & publish ONLY this device's manifest, then read back and verify!
        await EnsureCollectionAsync(ManifestsDir, ct).ConfigureAwait(false);
        var descriptors = nextOwnAuthored
            .Where(kv => !_localTombstones.Contains(kv.Key))
            .OrderBy(kv => kv.Key)
            .Select(kv => new GroupedDescriptor(
                ObjectType: SyncObjectType.Entry,
                ObjectId: kv.Key.ToString("D").ToLowerInvariant(),
                SemanticHash: kv.Value.SemanticHash,
                ParentHash: kv.Value.ParentHash,
                Ancestors: nextAncestors.TryGetValue(kv.Key, out var a) && a.Count > 0 ? a : null,
                DeviceId: DeviceId,
                EditHlc: kv.Value.EditHlc,
                PublishSeq: kv.Value.PublishSeq,
                Deleted: _localEntries.TryGetValue(kv.Key, out var le) && le.IsDeleted,
                Location: kv.Value.Location))
            .ToList();

        var tombstones = _localTombstones
            .OrderBy(x => x)
            .Select(tid => new SyncTombstoneRecord
            {
                ObjectType = SyncObjectType.Entry,
                ObjectId = tid.ToString("D").ToLowerInvariant(),
                DeletedHlc = _lastHlc,
                DeviceId = DeviceId,
            })
            .ToList();

        var newManifest = new GroupedManifest
        {
            Schema = 1,
            LibraryId = LibraryId,
            DeviceId = DeviceId,
            Revision = _ownRevision + 1,
            Strategy = LayoutGrouping.Name(Strategy),
            Descriptors = descriptors,
            Tombstones = tombstones,
        };
        var manifestBytes = SignAndSerializeManifest(newManifest);

        await RetryTransientAsync(
            () => Client.PutAsync(OwnManifestPath, manifestBytes, WebDavWriteCondition.None, "application/json", ct), ct)
            .ConfigureAwait(false);

        // Mandatory read-back verification.
        var readBack = await RetryTransientAsync(
            () => Client.GetAsync(OwnManifestPath, ct), ct).ConfigureAwait(false);
        var verified = VerifyAndDeserializeManifest(readBack.Content, DeviceId);
        if (verified is null || verified.Revision != newManifest.Revision)
        {
            throw new InvalidDataException("Manifest read-back verification failed.");
        }

        if (SimulateCrashAfterReadBackBeforeAck)
        {
            SimulateCrashAfterReadBackBeforeAck = false;
            throw new IOException("Simulated crash after manifest read-back before local ack.");
        }

        // Commit local baselines only AFTER verified read-back!
        _ownRevision = verified.Revision;
        _ownAuthored.Clear();
        foreach (var (k, v) in nextOwnAuthored)
        {
            if (!_localTombstones.Contains(k))
            {
                _ownAuthored[k] = v;
                _baselineHashes[k] = v.SemanticHash;
            }
        }

        foreach (var (k, v) in nextAncestors)
        {
            _knownAncestors[k] = v;
        }

        _pendingPublish.Clear();
    }

    private static bool TryUseCachedPack(string path, byte[] cached, ConcurrentDictionary<string, byte[]> target)
    {
        if (GroupedPackCodec.TryDecode(cached) is null)
        {
            return false;
        }

        target[path] = cached;
        return true;
    }

    private List<string> BuildAncestors(Guid id, string? baselineHash, SyncObjectDescriptor? remoteWinner)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (_knownAncestors.TryGetValue(id, out var existing))
        {
            foreach (var h in existing) set.Add(h);
        }

        if (!string.IsNullOrEmpty(baselineHash)) set.Add(baselineHash);
        if (remoteWinner is not null)
        {
            set.Add(remoteWinner.SemanticHash);
            foreach (var h in SyncMergeCore.AncestorHashes(remoteWinner)) set.Add(h);
        }

        return set.OrderBy(h => h, StringComparer.Ordinal).Take(16).ToList();
    }

    private void RecordAncestors(Guid id, GroupedDescriptor desc)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(desc.ParentHash)) set.Add(desc.ParentHash);
        if (desc.Ancestors is not null)
        {
            foreach (var h in desc.Ancestors) set.Add(h);
        }

        if (set.Count > 0)
        {
            _knownAncestors[id] = set.OrderBy(h => h, StringComparer.Ordinal).Take(16).ToList();
        }
    }

    public StorageSnapshot CaptureStorage(BenchmarkDavServer server)
    {
        var refPacks = new HashSet<string>(StringComparer.Ordinal);
        var logicalGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in _manifestCache.Values)
        {
            foreach (var d in m.Descriptors)
            {
                refPacks.Add(d.Location.PackPath);
                logicalGroups.Add(d.Location.GroupKey);
            }
        }

        foreach (var d in _ownAuthored.Values)
        {
            refPacks.Add(d.Location.PackPath);
            logicalGroups.Add(d.GroupKey);
        }

        return server.SnapshotStorage(logicalGroups.Count, refPacks, ManifestsDir, PacksDir);
    }

    public static async Task<StorageSnapshot> CaptureServerStorageAsync(
        BenchmarkDavServer server, string root, IReadOnlyList<GroupedSyncDevice> devices, CancellationToken ct = default)
    {
        var refPacks = new HashSet<string>(StringComparer.Ordinal);
        var logicalGroups = new HashSet<string>(StringComparer.Ordinal);
        var manifestsDir = $"{root.Trim('/')}/manifests";
        var packsDir = $"{root.Trim('/')}/packs";

        var devById = devices.ToDictionary(d => d.DeviceId, StringComparer.Ordinal);
        foreach (var dev in devices)
        {
            var raw = server.Inner.ReadRaw(dev.OwnManifestPath);
            if (raw is null) continue;
            var parsed = JsonSerializer.Deserialize<GroupedManifest>(raw);
            if (parsed is null) continue;
            foreach (var d in parsed.Descriptors)
            {
                refPacks.Add(d.Location.PackPath);
                logicalGroups.Add(d.Location.GroupKey);
            }
        }

        await Task.CompletedTask;
        return server.SnapshotStorage(logicalGroups.Count, refPacks, manifestsDir, packsDir);
    }
}
