using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;

namespace Shiguang.Tests.DiaryLayoutValidation;

internal enum ValidationStrategy
{
    ControlPerEntry,
    MonthA,
    QuarterB,
    Bucket64C,
    HybridD,
}

internal sealed record ValidationLayoutOptions
{
    public bool UsePerGroupSubdirectories { get; init; } = false;
    public bool VerifyBodyReadBack { get; init; } = true;
    public int MaxPackBytes { get; init; } = 4 * 1024 * 1024;
    public int MaxPackEntries { get; init; } = 500;
    public bool SnapshotEnabled { get; init; } = true;
    public int SnapshotThreshold { get; init; } = 128;
    public int MaxSnapshotBytes { get; init; } = 4 * 1024 * 1024;
    public int MaxSnapshotEntries { get; init; } = 500;
    public int MaxSnapshotHeadBytes { get; init; } = 64 * 1024 * 1024;
    public int MaxSnapshotPackBytes { get; init; } = 8 * 1024 * 1024;
    public int SnapshotGeneration { get; init; } = 1;

    public static ValidationLayoutOptions CalibratedDefault => new();
}

internal sealed record SnapshotHeadDto
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("generation")] public int Generation { get; init; } = 1;
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("packs")] public List<SnapshotPackRefDto> Packs { get; init; } = [];
    [JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

internal sealed record SnapshotPackRefDto(
    [property: JsonPropertyName("pack")] string PackPath,
    [property: JsonPropertyName("sha")] string PackSha256,
    [property: JsonPropertyName("bytes")] long PackBytes,
    [property: JsonPropertyName("items")] List<SnapshotEntryIndexDto> Items);

internal sealed record SnapshotEntryIndexDto(
    [property: JsonPropertyName("id")] string EntryId,
    [property: JsonPropertyName("h")] string SemanticHash,
    [property: JsonPropertyName("off")] int Offset,
    [property: JsonPropertyName("len")] int Length,
    [property: JsonPropertyName("sha")] string PayloadSha256);

internal sealed class ValidationSyncDevice
{
    public string DeviceId { get; }
    public string LibraryId { get; }
    public ValidationStrategy Strategy { get; }
    public ValidationLayoutOptions Options { get; }
    public string Root { get; }
    public ValidationDavClient Client { get; }
    public IDiaryEncryptionSession Session { get; }

    public string MarkerPath => $"{Root}/library.json";
    public string ManifestsDir => $"{Root}/manifests";
    public string PacksDir => $"{Root}/packs";
    public string DeltasDir => $"{Root}/deltas";
    public string BootstrapDir => $"{Root}/bootstrap";
    public string AttachmentsDir => $"{Root}/attachments";
    public string OwnManifestPath => $"{ManifestsDir}/{DeviceId}.json";
    public string OwnSnapshotHeadPath => $"{BootstrapDir}/{DeviceId}-head.json";

    private readonly Dictionary<Guid, SyntheticDiary> _localEntries = new();
    private readonly HashSet<Guid> _localTombstones = new();
    private readonly Dictionary<Guid, string> _baselineHashes = new();
    private readonly Dictionary<Guid, string> _lastObservedAuthors = new();
    private readonly Dictionary<Guid, List<string>> _knownAncestors = new();
    private readonly Dictionary<Guid, (string GroupKey, string SemanticHash, long PublishSeq, long EditHlc, string? ParentHash, PackedEntryLocation Location)> _ownAuthored = new();
    private readonly Dictionary<Guid, (string PayloadHash, byte[] WireBytes)> _encodedCache = new();
    private readonly Dictionary<Guid, string> _hashCache = new();
    private readonly HashSet<string> _ensuredDirs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _packCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GroupedManifest> _manifestCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _uploadedAttachments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _localAttachments = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (string SemanticHash, long PublishSeq)> _pendingPublish = new();
    private SnapshotHeadDto? _verifiedSnapshotHead;
    private bool _snapshotHeadLoadedFromServer;

    private bool _libraryInitialized;
    private long _lastHlc;
    private long _ownRevision;
    private long _ownSnapshotRevision;
    private long _maxObservedSeq;

    // Last-round diagnostics
    public long LastChangedBodyCipherBytes { get; private set; }
    public long LastBodyUploadCipherBytes { get; private set; }
    public int LastSplitPackCount { get; private set; }
    public int LastSnapshotHits { get; private set; }
    public int LastSnapshotMisses { get; private set; }
    public int LastSnapshotFallbackGets { get; private set; }
    public bool LastSnapshotGenerated { get; private set; }
    public bool LastSnapshotHeadReconciled { get; private set; }
    public int LastSnapshotUncoveredCount { get; private set; }
    public int LastSnapshotRetainedPackCount { get; private set; }
    public int LastSnapshotNewPackCount { get; private set; }
    public int LastSnapshotDroppedPackCount { get; private set; }
    public long LastSnapshotPackUploadBytes { get; private set; }
    public long LastSnapshotPackReadBackBytes { get; private set; }
    public long LastSnapshotIndexUploadBytes { get; private set; }
    public long LastSnapshotIndexReadBackBytes { get; private set; }
    public int LastSnapshotPackDownloadCount { get; private set; }
    public bool LastSnapshotHeadExceededLimit { get; private set; }

    public bool SimulateCrashBeforeManifestPut { get; set; }
    public bool SimulateCrashAfterReadBackBeforeAck { get; set; }
    public bool SimulateCrashDuringSnapshotPut { get; set; }
    public bool SimulateCrashBeforeSnapshotHeadPut { get; set; }
    public bool SimulateCrashAfterSnapshotHeadReadBackBeforeAck { get; set; }

    public ValidationSyncDevice(
        string deviceId,
        string libraryId,
        ValidationStrategy strategy,
        string root,
        ValidationDavClient client,
        IDiaryEncryptionSession session,
        ValidationLayoutOptions? options = null)
    {
        DeviceId = deviceId;
        LibraryId = libraryId;
        Strategy = strategy;
        Options = options ?? ValidationLayoutOptions.CalibratedDefault;
        Root = root.Trim('/');
        Client = client;
        Session = session;
    }

    public static string StrategyName(ValidationStrategy s) => s switch
    {
        ValidationStrategy.ControlPerEntry => "Control-PerEntry",
        ValidationStrategy.MonthA => "A-Month",
        ValidationStrategy.QuarterB => "B-Quarter",
        ValidationStrategy.Bucket64C => "C-Bucket64",
        ValidationStrategy.HybridD => "D-Hybrid",
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, null),
    };

    private string GroupKey(Guid id, DateOnly date, bool isInitialBase) => Strategy switch
    {
        ValidationStrategy.ControlPerEntry => $"e-{id:N}",
        ValidationStrategy.MonthA => $"y{date.Year:D4}-m{date.Month:D2}",
        ValidationStrategy.QuarterB => $"y{date.Year:D4}-q{((date.Month - 1) / 3) + 1}",
        ValidationStrategy.Bucket64C => $"b{BenchmarkDataset.Bucket64(id):D2}",
        ValidationStrategy.HybridD => isInitialBase ? "base" : $"d-{id:N}",
        _ => throw new ArgumentOutOfRangeException(nameof(Strategy), Strategy, null),
    };

    public void PutLocal(SyntheticDiary entry)
    {
        if (!_localTombstones.Contains(entry.Id))
        {
            _localEntries[entry.Id] = entry;
            _encodedCache.Remove(entry.Id);
            _hashCache.Remove(entry.Id);
        }
    }

    public void PermanentlyDeleteLocal(Guid id)
    {
        _localTombstones.Add(id);
        _localEntries.Remove(id);
        _encodedCache.Remove(id);
        _hashCache.Remove(id);
    }

    public void ClearLocalCaches()
    {
        _packCache.Clear();
        _manifestCache.Clear();
        _ensuredDirs.Clear();
    }

    public void MarkLibraryInitialized() => _libraryInitialized = true;

    /// <summary>
    /// Creates an isolated receiver copy sharing the exact same pre-change
    /// local DB &amp; baselines, for fair forked hot-vs-cold incremental pull tests.
    /// </summary>
    public ValidationSyncDevice ForkStateTo(
        ValidationDavClient newClient,
        IDiaryEncryptionSession session,
        bool retainCaches,
        bool retainSnapshotState = true)
    {
        var copy = new ValidationSyncDevice(DeviceId, LibraryId, Strategy, Root, newClient, session, Options);
        foreach (var (k, v) in _localEntries) copy._localEntries[k] = v;
        foreach (var t in _localTombstones) copy._localTombstones.Add(t);
        foreach (var (k, v) in _baselineHashes) copy._baselineHashes[k] = v;
        foreach (var (k, v) in _lastObservedAuthors) copy._lastObservedAuthors[k] = v;
        foreach (var (k, v) in _knownAncestors) copy._knownAncestors[k] = v.ToList();
        foreach (var (k, v) in _ownAuthored) copy._ownAuthored[k] = v;
        foreach (var (k, v) in _encodedCache) copy._encodedCache[k] = v;
        foreach (var a in _uploadedAttachments) copy._uploadedAttachments.Add(a);
        if (retainSnapshotState)
        {
            copy._verifiedSnapshotHead = _verifiedSnapshotHead;
            copy._snapshotHeadLoadedFromServer = _snapshotHeadLoadedFromServer;
            copy._ownSnapshotRevision = _ownSnapshotRevision;
        }
        copy._libraryInitialized = _libraryInitialized;
        copy._lastHlc = _lastHlc;
        copy._ownRevision = _ownRevision;
        copy._maxObservedSeq = _maxObservedSeq;

        if (retainCaches)
        {
            foreach (var d in _ensuredDirs) copy._ensuredDirs.Add(d);
            foreach (var (k, v) in _packCache) copy._packCache[k] = v;
            foreach (var (k, v) in _manifestCache) copy._manifestCache[k] = v;
            foreach (var (k, v) in _localAttachments) copy._localAttachments[k] = v;
        }

        return copy;
    }

    public IReadOnlyDictionary<Guid, (string SemanticHash, string Body, DateOnly DiaryDate, bool IsDeleted, List<string> AttachmentHashes)> SnapshotView()
    {
        var view = new Dictionary<Guid, (string, string, DateOnly, bool, List<string>)>(_localEntries.Count);
        foreach (var (id, e) in _localEntries)
        {
            view[id] = (
                ComputeSemanticHash(e),
                e.Body,
                e.DiaryDate,
                e.IsDeleted,
                e.Attachments.Select(a => a.ContentHash).OrderBy(x => x, StringComparer.Ordinal).ToList());
        }

        return view;
    }

    public IReadOnlySet<Guid> TombstoneView => _localTombstones;
    public IReadOnlyDictionary<Guid, string> AuthorView => _lastObservedAuthors;
    public int LocalEntryCount => _localEntries.Count;

    public string ComputeSemanticHash(SyntheticDiary e)
    {
        if (_hashCache.TryGetValue(e.Id, out var cachedHash)
            && _localEntries.TryGetValue(e.Id, out var cur)
            && ReferenceEquals(cur, e))
        {
            return cachedHash;
        }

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
        var hash = Session.ComputeSyncSemanticHash(SyncKeyDerivation.EntryLabel, canonical);
        if (_localEntries.TryGetValue(e.Id, out var cur2) && ReferenceEquals(cur2, e))
        {
            _hashCache[e.Id] = hash;
        }

        return hash;
    }

    private async Task EnsureCollectionAsync(string path, CancellationToken ct)
    {
        var norm = path.Trim('/');
        if (_ensuredDirs.Contains(norm)) return;

        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current = current.Length == 0 ? part : $"{current}/{part}";
            if (_ensuredDirs.Contains(current)) continue;
            await RetryTransientAsync(() => Client.CreateCollectionAsync(current, ct), ct).ConfigureAwait(false);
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

    private async Task RetryTransientAsync(Func<Task> op, CancellationToken ct, int maxRetries = 3) =>
        await RetryTransientAsync(async () => { await op().ConfigureAwait(false); return true; }, ct, maxRetries).ConfigureAwait(false);

    private byte[] SignManifest(GroupedManifest manifest)
    {
        var unsigned = manifest with { Hmac = "" };
        var hmac = Session.ComputeSyncManifestHmac(JsonSerializer.SerializeToUtf8Bytes(unsigned));
        return JsonSerializer.SerializeToUtf8Bytes(manifest with { Hmac = hmac });
    }

    private GroupedManifest? VerifyManifest(byte[] bytes, string expectedDeviceId)
    {
        GroupedManifest? m;
        try { m = JsonSerializer.Deserialize<GroupedManifest>(bytes); }
        catch (JsonException) { return null; }

        if (m is null || m.Schema != 1
            || !string.Equals(m.LibraryId, LibraryId, StringComparison.Ordinal)
            || !string.Equals(m.DeviceId, expectedDeviceId, StringComparison.Ordinal)
            || !string.Equals(m.Strategy, StrategyName(Strategy), StringComparison.Ordinal))
        {
            return null;
        }

        var unsigned = m with { Hmac = "" };
        var expectedHmac = Session.ComputeSyncManifestHmac(JsonSerializer.SerializeToUtf8Bytes(unsigned));
        return string.Equals(expectedHmac, m.Hmac, StringComparison.Ordinal) ? m : null;
    }

    internal byte[] SignSnapshotHead(SnapshotHeadDto head)
    {
        var unsigned = head with { Hmac = "" };
        var hmac = Session.ComputeSyncManifestHmac(JsonSerializer.SerializeToUtf8Bytes(unsigned));
        return JsonSerializer.SerializeToUtf8Bytes(head with { Hmac = hmac });
    }

    internal SnapshotHeadDto? VerifySnapshotHead(byte[] bytes, string? expectedDeviceId = null)
    {
        if (bytes.Length == 0 || bytes.Length > Options.MaxSnapshotHeadBytes)
        {
            return null;
        }

        SnapshotHeadDto? h;
        try { h = JsonSerializer.Deserialize<SnapshotHeadDto>(bytes); }
        catch (JsonException) { return null; }

        if (h is null
            || h.Schema != 1
            || h.Generation <= 0
            || h.Revision < 1
            || !string.Equals(h.LibraryId, LibraryId, StringComparison.Ordinal)
            || string.IsNullOrEmpty(h.DeviceId)
            || !string.Equals(h.KeyFingerprint, Session.SyncKeyFingerprint, StringComparison.Ordinal))
        {
            return null;
        }

        if (expectedDeviceId is not null && !string.Equals(h.DeviceId, expectedDeviceId, StringComparison.Ordinal))
        {
            return null;
        }

        var unsigned = h with { Hmac = "" };
        var expectedHmac = Session.ComputeSyncManifestHmac(JsonSerializer.SerializeToUtf8Bytes(unsigned));
        if (!string.Equals(expectedHmac, h.Hmac, StringComparison.Ordinal))
        {
            return null;
        }

        var expectedPrefix = $"{BootstrapDir}/";
        var seenPacks = new HashSet<string>(StringComparer.Ordinal);
        var seenEntries = new HashSet<string>(StringComparer.Ordinal);

        foreach (var packRef in h.Packs)
        {
            if (string.IsNullOrEmpty(packRef.PackPath)
                || packRef.PackPath.Contains('\\')
                || packRef.PackPath.Contains("..", StringComparison.Ordinal)
                || !packRef.PackPath.StartsWith(expectedPrefix, StringComparison.Ordinal)
                || !packRef.PackPath.EndsWith(".pack", StringComparison.Ordinal)
                || !seenPacks.Add(packRef.PackPath))
            {
                return null;
            }

            if (packRef.PackBytes <= 0
                || packRef.PackBytes > Options.MaxSnapshotPackBytes
                || string.IsNullOrEmpty(packRef.PackSha256)
                || packRef.PackSha256.Length != 64)
            {
                return null;
            }

            if (packRef.Items.Count == 0)
            {
                return null;
            }

            foreach (var item in packRef.Items)
            {
                if (string.IsNullOrEmpty(item.EntryId)
                    || !Guid.TryParse(item.EntryId, out _)
                    || string.IsNullOrEmpty(item.SemanticHash)
                    || string.IsNullOrEmpty(item.PayloadSha256)
                    || !seenEntries.Add(item.EntryId)
                    || item.Offset < 0
                    || item.Length <= 0
                    || (long)item.Offset + item.Length > packRef.PackBytes)
                {
                    return null;
                }
            }
        }

        return h;
    }

    public int CurrentSnapshotCoveredCount =>
        _verifiedSnapshotHead?.Packs.Sum(p => p.Items.Count) ?? 0;

    public int CurrentSnapshotPackRefCount =>
        _verifiedSnapshotHead?.Packs.Count ?? 0;

    public long CurrentSnapshotRevision => _ownSnapshotRevision;

    /// <summary>
    /// Simulates process restart by discarding all in-memory snapshot state
    /// (head cache, revision, and caches) so coverage must be reconstructed
    /// strictly from the verified snapshot head on the server.
    /// </summary>
    public void ResetInMemorySnapshotState()
    {
        _verifiedSnapshotHead = null;
        _snapshotHeadLoadedFromServer = false;
        _ownSnapshotRevision = 0;
    }

    private async Task<(byte[] WireBytes, string SemanticHash)> EncodeEntryAsync(SyntheticDiary entry, CancellationToken ct)
    {
        var semanticHash = ComputeSemanticHash(entry);
        if (entry.Attachments.Count == 0 && _encodedCache.TryGetValue(entry.Id, out var cached) && cached.PayloadHash == semanticHash)
        {
            return (cached.WireBytes, semanticHash);
        }

        var attRefs = new List<SyncAttachmentRef>(entry.Attachments.Count);
        foreach (var att in entry.Attachments)
        {
            var objId = att.AttachmentId.ToString("N").ToLowerInvariant();
            var attPath = $"{AttachmentsDir}/{objId}.bin";
            var dek = new byte[32];
            System.Security.Cryptography.RandomNumberGenerator.Fill(dek);

            if (!_uploadedAttachments.Contains(objId))
            {
                await EnsureCollectionAsync(AttachmentsDir, ct).ConfigureAwait(false);
                byte[] cipherBytes;
                using (var ms = new MemoryStream())
                using (var src = new MemoryStream(att.PlainBytes))
                {
                    await AttachmentCrypto.EncryptAsync(src, ms, dek, cancellationToken: ct).ConfigureAwait(false);
                    cipherBytes = ms.ToArray();
                }

                using (ValidationDavClient.PushCategory(ValidationCategory.Attachment))
                {
                    await RetryTransientAsync(
                        () => Client.PutAsync(attPath, cipherBytes, WebDavWriteCondition.None, "application/octet-stream", ct), ct)
                        .ConfigureAwait(false);
                    if (Options.VerifyBodyReadBack)
                    {
                        var rb = await RetryTransientAsync(() => Client.GetAsync(attPath, ct), ct).ConfigureAwait(false);
                        if (rb.Content.Length != cipherBytes.Length ||
                            !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), SyncKeyDerivation.Sha256Hex(cipherBytes), StringComparison.Ordinal))
                        {
                            throw new InvalidDataException($"Attachment read-back verification failed: {attPath}");
                        }
                    }
                }

                _localAttachments[attPath] = cipherBytes;
                _uploadedAttachments.Add(objId);
            }

            var wrappedDek = Session.WrapAttachmentDek(att.AttachmentId, entry.Id, dek);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(dek);
            var meta = new SyncAttachmentMetadata
            {
                AttachmentId = att.AttachmentId.ToString("D").ToLowerInvariant(),
                ContentHash = att.ContentHash,
                FileName = att.FileName,
                ContentType = att.ContentType,
                Kind = att.Kind,
                SizeBytes = att.SizeBytes ?? att.PlainBytes.LongLength,
                EncryptionVersion = AttachmentCrypto.CurrentVersion,
                WrappedDek = Convert.ToBase64String(wrappedDek),
            };
            var encMeta = Session.EncryptAttachmentMetadata(entry.Id, objId, JsonSerializer.Serialize(meta));
            attRefs.Add(new SyncAttachmentRef { Obj = objId, Enc = encMeta, Missing = false });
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
        _encodedCache[entry.Id] = (semanticHash, wireBytes);
        return (wireBytes, semanticHash);
    }

    public async Task InitializeLibraryAsync(CancellationToken ct = default)
    {
        await EnsureCollectionAsync(Root, ct).ConfigureAwait(false);
        await EnsureCollectionAsync(ManifestsDir, ct).ConfigureAwait(false);
        await EnsureCollectionAsync(PacksDir, ct).ConfigureAwait(false);
        if (Strategy == ValidationStrategy.HybridD)
        {
            await EnsureCollectionAsync(DeltasDir, ct).ConfigureAwait(false);
            if (Options.SnapshotEnabled)
            {
                await EnsureCollectionAsync(BootstrapDir, ct).ConfigureAwait(false);
            }
        }

        var marker = JsonSerializer.SerializeToUtf8Bytes(new
        {
            libraryId = LibraryId,
            strategy = StrategyName(Strategy),
            mode = SyncMode.Sharded,
            keyFingerprint = Session.SyncKeyFingerprint,
        });
        await RetryTransientAsync(
            () => Client.PutAsync(MarkerPath, marker, WebDavWriteCondition.None, "application/json", ct), ct)
            .ConfigureAwait(false);
        _libraryInitialized = true;
    }

    public async Task SyncAsync(CancellationToken ct = default, bool reconcileOnly = false, bool allowHotCache = true)
    {
        LastChangedBodyCipherBytes = 0;
        LastBodyUploadCipherBytes = 0;
        LastSplitPackCount = 0;
        LastSnapshotHits = 0;
        LastSnapshotMisses = 0;
        LastSnapshotFallbackGets = 0;
        LastSnapshotGenerated = false;
        LastSnapshotHeadReconciled = false;
        LastSnapshotUncoveredCount = 0;
        LastSnapshotRetainedPackCount = 0;
        LastSnapshotNewPackCount = 0;
        LastSnapshotDroppedPackCount = 0;
        LastSnapshotPackUploadBytes = 0;
        LastSnapshotPackReadBackBytes = 0;
        LastSnapshotIndexUploadBytes = 0;
        LastSnapshotIndexReadBackBytes = 0;
        LastSnapshotPackDownloadCount = 0;
        LastSnapshotHeadExceededLimit = false;

        // 1. Read marker.
        var markerGot = await RetryTransientAsync(() => Client.GetAsync(MarkerPath, ct), ct).ConfigureAwait(false);
        if (markerGot.Content.Length == 0) throw new InvalidOperationException("Empty library marker.");

        // 2. List & read all manifests.
        IReadOnlyList<WebDavResourceEntry> manifestEntries;
        try
        {
            manifestEntries = await RetryTransientAsync(() => Client.ListAsync(ManifestsDir, ct), ct).ConfigureAwait(false);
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
                using (ValidationDavClient.PushCategory(ValidationCategory.PeerManifestGet))
                {
                    var got = await RetryTransientAsync(() => Client.GetAsync(path, token), token).ConfigureAwait(false);
                    var parsed = VerifyManifest(got.Content, devId)
                        ?? throw new InvalidDataException($"Manifest HMAC/schema invalid: {path}");
                    remoteManifests[devId] = parsed;
                    if (allowHotCache) _manifestCache[devId] = parsed;
                }
            }).ConfigureAwait(false);

        // Reconcile own remote manifest (handles lost response & crash-after-readback).
        if (remoteManifests.TryGetValue(DeviceId, out var remoteOwn))
        {
            _ownRevision = Math.Max(_ownRevision, remoteOwn.Revision);
            foreach (var d in remoteOwn.Descriptors)
            {
                var id = Guid.Parse(d.ObjectId);
                _ownAuthored[id] = (d.Location.GroupKey, d.SemanticHash, d.PublishSeq, d.EditHlc, d.ParentHash, d.Location);
                _baselineHashes[id] = d.SemanticHash;
                _lastObservedAuthors[id] = d.DeviceId;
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

        foreach (var tid in remoteTombstones)
        {
            _localTombstones.Add(tid);
            _localEntries.Remove(tid);
            _baselineHashes.Remove(tid);
            _ownAuthored.Remove(tid);
            _lastObservedAuthors.Remove(tid);
        }

        // 4. Plan pulls & pushes via real SyncMergeCore.
        var allIds = new HashSet<Guid>(_localEntries.Keys);
        foreach (var id in candidatesById.Keys)
        {
            if (!_localTombstones.Contains(id)) allIds.Add(id);
        }

        var toPull = new List<GroupedDescriptor>();
        var toPush = new List<(Guid Id, SyntheticDiary Entry, string Hash, string? ParentHash, List<string> Anc)>();
        var converged = new List<(Guid Id, string Hash, string Author)>();

        foreach (var id in allIds.OrderBy(x => x))
        {
            var hasLocal = _localEntries.TryGetValue(id, out var localEntry);
            var localHash = hasLocal ? ComputeSemanticHash(localEntry!) : null;
            _baselineHashes.TryGetValue(id, out var baselineHash);

            SyncObjectDescriptor? remoteWinnerCore = null;
            GroupedDescriptor? remoteWinnerGrouped = null;
            if (candidatesById.TryGetValue(id, out var cands))
            {
                var reduced = SyncMergeCore.ReduceCandidates(cands.Select(c => c.Core).ToList(), baselineHash);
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
                    if (remoteWinnerGrouped is not null) _lastObservedAuthors[id] = remoteWinnerGrouped.DeviceId;
                    break;
                case MergeClassification.ConvergedBothChanged:
                    converged.Add((id, localHash!, remoteWinnerGrouped!.DeviceId));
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
                    else if (remoteWinnerCore is not null && _pendingPublish.TryGetValue(id, out var pending) && pending.SemanticHash == localHash)
                    {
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
                            toPush.Add((id, localEntry!, localHash!, baselineHash, BuildAncestors(id, baselineHash, remoteWinnerCore)));
                        }
                        else
                        {
                            toPull.Add(remoteWinnerGrouped!);
                        }
                    }
                    else
                    {
                        toPush.Add((id, localEntry!, localHash!, baselineHash, BuildAncestors(id, baselineHash, remoteWinnerCore)));
                    }

                    break;
            }
        }

        foreach (var (id, hash, author) in converged)
        {
            _baselineHashes[id] = hash;
            _lastObservedAuthors[id] = author;
        }

        // 5. Pull required versions (HybridD consults disposable snapshots for standalone deltas ONLY).
        if (toPull.Count > 0)
        {
            var pulledFromSnapshot = new Dictionary<(string EntryId, string Hash), byte[]>();
            if (Strategy == ValidationStrategy.HybridD && Options.SnapshotEnabled)
            {
                var deltaTargets = toPull
                    .Where(d => d.Location.GroupKey.StartsWith("d-", StringComparison.Ordinal))
                    .ToDictionary(d => (d.ObjectId, d.SemanticHash));
                if (deltaTargets.Count > 0)
                {
                    await TryLoadFromSnapshotsAsync(deltaTargets, pulledFromSnapshot, ct).ConfigureAwait(false);
                }
            }

            var remainingPulls = new List<GroupedDescriptor>();
            foreach (var d in toPull)
            {
                if (pulledFromSnapshot.ContainsKey((d.ObjectId, d.SemanticHash)))
                {
                    LastSnapshotHits++;
                }
                else
                {
                    if (Strategy == ValidationStrategy.HybridD && Options.SnapshotEnabled && d.Location.GroupKey.StartsWith("d-", StringComparison.Ordinal))
                    {
                        LastSnapshotMisses++;
                    }

                    remainingPulls.Add(d);
                }
            }

            var packPaths = remainingPulls.Select(d => d.Location.PackPath).Distinct(StringComparer.Ordinal).ToList();
            var fetchedPacks = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
            var packsToDownload = packPaths
                .Where(p => !(allowHotCache && _packCache.TryGetValue(p, out var cached) && TryUseCachedPack(p, cached, fetchedPacks)))
                .ToList();

            if (Strategy == ValidationStrategy.HybridD && Options.SnapshotEnabled)
            {
                LastSnapshotFallbackGets = packsToDownload.Count(p => p.StartsWith(DeltasDir + "/", StringComparison.Ordinal));
            }

            await Parallel.ForEachAsync(
                packsToDownload,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (packPath, token) =>
                {
                    using (ValidationDavClient.PushCategory(ValidationCategory.BodyGet))
                    {
                        var got = await RetryTransientAsync(() => Client.GetAsync(packPath, token), token).ConfigureAwait(false);
                        if (GroupedPackCodec.TryDecode(got.Content) is null)
                        {
                            throw new InvalidDataException($"Corrupt or truncated pack: {packPath}");
                        }

                        fetchedPacks[packPath] = got.Content;
                        if (allowHotCache) _packCache[packPath] = got.Content;
                    }
                }).ConfigureAwait(false);

            foreach (var desc in toPull)
            {
                byte[]? payloadBytes;
                if (pulledFromSnapshot.TryGetValue((desc.ObjectId, desc.SemanticHash), out var snapPayload))
                {
                    payloadBytes = snapPayload;
                }
                else
                {
                    var packBytes = fetchedPacks[desc.Location.PackPath];
                    payloadBytes = GroupedPackCodec.ExtractPayload(packBytes, desc.Location);
                    if (payloadBytes is null)
                    {
                        throw new InvalidDataException($"Pack payload missing/corrupt for {desc.ObjectId} in {desc.Location.PackPath}");
                    }
                }

                await ApplyVerifiedPayloadAsync(desc, payloadBytes, allowHotCache, ct).ConfigureAwait(false);
            }
        }

        // 6. Push changes.
        var tombstoneChanged = !reconcileOnly && _localTombstones.Any(tid => !remoteTombstones.Contains(tid));
        if (toPush.Count > 0 || tombstoneChanged)
        {
            var isInitialBasePush = Strategy == ValidationStrategy.HybridD
                                    && _ownAuthored.Count == 0
                                    && remoteManifests.Count == 0
                                    && toPush.Count > 1;

            var encodedChanged = new Dictionary<Guid, (byte[] WireBytes, string Hash, string GroupKey, string? ParentHash, List<string> Anc, long Seq, long Hlc)>();
            var affectedGroups = new HashSet<string>(StringComparer.Ordinal);

            foreach (var (id, entry, _, parentHash, anc) in toPush)
            {
                var grp = GroupKey(id, entry.DiaryDate, isInitialBasePush);
                affectedGroups.Add(grp);
                if (Strategy is ValidationStrategy.MonthA or ValidationStrategy.QuarterB
                    && _ownAuthored.TryGetValue(id, out var prev) && prev.GroupKey != grp)
                {
                    affectedGroups.Add(prev.GroupKey);
                }

                var (wireBytes, verifiedHash) = await EncodeEntryAsync(entry, ct).ConfigureAwait(false);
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
                encodedChanged[id] = (wireBytes, verifiedHash, grp, parentHash, anc, seq, _lastHlc);
            }

            var nextOwnAuthored = new Dictionary<Guid, (string GroupKey, string SemanticHash, long PublishSeq, long EditHlc, string? ParentHash, PackedEntryLocation Location)>(_ownAuthored);
            var nextAncestors = new Dictionary<Guid, List<string>>(_knownAncestors);
            var packsToUpload = new List<(string GroupKey, string PackPath, byte[] PackBytes, List<(Guid Id, PackedEntryLocation Loc)> Locations)>();

            foreach (var grp in affectedGroups.OrderBy(g => g, StringComparer.Ordinal))
            {
                var groupEntries = new Dictionary<Guid, (string Hash, byte[] Wire)>();
                // For HybridD, base/delta packs are NEVER rewritten on daily edits!
                if (Strategy != ValidationStrategy.HybridD)
                {
                    foreach (var (id, info) in _ownAuthored)
                    {
                        if (info.GroupKey == grp && !encodedChanged.ContainsKey(id) && !_localTombstones.Contains(id))
                        {
                            if (_localEntries.TryGetValue(id, out var existingEntry))
                            {
                                var (wire, h) = await EncodeEntryAsync(existingEntry, ct).ConfigureAwait(false);
                                groupEntries[id] = (h, wire);
                            }
                        }
                    }
                }

                foreach (var (id, ch) in encodedChanged)
                {
                    if (ch.GroupKey == grp) groupEntries[id] = (ch.Hash, ch.WireBytes);
                }

                if (groupEntries.Count == 0) continue;

                var ordered = groupEntries.OrderBy(kv => kv.Key).ToList();
                var chunk = new List<(Guid Id, string Hash, byte[] Wire)>();
                long chunkBytes = 0;
                var chunkCount = 0;

                void FlushChunk()
                {
                    if (chunk.Count == 0) return;
                    var packBytes = GroupedPackCodec.Encode(
                        chunk.Select(c => (c.Id.ToString("D").ToLowerInvariant(), c.Hash, c.Wire)).ToList());
                    var packSha = SyncKeyDerivation.Sha256Hex(packBytes);

                    string packPath;
                    if (Strategy == ValidationStrategy.HybridD && !isInitialBasePush)
                    {
                        packPath = $"{DeltasDir}/{packSha[..24]}.pack";
                    }
                    else if (Options.UsePerGroupSubdirectories)
                    {
                        packPath = $"{PacksDir}/{grp}/{packSha[..20]}.pack";
                    }
                    else
                    {
                        packPath = $"{PacksDir}/{grp}-{packSha[..20]}.pack";
                    }

                    var decoded = GroupedPackCodec.TryDecode(packBytes)!;
                    var locs = new List<(Guid Id, PackedEntryLocation Loc)>(chunk.Count);
                    for (var i = 0; i < chunk.Count; i++)
                    {
                        var idx = decoded.Value.Index[i];
                        locs.Add((chunk[i].Id, new PackedEntryLocation(packPath, grp, idx.Offset, idx.Length, idx.PayloadSha256)));
                    }

                    packsToUpload.Add((grp, packPath, packBytes, locs));
                    chunk.Clear();
                    chunkBytes = 0;
                    chunkCount++;
                }

                foreach (var (id, (hash, wire)) in ordered)
                {
                    if (chunk.Count > 0 && (chunk.Count >= Options.MaxPackEntries || chunkBytes + wire.Length > Options.MaxPackBytes))
                    {
                        FlushChunk();
                    }

                    chunk.Add((id, hash, wire));
                    chunkBytes += wire.Length;
                }

                FlushChunk();
                if (chunkCount > 1) LastSplitPackCount += chunkCount - 1;
            }

            // Ensure directories only when needed (no per-group MKCOL unless ablation enables it!).
            await EnsureCollectionAsync(PacksDir, ct).ConfigureAwait(false);
            if (Strategy == ValidationStrategy.HybridD && !isInitialBasePush)
            {
                await EnsureCollectionAsync(DeltasDir, ct).ConfigureAwait(false);
            }
            else if (Options.UsePerGroupSubdirectories)
            {
                foreach (var dir in packsToUpload.Select(p => $"{PacksDir}/{p.GroupKey}").Distinct(StringComparer.Ordinal))
                {
                    await EnsureCollectionAsync(dir, ct).ConfigureAwait(false);
                }
            }

            // Upload packs + mandatory GET read-back verification (disabled only in ablation step 2).
            await Parallel.ForEachAsync(
                packsToUpload,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (pack, token) =>
                {
                    using (ValidationDavClient.PushCategory(ValidationCategory.BodyPut))
                    {
                        await RetryTransientAsync(
                            () => Client.PutAsync(pack.PackPath, pack.PackBytes, WebDavWriteCondition.None, "application/octet-stream", token), token)
                            .ConfigureAwait(false);
                    }

                    if (Options.VerifyBodyReadBack)
                    {
                        using (ValidationDavClient.PushCategory(ValidationCategory.BodyReadBack))
                        {
                            // Must NEVER serve read-back from local cache!
                            var rb = await RetryTransientAsync(() => Client.GetAsync(pack.PackPath, token), token).ConfigureAwait(false);
                            if (rb.Content.Length != pack.PackBytes.Length
                                || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), SyncKeyDerivation.Sha256Hex(pack.PackBytes), StringComparison.Ordinal)
                                || GroupedPackCodec.TryDecode(rb.Content) is null)
                            {
                                throw new InvalidDataException($"Body pack read-back verification failed: {pack.PackPath}");
                            }
                        }
                    }

                    if (allowHotCache) _packCache[pack.PackPath] = pack.PackBytes;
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

            await EnsureCollectionAsync(ManifestsDir, ct).ConfigureAwait(false);
            var descriptors = nextOwnAuthored
                .Where(kv => !_localTombstones.Contains(kv.Key))
                .OrderBy(kv => kv.Key)
                .Select(kv => new GroupedDescriptor(
                    SyncObjectType.Entry,
                    kv.Key.ToString("D").ToLowerInvariant(),
                    kv.Value.SemanticHash,
                    kv.Value.ParentHash,
                    nextAncestors.TryGetValue(kv.Key, out var a) && a.Count > 0 ? a : null,
                    DeviceId,
                    kv.Value.EditHlc,
                    kv.Value.PublishSeq,
                    _localEntries.TryGetValue(kv.Key, out var le) && le.IsDeleted,
                    kv.Value.Location))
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
                Strategy = StrategyName(Strategy),
                Descriptors = descriptors,
                Tombstones = tombstones,
            };
            var manifestBytes = SignManifest(newManifest);

            using (ValidationDavClient.PushCategory(ValidationCategory.ManifestPut))
            {
                await RetryTransientAsync(
                    () => Client.PutAsync(OwnManifestPath, manifestBytes, WebDavWriteCondition.None, "application/json", ct), ct)
                    .ConfigureAwait(false);
            }

            GroupedManifest? verified;
            using (ValidationDavClient.PushCategory(ValidationCategory.ManifestReadBack))
            {
                var readBack = await RetryTransientAsync(() => Client.GetAsync(OwnManifestPath, ct), ct).ConfigureAwait(false);
                verified = VerifyManifest(readBack.Content, DeviceId);
                if (verified is null || verified.Revision != newManifest.Revision)
                {
                    throw new InvalidDataException("Manifest read-back verification failed.");
                }
            }

            if (SimulateCrashAfterReadBackBeforeAck)
            {
                SimulateCrashAfterReadBackBeforeAck = false;
                throw new IOException("Simulated crash after manifest read-back before local ack.");
            }

            _ownRevision = verified.Revision;
            _ownAuthored.Clear();
            foreach (var (k, v) in nextOwnAuthored)
            {
                if (!_localTombstones.Contains(k))
                {
                    _ownAuthored[k] = v;
                    if (encodedChanged.ContainsKey(k))
                    {
                        _baselineHashes[k] = v.SemanticHash;
                        _lastObservedAuthors[k] = DeviceId;
                    }
                }
            }

            foreach (var (k, v) in nextAncestors) _knownAncestors[k] = v;
            _pendingPublish.Clear();
            remoteManifests[DeviceId] = verified;
        }

        // 7. HybridD disposable recovery snapshot maintenance (for standalone deltas only!).
        if (Strategy == ValidationStrategy.HybridD && Options.SnapshotEnabled && !reconcileOnly)
        {
            await MaybeGenerateSnapshotAsync(remoteManifests.Values.ToList(), ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyVerifiedPayloadAsync(
        GroupedDescriptor desc, byte[] payloadBytes, bool allowHotCache, CancellationToken ct)
    {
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
            byte[] attBytes;
            if (allowHotCache && _localAttachments.TryGetValue(attPath, out var cachedAtt))
            {
                attBytes = cachedAtt;
            }
            else
            {
                using (ValidationDavClient.PushCategory(ValidationCategory.Attachment))
                {
                    attBytes = (await RetryTransientAsync(() => Client.GetAsync(attPath, ct), ct).ConfigureAwait(false)).Content;
                }
            }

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
        _hashCache.Remove(entryId);
        _baselineHashes[entryId] = verifiedHash;
        _lastObservedAuthors[entryId] = desc.DeviceId;
        RecordAncestors(entryId, desc);
    }

    private static bool IsNonFallbackError(WebDavSyncException ex) =>
        ex.Kind is WebDavErrorKind.Unauthorized or WebDavErrorKind.Forbidden or WebDavErrorKind.TooManyRequests;

    private async Task TryLoadFromSnapshotsAsync(
        Dictionary<(string EntryId, string Hash), GroupedDescriptor> needed,
        Dictionary<(string EntryId, string Hash), byte[]> result,
        CancellationToken ct)
    {
        IReadOnlyList<WebDavResourceEntry> entries;
        try
        {
            using (ValidationDavClient.PushCategory(ValidationCategory.Directory))
            {
                entries = await RetryTransientAsync(() => Client.ListAsync(BootstrapDir, ct), ct).ConfigureAwait(false);
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return;
        }

        var headFiles = entries
            .Where(e => !e.IsCollection && e.Name.EndsWith("-head.json", StringComparison.Ordinal))
            .OrderByDescending(e => e.Name, StringComparer.Ordinal)
            .ToList();

        // Deduplicate pack downloads across all device heads (multi-device same version fetched at most once).
        var downloadedPacks = new Dictionary<string, byte[]?>(StringComparer.Ordinal);

        foreach (var hf in headFiles)
        {
            ct.ThrowIfCancellationRequested();
            var expectedDeviceId = hf.Name[..^"-head.json".Length];
            if (string.IsNullOrEmpty(expectedDeviceId)) continue;

            SnapshotHeadDto? head;
            try
            {
                using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotGet))
                {
                    var got = await RetryTransientAsync(() => Client.GetAsync($"{BootstrapDir}/{hf.Name}", ct), ct).ConfigureAwait(false);
                    head = VerifySnapshotHead(got.Content, expectedDeviceId);
                }
            }
            catch (WebDavSyncException ex) when (!IsNonFallbackError(ex))
            {
                continue;
            }

            if (head is null) continue;

            foreach (var packRef in head.Packs)
            {
                ct.ThrowIfCancellationRequested();
                // Match ONLY authoritative targets whose author device matches the snapshot head owner.
                var matches = packRef.Items
                    .Where(i =>
                        needed.TryGetValue((i.EntryId, i.SemanticHash), out var desc)
                        && string.Equals(desc.DeviceId, head.DeviceId, StringComparison.Ordinal)
                        && !result.ContainsKey((i.EntryId, i.SemanticHash)))
                    .ToList();
                if (matches.Count == 0) continue;

                byte[]? packBytes;
                if (!downloadedPacks.TryGetValue(packRef.PackPath, out packBytes))
                {
                    try
                    {
                        using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotGet))
                        {
                            var got = await RetryTransientAsync(() => Client.GetAsync(packRef.PackPath, ct), ct).ConfigureAwait(false);
                            LastSnapshotPackDownloadCount++;
                            if (got.Content.LongLength > Options.MaxSnapshotPackBytes
                                || got.Content.LongLength != packRef.PackBytes
                                || !string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), packRef.PackSha256, StringComparison.Ordinal)
                                || GroupedPackCodec.TryDecode(got.Content) is null)
                            {
                                packBytes = null;
                            }
                            else
                            {
                                packBytes = got.Content;
                            }
                        }
                    }
                    catch (WebDavSyncException ex) when (!IsNonFallbackError(ex))
                    {
                        packBytes = null;
                    }

                    downloadedPacks[packRef.PackPath] = packBytes;
                }

                if (packBytes is null) continue;

                foreach (var item in matches)
                {
                    var loc = new PackedEntryLocation(packRef.PackPath, "snap", item.Offset, item.Length, item.PayloadSha256);
                    var slice = GroupedPackCodec.ExtractPayload(packBytes, loc);
                    if (slice is not null)
                    {
                        result[(item.EntryId, item.SemanticHash)] = slice;
                    }
                }
            }

            if (result.Count == needed.Count) break;
        }
    }

    private async Task ReconcileOwnSnapshotHeadAsync(CancellationToken ct)
    {
        if (_snapshotHeadLoadedFromServer) return;
        _snapshotHeadLoadedFromServer = true;

        try
        {
            using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotGet))
            {
                var got = await RetryTransientAsync(() => Client.GetAsync(OwnSnapshotHeadPath, ct), ct).ConfigureAwait(false);
                var verified = VerifySnapshotHead(got.Content, DeviceId);
                if (verified is not null)
                {
                    _verifiedSnapshotHead = verified;
                    _ownSnapshotRevision = Math.Max(_ownSnapshotRevision, verified.Revision);
                    LastSnapshotHeadReconciled = true;
                }
                else
                {
                    _verifiedSnapshotHead = null;
                }
            }
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            _verifiedSnapshotHead = null;
        }
    }

    private async Task MaybeGenerateSnapshotAsync(IReadOnlyList<GroupedManifest> remoteManifests, CancellationToken ct)
    {
        // Reconstruct verified snapshot coverage state from our own head on startup/restart
        // (never depend solely on process-local hash sets).
        await ReconcileOwnSnapshotHeadAsync(ct).ConfigureAwait(false);

        // Compute current authoritative winners from manifests (excluding tombstones).
        var allCandidates = new Dictionary<Guid, List<SyncObjectDescriptor>>();
        var tombstones = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in remoteManifests)
        {
            foreach (var t in m.Tombstones) tombstones.Add(t.ObjectId);
            foreach (var d in m.Descriptors)
            {
                var id = Guid.Parse(d.ObjectId);
                if (!allCandidates.TryGetValue(id, out var list))
                {
                    list = [];
                    allCandidates[id] = list;
                }

                list.Add(d.ToCoreDescriptor());
            }
        }

        // Valid standalone delta versions currently authored & won by THIS device (base packs excluded).
        var validOwnDeltaHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        var validOwnDeltaEntries = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (id, cands) in allCandidates.OrderBy(kv => kv.Key))
        {
            var idStr = id.ToString("D").ToLowerInvariant();
            if (tombstones.Contains(idStr)) continue;
            var winner = SyncMergeCore.ReduceCandidates(cands, null).Remote;
            if (winner is null) continue;
            if (!string.Equals(winner.DeviceId, DeviceId, StringComparison.Ordinal)) continue;
            if (!_ownAuthored.TryGetValue(id, out var authored)) continue;
            if (!authored.GroupKey.StartsWith("d-", StringComparison.Ordinal)) continue;
            if (!string.Equals(authored.SemanticHash, winner.SemanticHash, StringComparison.Ordinal)) continue;
            if (!_localEntries.ContainsKey(id)) continue;

            validOwnDeltaHashes[idStr] = winner.SemanticHash;
            validOwnDeltaEntries[idStr] = id;
        }

        // Carry forward still-valid historical pack references from the verified previous head.
        // Partially invalidated packs keep ONLY their valid item entries (immutable pack file is NEVER re-uploaded).
        // Completely invalidated packs drop out of the index (physical deletion is out of scope here).
        var retainedPacks = new List<SnapshotPackRefDto>();
        var coveredKeys = new HashSet<(string EntryId, string Hash)>();
        var seenPackPaths = new HashSet<string>(StringComparer.Ordinal);
        var droppedPacks = 0;

        if (_verifiedSnapshotHead is not null)
        {
            foreach (var oldPack in _verifiedSnapshotHead.Packs)
            {
                if (!seenPackPaths.Add(oldPack.PackPath)) continue;

                var validItems = oldPack.Items
                    .Where(item =>
                        validOwnDeltaHashes.TryGetValue(item.EntryId, out var curHash)
                        && string.Equals(curHash, item.SemanticHash, StringComparison.Ordinal)
                        && coveredKeys.Add((item.EntryId, item.SemanticHash)))
                    .ToList();

                if (validItems.Count > 0)
                {
                    retainedPacks.Add(oldPack with { Items = validItems });
                }
                else
                {
                    droppedPacks++;
                }
            }
        }

        LastSnapshotRetainedPackCount = retainedPacks.Count;
        LastSnapshotDroppedPackCount = droppedPacks;

        // Collect valid own deltas NOT yet covered by retained packs.
        var uncoveredDeltas = new List<(Guid Id, string Hash, byte[] Wire)>();
        foreach (var (idStr, expectedHash) in validOwnDeltaHashes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (coveredKeys.Contains((idStr, expectedHash))) continue;
            var id = validOwnDeltaEntries[idStr];
            if (_localEntries.TryGetValue(id, out var entry))
            {
                var (wire, h) = await EncodeEntryAsync(entry, ct).ConfigureAwait(false);
                if (string.Equals(h, expectedHash, StringComparison.Ordinal))
                {
                    uncoveredDeltas.Add((id, h, wire));
                }
            }
        }

        LastSnapshotUncoveredCount = uncoveredDeltas.Count;
        if (uncoveredDeltas.Count < Options.SnapshotThreshold) return;

        await EnsureCollectionAsync(BootstrapDir, ct).ConfigureAwait(false);
        var newPackRefs = new List<SnapshotPackRefDto>();
        var chunk = new List<(Guid Id, string Hash, byte[] Wire)>();
        long chunkBytes = 0;

        async Task FlushSnapChunkAsync()
        {
            if (chunk.Count == 0) return;
            var packBytes = GroupedPackCodec.Encode(
                chunk.Select(c => (c.Id.ToString("D").ToLowerInvariant(), c.Hash, c.Wire)).ToList());
            var packSha = SyncKeyDerivation.Sha256Hex(packBytes);
            var packPath = $"{BootstrapDir}/snap-{packSha[..20]}.pack";

            using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotPut))
            {
                await RetryTransientAsync(
                    () => Client.PutAsync(packPath, packBytes, WebDavWriteCondition.None, "application/octet-stream", ct), ct)
                    .ConfigureAwait(false);
                LastSnapshotPackUploadBytes += packBytes.LongLength;
            }

            if (SimulateCrashDuringSnapshotPut)
            {
                SimulateCrashDuringSnapshotPut = false;
                throw new IOException("Simulated crash during snapshot generation (authoritative data intact).");
            }

            using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotReadBack))
            {
                var rb = await RetryTransientAsync(() => Client.GetAsync(packPath, ct), ct).ConfigureAwait(false);
                LastSnapshotPackReadBackBytes += rb.Content.LongLength;
                if (rb.Content.Length != packBytes.Length
                    || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), packSha, StringComparison.Ordinal)
                    || GroupedPackCodec.TryDecode(rb.Content) is null)
                {
                    throw new InvalidDataException($"Snapshot pack read-back failed: {packPath}");
                }
            }

            var decoded = GroupedPackCodec.TryDecode(packBytes)!;
            var items = decoded.Value.Index
                .Select(i => new SnapshotEntryIndexDto(i.EntryId, i.SemanticHash, i.Offset, i.Length, i.PayloadSha256))
                .ToList();
            if (seenPackPaths.Add(packPath))
            {
                newPackRefs.Add(new SnapshotPackRefDto(packPath, packSha, packBytes.LongLength, items));
            }
            chunk.Clear();
            chunkBytes = 0;
        }

        foreach (var item in uncoveredDeltas)
        {
            if (chunk.Count > 0 && (chunk.Count >= Options.MaxSnapshotEntries || chunkBytes + item.Wire.Length > Options.MaxSnapshotBytes))
            {
                await FlushSnapChunkAsync().ConfigureAwait(false);
            }

            chunk.Add(item);
            chunkBytes += item.Wire.Length;
        }

        await FlushSnapChunkAsync().ConfigureAwait(false);
        LastSnapshotNewPackCount = newPackRefs.Count;

        var combinedPacks = new List<SnapshotPackRefDto>(retainedPacks.Count + newPackRefs.Count);
        combinedPacks.AddRange(retainedPacks);
        combinedPacks.AddRange(newPackRefs);

        var nextRevision = _ownSnapshotRevision + 1;
        var head = new SnapshotHeadDto
        {
            Schema = 1,
            LibraryId = LibraryId,
            DeviceId = DeviceId,
            Generation = Options.SnapshotGeneration,
            KeyFingerprint = Session.SyncKeyFingerprint,
            Revision = nextRevision,
            Packs = combinedPacks,
        };
        var headBytes = SignSnapshotHead(head);
        var expectedHeadSha = SyncKeyDerivation.Sha256Hex(headBytes);
        if (headBytes.Length > Options.MaxSnapshotHeadBytes)
        {
            LastSnapshotHeadExceededLimit = true;
            return;
        }

        if (SimulateCrashBeforeSnapshotHeadPut)
        {
            SimulateCrashBeforeSnapshotHeadPut = false;
            throw new IOException("Simulated crash before snapshot head PUT (authoritative data intact).");
        }

        using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotPut))
        {
            await RetryTransientAsync(
                () => Client.PutAsync(OwnSnapshotHeadPath, headBytes, WebDavWriteCondition.None, "application/json", ct), ct)
                .ConfigureAwait(false);
            LastSnapshotIndexUploadBytes += headBytes.LongLength;
        }

        SnapshotHeadDto? verifiedHead;
        using (ValidationDavClient.PushCategory(ValidationCategory.SnapshotReadBack))
        {
            var rb = await RetryTransientAsync(() => Client.GetAsync(OwnSnapshotHeadPath, ct), ct).ConfigureAwait(false);
            LastSnapshotIndexReadBackBytes += rb.Content.LongLength;
            verifiedHead = VerifySnapshotHead(rb.Content, DeviceId);
            if (verifiedHead is null
                || verifiedHead.Revision != nextRevision
                || verifiedHead.Generation != head.Generation
                || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), expectedHeadSha, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Snapshot head read-back verification failed (mismatch or stale head).");
            }
        }

        if (SimulateCrashAfterSnapshotHeadReadBackBeforeAck)
        {
            SimulateCrashAfterSnapshotHeadReadBackBeforeAck = false;
            throw new IOException("Simulated crash after snapshot head read-back before local ack.");
        }

        _ownSnapshotRevision = verifiedHead.Revision;
        _verifiedSnapshotHead = verifiedHead;
        LastSnapshotGenerated = true;
    }

    private static bool TryUseCachedPack(string path, byte[] cached, ConcurrentDictionary<string, byte[]> target)
    {
        if (GroupedPackCodec.TryDecode(cached) is null) return false;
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

    public static ValidationStorageSnapshot AuditStorage(
        ValidationDavServer server, string root, IReadOnlyList<ValidationSyncDevice> devices)
    {
        var normRoot = root.Trim('/');
        var manifestPrefix = $"{normRoot}/manifests/";
        var packsPrefix = $"{normRoot}/packs/";
        var deltasPrefix = $"{normRoot}/deltas/";
        var snapPrefix = $"{normRoot}/bootstrap/";
        var attPrefix = $"{normRoot}/attachments/";

        var activePackPaths = new HashSet<string>(StringComparer.Ordinal);
        var logicalGroups = new HashSet<string>(StringComparer.Ordinal);
        var activeBytesByPack = new Dictionary<string, long>(StringComparer.Ordinal);
        long activeEntryBytes = 0;

        foreach (var dev in devices)
        {
            var raw = server.Inner.ReadRaw(dev.OwnManifestPath);
            if (raw is null) continue;
            var m = JsonSerializer.Deserialize<GroupedManifest>(raw);
            if (m is null) continue;
            foreach (var d in m.Descriptors)
            {
                activePackPaths.Add(d.Location.PackPath.Trim('/'));
                logicalGroups.Add(d.Location.GroupKey);
                activeEntryBytes += d.Location.Length;
                var pk = d.Location.PackPath.Trim('/');
                activeBytesByPack[pk] = activeBytesByPack.GetValueOrDefault(pk) + d.Location.Length;
            }
        }

        int activeRefPacks = 0, histRetainedPacks = 0, orphanPacks = 0, snapPacks = 0, manifestFiles = 0, attFiles = 0, totalFiles = 0;
        long activeRefPackBytes = 0, histRetainedBytes = 0, orphanBytes = 0, inPackDeadBytes = 0, snapBytes = 0, manifestBytes = 0, attBytes = 0, totalBytes = 0;

        foreach (var (path, size) in server.SnapshotObjectSizes())
        {
            totalFiles++;
            totalBytes += size;

            if (path.StartsWith(manifestPrefix, StringComparison.Ordinal))
            {
                manifestFiles++;
                manifestBytes += size;
            }
            else if (path.StartsWith(snapPrefix, StringComparison.Ordinal))
            {
                if (path.EndsWith(".pack", StringComparison.Ordinal)) snapPacks++;
                snapBytes += size;
            }
            else if (path.StartsWith(attPrefix, StringComparison.Ordinal))
            {
                attFiles++;
                attBytes += size;
            }
            else if (path.StartsWith(packsPrefix, StringComparison.Ordinal) || path.StartsWith(deltasPrefix, StringComparison.Ordinal))
            {
                if (activePackPaths.Contains(path))
                {
                    var live = activeBytesByPack.GetValueOrDefault(path);
                    var dead = Math.Max(0, size - live);
                    activeRefPacks++;
                    activeRefPackBytes += size;
                    inPackDeadBytes += dead;
                    if (path.StartsWith(packsPrefix, StringComparison.Ordinal) && dead > size / 2)
                    {
                        histRetainedPacks++;
                        histRetainedBytes += size;
                    }
                }
                else
                {
                    orphanPacks++;
                    orphanBytes += size;
                }
            }
        }

        return new ValidationStorageSnapshot(
            logicalGroups.Count, activeRefPacks, histRetainedPacks, orphanPacks, snapPacks,
            manifestFiles, attFiles, activeEntryBytes, activeRefPackBytes, histRetainedBytes,
            orphanBytes, inPackDeadBytes, snapBytes, manifestBytes, attBytes, totalFiles, totalBytes);
    }
}
