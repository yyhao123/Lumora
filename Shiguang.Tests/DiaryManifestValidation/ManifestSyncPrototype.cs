using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;
using Shiguang.Tests.DiaryLayoutValidation;

namespace Shiguang.Tests.DiaryManifestValidation;

internal sealed class ManifestSyncDevice
{
    public const int MaxDecompressedBytes = 128 * 1024 * 1024;
    public const int DefaultDeltaRefreshThreshold = 64;

    public string DeviceId { get; }
    public string LibraryId { get; }
    public ManifestStrategy Strategy { get; }
    public string Root { get; }
    public ValidationDavClient Client { get; }
    public IDiaryEncryptionSession Session { get; }
    public int Generation { get; init; } = 1;
    public int DeltaRefreshThreshold { get; init; } = DefaultDeltaRefreshThreshold;

    public string ManifestsDir => $"{Root}/manifests";
    public string ShardsDir => $"{ManifestsDir}/shards";
    public string BaseDir => $"{ManifestsDir}/base";
    public string DeltasDir => $"{ManifestsDir}/deltas";

    public string OwnEntryPath => Strategy switch
    {
        ManifestStrategy.R_FullRaw => $"{ManifestsDir}/{DeviceId}.json",
        ManifestStrategy.A_FullGzip => $"{ManifestsDir}/{DeviceId}.json.gz",
        ManifestStrategy.B_Shard64 or ManifestStrategy.C_Shard128 or ManifestStrategy.D_Shard256 or ManifestStrategy.E_BaseDelta
            => $"{ManifestsDir}/{DeviceId}-root.json",
        _ => throw new ArgumentOutOfRangeException(),
    };

    // Authoritative local metadata state (owned by this device)
    private readonly Dictionary<string, GroupedDescriptor> _ownDescriptors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncTombstoneRecord> _ownTombstones = new(StringComparer.Ordinal);
    // Sharded fast index: shardIdx -> set of objectIds/tombstoneIds owned by this device
    private readonly Dictionary<int, HashSet<string>> _ownShardDescIds = new();
    private readonly Dictionary<int, HashSet<string>> _ownShardTombIds = new();

    // Observed merged view from all devices
    private readonly Dictionary<string, GroupedDescriptor> _mergedWinners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncTombstoneRecord> _mergedTombstones = new(StringComparer.Ordinal);

    // Local cache (version-verified immutable objects)
    private readonly Dictionary<string, long> _observedRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _cachedRootBytes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _cachedSubObjects = new(StringComparer.Ordinal); // path -> raw bytes (SHA verified)
    private readonly HashSet<string> _ensuredDirs = new(StringComparer.Ordinal);

    // Current published state for own device
    private long _ownRevision;
    private ShardedRootIndexDto? _ownShardedRoot;
    private BaseDeltaRootIndexDto? _ownBaseDeltaRoot;
    private long _ownDeltaSeq;

    // Fault injection flags
    public bool SimulateCrashBeforeRootPut { get; set; }
    public bool SimulateCrashAfterRootReadBackBeforeAck { get; set; }

    // Per-round telemetry (reset each Publish / Pull)
    public long LastRootIndexBytes { get; private set; }
    public long LastShardOrDeltaBytes { get; private set; }
    public long LastBaseOrFullBytes { get; private set; }
    public long LastReadBackBytes { get; private set; }
    public int LastObjectsUploaded { get; private set; }
    public bool LastBaseRefreshed { get; private set; }
    public CpuWorkStats LastCpu { get; private set; } = new();

    public ManifestSyncDevice(
        string deviceId,
        string libraryId,
        ManifestStrategy strategy,
        string root,
        ValidationDavClient client,
        IDiaryEncryptionSession session)
    {
        DeviceId = deviceId;
        LibraryId = libraryId;
        Strategy = strategy;
        Root = root.Trim('/');
        Client = client;
        Session = session;
    }

    public IReadOnlyDictionary<string, GroupedDescriptor> MergedWinners => _mergedWinners;
    public IReadOnlyDictionary<string, SyncTombstoneRecord> MergedTombstones => _mergedTombstones;
    public IReadOnlyDictionary<string, GroupedDescriptor> OwnDescriptors => _ownDescriptors;
    public IReadOnlyDictionary<string, SyncTombstoneRecord> OwnTombstones => _ownTombstones;
    public long OwnRevision => _ownRevision;
    public int OwnDeltaBatchCount => _ownBaseDeltaRoot?.Deltas.Count ?? 0;

    public void SeedOwnState(IEnumerable<GroupedDescriptor> descriptors, IEnumerable<SyncTombstoneRecord> tombstones)
    {
        var shardCount = ManifestStrategyInfo.ShardCount(Strategy);
        foreach (var d in descriptors)
        {
            _ownDescriptors[d.ObjectId] = d;
            if (shardCount > 0)
            {
                var idx = ManifestStrategyInfo.StableShardIndex(d.ObjectId, shardCount);
                if (!_ownShardDescIds.TryGetValue(idx, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _ownShardDescIds[idx] = set;
                }
                set.Add(d.ObjectId);
            }
        }

        foreach (var t in tombstones)
        {
            _ownTombstones[t.ObjectId] = t;
            if (shardCount > 0)
            {
                var idx = ManifestStrategyInfo.StableShardIndex(t.ObjectId, shardCount);
                if (!_ownShardTombIds.TryGetValue(idx, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _ownShardTombIds[idx] = set;
                }
                set.Add(t.ObjectId);
            }
        }
    }

    public void ApplyOwnChanges(
        IEnumerable<GroupedDescriptor> upserts,
        IEnumerable<SyncTombstoneRecord> tombstones,
        out HashSet<int> touchedShards)
    {
        var shardCount = ManifestStrategyInfo.ShardCount(Strategy);
        touchedShards = [];
        foreach (var d in upserts)
        {
            _ownDescriptors[d.ObjectId] = d;
            _ownTombstones.Remove(d.ObjectId);
            if (shardCount > 0)
            {
                var idx = ManifestStrategyInfo.StableShardIndex(d.ObjectId, shardCount);
                if (!_ownShardDescIds.TryGetValue(idx, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _ownShardDescIds[idx] = set;
                }
                set.Add(d.ObjectId);
                touchedShards.Add(idx);
            }
        }

        foreach (var t in tombstones)
        {
            _ownTombstones[t.ObjectId] = t;
            _ownDescriptors.Remove(t.ObjectId);
            if (shardCount > 0)
            {
                var idx = ManifestStrategyInfo.StableShardIndex(t.ObjectId, shardCount);
                if (_ownShardDescIds.TryGetValue(idx, out var dset))
                {
                    dset.Remove(t.ObjectId);
                }
                if (!_ownShardTombIds.TryGetValue(idx, out var tset))
                {
                    tset = new HashSet<string>(StringComparer.Ordinal);
                    _ownShardTombIds[idx] = tset;
                }
                tset.Add(t.ObjectId);
                touchedShards.Add(idx);
            }
        }
    }

    public void ClearCache()
    {
        _observedRevisions.Clear();
        _cachedRootBytes.Clear();
        _cachedSubObjects.Clear();
        _ensuredDirs.Clear();
    }

    public byte[] ExportPersistedCache()
    {
        var dto = new PersistedDeviceCacheDto
        {
            DeviceId = DeviceId,
            ObservedRevisions = new Dictionary<string, long>(_observedRevisions, StringComparer.Ordinal),
            CachedRootBytes = new Dictionary<string, byte[]>(_cachedRootBytes, StringComparer.Ordinal),
            CachedSubObjects = new Dictionary<string, byte[]>(_cachedSubObjects, StringComparer.Ordinal),
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto);
    }

    public void ImportPersistedCache(byte[] cacheBytes)
    {
        ClearCache();
        var dto = JsonSerializer.Deserialize<PersistedDeviceCacheDto>(cacheBytes)!;
        foreach (var (k, v) in dto.ObservedRevisions) _observedRevisions[k] = v;
        foreach (var (k, v) in dto.CachedRootBytes) _cachedRootBytes[k] = v;
        foreach (var (k, v) in dto.CachedSubObjects) _cachedSubObjects[k] = v;
    }

    public void InitializeDirectoriesSync() => _ensuredDirs.Clear();

    public async Task InitializeLibraryAsync(CancellationToken ct = default)
    {
        await EnsureDirAsync(Root, ct).ConfigureAwait(false);
        await EnsureDirAsync(ManifestsDir, ct).ConfigureAwait(false);
        var shardCount = ManifestStrategyInfo.ShardCount(Strategy);
        if (shardCount > 0) await EnsureDirAsync(ShardsDir, ct).ConfigureAwait(false);
        if (Strategy == ManifestStrategy.E_BaseDelta)
        {
            await EnsureDirAsync(BaseDir, ct).ConfigureAwait(false);
            await EnsureDirAsync(DeltasDir, ct).ConfigureAwait(false);
        }
    }

    private async Task EnsureDirAsync(string path, CancellationToken ct)
    {
        if (!_ensuredDirs.Add(path)) return;
        await Client.CreateCollectionAsync(path, ct).ConfigureAwait(false);
    }

    private void ResetTelemetry()
    {
        LastRootIndexBytes = 0;
        LastShardOrDeltaBytes = 0;
        LastBaseOrFullBytes = 0;
        LastReadBackBytes = 0;
        LastObjectsUploaded = 0;
        LastBaseRefreshed = false;
        LastCpu = new CpuWorkStats();
    }

    private string ComputeHmac(byte[] unsignedBytes) => Session.ComputeSyncManifestHmac(unsignedBytes);

    // --- Publishing ---

    public async Task PublishAsync(
        IReadOnlyList<GroupedDescriptor> changedUpserts,
        IReadOnlyList<SyncTombstoneRecord> changedTombstones,
        bool isInitialFullPublish = false,
        CancellationToken ct = default)
    {
        ResetTelemetry();
        ApplyOwnChanges(changedUpserts, changedTombstones, out var touchedShards);

        await EnsureDirAsync(ManifestsDir, ct).ConfigureAwait(false);

        switch (Strategy)
        {
            case ManifestStrategy.R_FullRaw:
                await PublishFullAsync(compressed: false, ct).ConfigureAwait(false);
                break;
            case ManifestStrategy.A_FullGzip:
                await PublishFullAsync(compressed: true, ct).ConfigureAwait(false);
                break;
            case ManifestStrategy.B_Shard64:
            case ManifestStrategy.C_Shard128:
            case ManifestStrategy.D_Shard256:
                await PublishShardedAsync(isInitialFullPublish ? AllNonEmptyShards() : touchedShards, ct).ConfigureAwait(false);
                break;
            case ManifestStrategy.E_BaseDelta:
                await PublishBaseDeltaAsync(changedUpserts, changedTombstones, isInitialFullPublish, ct).ConfigureAwait(false);
                break;
        }
    }

    private HashSet<int> AllNonEmptyShards()
    {
        var set = new HashSet<int>();
        foreach (var kv in _ownShardDescIds) if (kv.Value.Count > 0) set.Add(kv.Key);
        foreach (var kv in _ownShardTombIds) if (kv.Value.Count > 0) set.Add(kv.Key);
        return set;
    }

    private async Task PublishFullAsync(bool compressed, CancellationToken ct)
    {
        var swSer = Stopwatch.StartNew();
        var sortedDesc = _ownDescriptors.Values.OrderBy(d => d.ObjectId, StringComparer.Ordinal).ToList();
        var sortedTomb = _ownTombstones.Values.OrderBy(t => t.ObjectId, StringComparer.Ordinal).ToList();
        var nextRev = _ownRevision + 1;

        var manifest = new GroupedManifest
        {
            Schema = 1,
            LibraryId = LibraryId,
            DeviceId = DeviceId,
            Revision = nextRev,
            Strategy = ManifestStrategyInfo.Code(Strategy),
            Descriptors = sortedDesc,
            Tombstones = sortedTomb,
            Hmac = "",
        };
        var unsignedBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var hmac = ComputeHmac(unsignedBytes);
        var signedBytes = JsonSerializer.SerializeToUtf8Bytes(manifest with { Hmac = hmac });
        swSer.Stop();

        double compressMs = 0;
        byte[] wireBytes;
        if (compressed)
        {
            var swComp = Stopwatch.StartNew();
            wireBytes = ManifestStrategyInfo.CompressGzip(signedBytes);
            swComp.Stop();
            compressMs = swComp.Elapsed.TotalMilliseconds;
        }
        else
        {
            wireBytes = signedBytes;
        }

        if (SimulateCrashBeforeRootPut)
        {
            SimulateCrashBeforeRootPut = false;
            throw new IOException("Simulated crash before full manifest PUT.");
        }

        using (ValidationDavClient.PushCategory(ValidationCategory.ManifestPut))
        {
            await Client.PutAsync(OwnEntryPath, wireBytes, WebDavWriteCondition.None,
                compressed ? "application/gzip" : "application/json", ct).ConfigureAwait(false);
            LastBaseOrFullBytes += wireBytes.LongLength;
            LastObjectsUploaded++;
        }

        byte[] rbBytes;
        using (ValidationDavClient.PushCategory(ValidationCategory.ManifestReadBack))
        {
            var rb = await Client.GetAsync(OwnEntryPath, ct).ConfigureAwait(false);
            rbBytes = rb.Content;
            LastReadBackBytes += rbBytes.LongLength;
        }

        var swVer = Stopwatch.StartNew();
        double decompMs = 0;
        byte[] rbJson = rbBytes;
        if (compressed)
        {
            var swDec = Stopwatch.StartNew();
            rbJson = ManifestStrategyInfo.DecompressGzipWithLimit(rbBytes, MaxDecompressedBytes);
            swDec.Stop();
            decompMs = swDec.Elapsed.TotalMilliseconds;
        }

        var verified = VerifyFullManifest(rbJson, DeviceId);
        if (verified is null || verified.Revision != nextRev
            || !string.Equals(SyncKeyDerivation.Sha256Hex(rbBytes), SyncKeyDerivation.Sha256Hex(wireBytes), StringComparison.Ordinal))
        {
            throw new InvalidDataException("Full manifest read-back verification failed.");
        }
        swVer.Stop();

        if (SimulateCrashAfterRootReadBackBeforeAck)
        {
            SimulateCrashAfterRootReadBackBeforeAck = false;
            throw new IOException("Simulated crash after full manifest read-back before ack.");
        }

        _ownRevision = verified.Revision;
        _observedRevisions[DeviceId] = verified.Revision;
        _cachedRootBytes[OwnEntryPath] = wireBytes;

        LastCpu = new CpuWorkStats
        {
            DescriptorsSerialized = sortedDesc.Count,
            DescriptorsDeserialized = sortedDesc.Count,
            DescriptorsSorted = sortedDesc.Count,
            DescriptorsHmacComputed = sortedDesc.Count,
            FullScanOnSerialize = sortedDesc.Count >= 1000,
            FullScanOnDeserialize = sortedDesc.Count >= 1000,
            FullScanOnSort = sortedDesc.Count >= 1000,
            FullScanOnHmac = sortedDesc.Count >= 1000,
            SerializeAndSignMs = swSer.Elapsed.TotalMilliseconds,
            VerifyAndParseMs = swVer.Elapsed.TotalMilliseconds,
            CompressMs = compressMs,
            DecompressMs = decompMs,
        };
    }

    private async Task PublishShardedAsync(HashSet<int> dirtyShards, CancellationToken ct)
    {
        await EnsureDirAsync(ShardsDir, ct).ConfigureAwait(false);
        var shardCount = ManifestStrategyInfo.ShardCount(Strategy);
        var nextRev = _ownRevision + 1;
        var nextShardMap = (_ownShardedRoot?.Shards ?? []).ToDictionary(s => s.ShardIndex);

        var swSer = Stopwatch.StartNew();
        var swVer = new Stopwatch();
        int descSerialized = 0, descDeserialized = 0, descSorted = 0;

        var toUpload = new List<(int Idx, string Path, string Sha, byte[] Bytes, int DescCnt, int TombCnt)>();
        foreach (var idx in dirtyShards.OrderBy(x => x))
        {
            var descIds = _ownShardDescIds.TryGetValue(idx, out var ds) ? ds : [];
            var tombIds = _ownShardTombIds.TryGetValue(idx, out var ts) ? ts : [];

            if (descIds.Count == 0 && tombIds.Count == 0)
            {
                nextShardMap.Remove(idx);
                continue;
            }

            var shardDescs = descIds.Select(id => _ownDescriptors[id]).OrderBy(d => d.ObjectId, StringComparer.Ordinal).ToList();
            var shardTombs = tombIds.Select(id => _ownTombstones[id]).OrderBy(t => t.ObjectId, StringComparer.Ordinal).ToList();
            descSerialized += shardDescs.Count;
            descSorted += shardDescs.Count;

            var payload = new ManifestShardPayloadDto
            {
                Schema = 1,
                LibraryId = LibraryId,
                DeviceId = DeviceId,
                Generation = Generation,
                KeyFingerprint = Session.SyncKeyFingerprint,
                ShardIndex = idx,
                ShardRevision = nextRev,
                Descriptors = shardDescs,
                Tombstones = shardTombs,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            var sha = SyncKeyDerivation.Sha256Hex(bytes);
            var path = $"{ShardsDir}/{DeviceId}-s{idx:D3}-{sha[..16]}.json";
            toUpload.Add((idx, path, sha, bytes, shardDescs.Count, shardTombs.Count));
        }

        // Upload dirty immutable shards & GET read-back verify each before publishing root!
        await Parallel.ForEachAsync(
            toUpload,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (item, token) =>
            {
                using (ValidationDavClient.PushCategory(ValidationCategory.BodyPut))
                {
                    await Client.PutAsync(item.Path, item.Bytes, WebDavWriteCondition.None, "application/json", token).ConfigureAwait(false);
                }

                using (ValidationDavClient.PushCategory(ValidationCategory.BodyReadBack))
                {
                    var rb = await Client.GetAsync(item.Path, token).ConfigureAwait(false);
                    if (rb.Content.Length != item.Bytes.Length
                        || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), item.Sha, StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Shard read-back verification failed: {item.Path}");
                    }
                }
            }).ConfigureAwait(false);

        foreach (var item in toUpload)
        {
            LastShardOrDeltaBytes += item.Bytes.LongLength;
            LastReadBackBytes += item.Bytes.LongLength;
            LastObjectsUploaded++;
            _cachedSubObjects[item.Path] = item.Bytes;
            descDeserialized += item.DescCnt;
            nextShardMap[item.Idx] = new ShardRefDto(item.Idx, item.Path, item.Sha, item.Bytes.LongLength, nextRev, item.DescCnt, item.TombCnt);
        }

        var rootUnsigned = new ShardedRootIndexDto
        {
            Schema = 1,
            LibraryId = LibraryId,
            DeviceId = DeviceId,
            Strategy = ManifestStrategyInfo.Code(Strategy),
            Generation = Generation,
            KeyFingerprint = Session.SyncKeyFingerprint,
            Revision = nextRev,
            ShardCount = shardCount,
            TotalDescriptors = _ownDescriptors.Count,
            TotalTombstones = _ownTombstones.Count,
            Shards = nextShardMap.Values.OrderBy(s => s.ShardIndex).ToList(),
            Hmac = "",
        };
        var rootHmac = ComputeHmac(JsonSerializer.SerializeToUtf8Bytes(rootUnsigned));
        var rootBytes = JsonSerializer.SerializeToUtf8Bytes(rootUnsigned with { Hmac = rootHmac });
        var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);
        swSer.Stop();

        if (SimulateCrashBeforeRootPut)
        {
            SimulateCrashBeforeRootPut = false;
            throw new IOException("Simulated crash before sharded root PUT.");
        }

        using (ValidationDavClient.PushCategory(ValidationCategory.ManifestPut))
        {
            await Client.PutAsync(OwnEntryPath, rootBytes, WebDavWriteCondition.None, "application/json", ct).ConfigureAwait(false);
            LastRootIndexBytes += rootBytes.LongLength;
            LastObjectsUploaded++;
        }

        swVer.Start();
        using (ValidationDavClient.PushCategory(ValidationCategory.ManifestReadBack))
        {
            var rb = await Client.GetAsync(OwnEntryPath, ct).ConfigureAwait(false);
            LastReadBackBytes += rb.Content.LongLength;
            var verifiedRoot = VerifyShardedRoot(rb.Content, DeviceId);
            if (verifiedRoot is null || verifiedRoot.Revision != nextRev
                || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), rootSha, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Sharded root read-back verification failed.");
            }
            swVer.Stop();

            if (SimulateCrashAfterRootReadBackBeforeAck)
            {
                SimulateCrashAfterRootReadBackBeforeAck = false;
                throw new IOException("Simulated crash after sharded root read-back before ack.");
            }

            _ownRevision = verifiedRoot.Revision;
            _ownShardedRoot = verifiedRoot;
            _observedRevisions[DeviceId] = verifiedRoot.Revision;
            _cachedRootBytes[OwnEntryPath] = rootBytes;
        }

        LastCpu = new CpuWorkStats
        {
            DescriptorsSerialized = descSerialized,
            DescriptorsDeserialized = descDeserialized,
            DescriptorsSorted = descSorted,
            DescriptorsHmacComputed = 0, // HMAC computed ONLY on compact root index (<= shardCount entries)!
            FullScanOnSerialize = descSerialized >= Math.Max(1, _ownDescriptors.Count / 2) && _ownDescriptors.Count >= 1000,
            FullScanOnDeserialize = descDeserialized >= Math.Max(1, _ownDescriptors.Count / 2) && _ownDescriptors.Count >= 1000,
            FullScanOnSort = descSorted >= Math.Max(1, _ownDescriptors.Count / 2) && _ownDescriptors.Count >= 1000,
            FullScanOnHmac = false,
            SerializeAndSignMs = swSer.Elapsed.TotalMilliseconds,
            VerifyAndParseMs = swVer.Elapsed.TotalMilliseconds,
        };
    }

    private async Task PublishBaseDeltaAsync(
        IReadOnlyList<GroupedDescriptor> changedUpserts,
        IReadOnlyList<SyncTombstoneRecord> changedTombstones,
        bool isInitialFullPublish,
        CancellationToken ct)
    {
        await EnsureDirAsync(BaseDir, ct).ConfigureAwait(false);
        await EnsureDirAsync(DeltasDir, ct).ConfigureAwait(false);
        var nextRev = _ownRevision + 1;
        var swSer = Stopwatch.StartNew();
        var swVer = new Stopwatch();

        var existingDeltas = _ownBaseDeltaRoot?.Deltas ?? [];
        var mustRefreshBase = isInitialFullPublish
                              || _ownBaseDeltaRoot?.BaseRef is null
                              || existingDeltas.Count >= DeltaRefreshThreshold;

        BaseOrDeltaRefDto? nextBaseRef = _ownBaseDeltaRoot?.BaseRef;
        var nextDeltas = new List<BaseOrDeltaRefDto>();
        int descSerialized = 0, descDeserialized = 0, descSorted = 0;

        if (mustRefreshBase)
        {
            LastBaseRefreshed = true;
            var allDescs = _ownDescriptors.Values.OrderBy(d => d.ObjectId, StringComparer.Ordinal).ToList();
            var allTombs = _ownTombstones.Values.OrderBy(t => t.ObjectId, StringComparer.Ordinal).ToList();
            descSerialized = allDescs.Count;
            descSorted = allDescs.Count;
            var baseSeq = nextRev;
            var basePayload = new DeltaBatchPayloadDto
            {
                Schema = 1,
                LibraryId = LibraryId,
                DeviceId = DeviceId,
                Generation = Generation,
                KeyFingerprint = Session.SyncKeyFingerprint,
                Seq = baseSeq,
                BaseSeq = 0,
                Upserts = allDescs,
                Tombstones = allTombs,
            };
            var baseBytes = JsonSerializer.SerializeToUtf8Bytes(basePayload);
            var baseSha = SyncKeyDerivation.Sha256Hex(baseBytes);
            var basePath = $"{BaseDir}/{DeviceId}-b{baseSeq}-{baseSha[..16]}.json";

            using (ValidationDavClient.PushCategory(ValidationCategory.BodyPut))
            {
                await Client.PutAsync(basePath, baseBytes, WebDavWriteCondition.None, "application/json", ct).ConfigureAwait(false);
                LastBaseOrFullBytes += baseBytes.LongLength;
                LastObjectsUploaded++;
            }

            using (ValidationDavClient.PushCategory(ValidationCategory.BodyReadBack))
            {
                var rb = await Client.GetAsync(basePath, ct).ConfigureAwait(false);
                LastReadBackBytes += rb.Content.LongLength;
                if (rb.Content.Length != baseBytes.Length
                    || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), baseSha, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Base manifest read-back failed: {basePath}");
                }
            }

            _cachedSubObjects[basePath] = baseBytes;
            nextBaseRef = new BaseOrDeltaRefDto(baseSeq, basePath, baseSha, baseBytes.LongLength, allDescs.Count, allTombs.Count);
            descDeserialized = allDescs.Count;
            _ownDeltaSeq = baseSeq;
        }
        else
        {
            nextDeltas.AddRange(existingDeltas);
            var deltaSeq = Math.Max(_ownDeltaSeq, nextBaseRef!.Seq) + 1;
            var upsertsList = changedUpserts.OrderBy(d => d.ObjectId, StringComparer.Ordinal).ToList();
            var tombsList = changedTombstones.OrderBy(t => t.ObjectId, StringComparer.Ordinal).ToList();
            descSerialized = upsertsList.Count;
            descSorted = upsertsList.Count;

            var deltaPayload = new DeltaBatchPayloadDto
            {
                Schema = 1,
                LibraryId = LibraryId,
                DeviceId = DeviceId,
                Generation = Generation,
                KeyFingerprint = Session.SyncKeyFingerprint,
                Seq = deltaSeq,
                BaseSeq = nextBaseRef.Seq,
                Upserts = upsertsList,
                Tombstones = tombsList,
            };
            var deltaBytes = JsonSerializer.SerializeToUtf8Bytes(deltaPayload);
            var deltaSha = SyncKeyDerivation.Sha256Hex(deltaBytes);
            var deltaPath = $"{DeltasDir}/{DeviceId}-d{deltaSeq}-{deltaSha[..16]}.json";

            using (ValidationDavClient.PushCategory(ValidationCategory.BodyPut))
            {
                await Client.PutAsync(deltaPath, deltaBytes, WebDavWriteCondition.None, "application/json", ct).ConfigureAwait(false);
                LastShardOrDeltaBytes += deltaBytes.LongLength;
                LastObjectsUploaded++;
            }

            using (ValidationDavClient.PushCategory(ValidationCategory.BodyReadBack))
            {
                var rb = await Client.GetAsync(deltaPath, ct).ConfigureAwait(false);
                LastReadBackBytes += rb.Content.LongLength;
                if (rb.Content.Length != deltaBytes.Length
                    || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), deltaSha, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"Delta batch read-back failed: {deltaPath}");
                }
            }

            _cachedSubObjects[deltaPath] = deltaBytes;
            nextDeltas.Add(new BaseOrDeltaRefDto(deltaSeq, deltaPath, deltaSha, deltaBytes.LongLength, upsertsList.Count, tombsList.Count));
            descDeserialized = upsertsList.Count;
            _ownDeltaSeq = deltaSeq;
        }

        var rootUnsigned = new BaseDeltaRootIndexDto
        {
            Schema = 1,
            LibraryId = LibraryId,
            DeviceId = DeviceId,
            Strategy = ManifestStrategyInfo.Code(Strategy),
            Generation = Generation,
            KeyFingerprint = Session.SyncKeyFingerprint,
            Revision = nextRev,
            BaseRef = nextBaseRef,
            Deltas = nextDeltas,
            Hmac = "",
        };
        var rootHmac = ComputeHmac(JsonSerializer.SerializeToUtf8Bytes(rootUnsigned));
        var rootBytes = JsonSerializer.SerializeToUtf8Bytes(rootUnsigned with { Hmac = rootHmac });
        var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);
        swSer.Stop();

        if (SimulateCrashBeforeRootPut)
        {
            SimulateCrashBeforeRootPut = false;
            throw new IOException("Simulated crash before base+delta root PUT.");
        }

        using (ValidationDavClient.PushCategory(ValidationCategory.ManifestPut))
        {
            await Client.PutAsync(OwnEntryPath, rootBytes, WebDavWriteCondition.None, "application/json", ct).ConfigureAwait(false);
            LastRootIndexBytes += rootBytes.LongLength;
            LastObjectsUploaded++;
        }

        swVer.Start();
        using (ValidationDavClient.PushCategory(ValidationCategory.ManifestReadBack))
        {
            var rb = await Client.GetAsync(OwnEntryPath, ct).ConfigureAwait(false);
            LastReadBackBytes += rb.Content.LongLength;
            var verifiedRoot = VerifyBaseDeltaRoot(rb.Content, DeviceId);
            if (verifiedRoot is null || verifiedRoot.Revision != nextRev
                || !string.Equals(SyncKeyDerivation.Sha256Hex(rb.Content), rootSha, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Base+delta root read-back verification failed.");
            }
            swVer.Stop();

            if (SimulateCrashAfterRootReadBackBeforeAck)
            {
                SimulateCrashAfterRootReadBackBeforeAck = false;
                throw new IOException("Simulated crash after base+delta root read-back before ack.");
            }

            _ownRevision = verifiedRoot.Revision;
            _ownBaseDeltaRoot = verifiedRoot;
            _observedRevisions[DeviceId] = verifiedRoot.Revision;
            _cachedRootBytes[OwnEntryPath] = rootBytes;
        }

        LastCpu = new CpuWorkStats
        {
            DescriptorsSerialized = descSerialized,
            DescriptorsDeserialized = descDeserialized,
            DescriptorsSorted = descSorted,
            DescriptorsHmacComputed = 0, // HMAC on tiny root index only!
            FullScanOnSerialize = mustRefreshBase && _ownDescriptors.Count >= 1000,
            FullScanOnDeserialize = mustRefreshBase && _ownDescriptors.Count >= 1000,
            FullScanOnSort = mustRefreshBase && _ownDescriptors.Count >= 1000,
            FullScanOnHmac = false,
            SerializeAndSignMs = swSer.Elapsed.TotalMilliseconds,
            VerifyAndParseMs = swVer.Elapsed.TotalMilliseconds,
        };
    }

    // --- Pulling / Merging ---

    public async Task PullAndMergeAsync(bool allowCache = true, CancellationToken ct = default)
    {
        ResetTelemetry();
        var swVer = Stopwatch.StartNew();
        double decompMs = 0;
        int descDeserialized = 0;

        IReadOnlyList<WebDavResourceEntry> entries;
        using (ValidationDavClient.PushCategory(ValidationCategory.Directory))
        {
            entries = await Client.ListAsync(ManifestsDir, ct).ConfigureAwait(false);
        }

        var candidates = new Dictionary<string, List<GroupedDescriptor>>(StringComparer.Ordinal);
        var allTombstones = new Dictionary<string, SyncTombstoneRecord>(StringComparer.Ordinal);

        void AddDesc(GroupedDescriptor d)
        {
            if (!candidates.TryGetValue(d.ObjectId, out var list))
            {
                list = [];
                candidates[d.ObjectId] = list;
            }
            list.Add(d);
        }

        void AddTomb(SyncTombstoneRecord t)
        {
            if (!allTombstones.TryGetValue(t.ObjectId, out var cur) || t.DeletedHlc > cur.DeletedHlc)
            {
                allTombstones[t.ObjectId] = t;
            }
        }

        var rootFiles = Strategy switch
        {
            ManifestStrategy.R_FullRaw => entries.Where(e => !e.IsCollection && e.Name.EndsWith(".json", StringComparison.Ordinal)).ToList(),
            ManifestStrategy.A_FullGzip => entries.Where(e => !e.IsCollection && e.Name.EndsWith(".json.gz", StringComparison.Ordinal)).ToList(),
            _ => entries.Where(e => !e.IsCollection && e.Name.EndsWith("-root.json", StringComparison.Ordinal)).ToList(),
        };

        foreach (var file in rootFiles.OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            var devId = Strategy switch
            {
                ManifestStrategy.R_FullRaw => file.Name[..^".json".Length],
                ManifestStrategy.A_FullGzip => file.Name[..^".json.gz".Length],
                _ => file.Name[..^"-root.json".Length],
            };
            var path = $"{ManifestsDir}/{file.Name}";

            byte[] rootBytes;
            using (ValidationDavClient.PushCategory(ValidationCategory.PeerManifestGet))
            {
                var got = await Client.GetAsync(path, ct).ConfigureAwait(false);
                rootBytes = got.Content;
                if (Strategy is ManifestStrategy.R_FullRaw or ManifestStrategy.A_FullGzip)
                    LastBaseOrFullBytes += rootBytes.LongLength;
                else
                    LastRootIndexBytes += rootBytes.LongLength;
            }

            if (Strategy is ManifestStrategy.R_FullRaw or ManifestStrategy.A_FullGzip)
            {
                byte[] jsonBytes = rootBytes;
                if (Strategy == ManifestStrategy.A_FullGzip)
                {
                    var swDec = Stopwatch.StartNew();
                    jsonBytes = ManifestStrategyInfo.DecompressGzipWithLimit(rootBytes, MaxDecompressedBytes);
                    swDec.Stop();
                    decompMs += swDec.Elapsed.TotalMilliseconds;
                }

                var m = VerifyFullManifest(jsonBytes, devId)
                    ?? throw new InvalidDataException($"Invalid full manifest for {devId}");
                CheckRollback(devId, m.Revision);
                descDeserialized += m.Descriptors.Count;
                foreach (var d in m.Descriptors) AddDesc(d);
                foreach (var t in m.Tombstones) AddTomb(t);
                _observedRevisions[devId] = m.Revision;
                if (allowCache) _cachedRootBytes[path] = rootBytes;
                if (devId == DeviceId) _ownRevision = Math.Max(_ownRevision, m.Revision);
            }
            else if (Strategy is ManifestStrategy.B_Shard64 or ManifestStrategy.C_Shard128 or ManifestStrategy.D_Shard256)
            {
                var root = VerifyShardedRoot(rootBytes, devId)
                    ?? throw new InvalidDataException($"Invalid sharded root for {devId}");
                CheckRollback(devId, root.Revision);
                _observedRevisions[devId] = root.Revision;
                if (allowCache) _cachedRootBytes[path] = rootBytes;
                if (devId == DeviceId)
                {
                    _ownRevision = Math.Max(_ownRevision, root.Revision);
                    _ownShardedRoot = root;
                }

                var toFetch = new List<ShardRefDto>();
                var shardBytesMap = new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var sref in root.Shards)
                {
                    if (allowCache && _cachedSubObjects.TryGetValue(sref.Path, out var cached)
                        && cached.LongLength == sref.Bytes
                        && string.Equals(SyncKeyDerivation.Sha256Hex(cached), sref.Sha256, StringComparison.Ordinal))
                    {
                        shardBytesMap[sref.Path] = cached;
                    }
                    else
                    {
                        toFetch.Add(sref);
                    }
                }

                await Parallel.ForEachAsync(
                    toFetch,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                    async (sref, token) =>
                    {
                        using (ValidationDavClient.PushCategory(ValidationCategory.BodyGet))
                        {
                            var got = await Client.GetAsync(sref.Path, token).ConfigureAwait(false);
                            if (got.Content.LongLength != sref.Bytes
                                || !string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), sref.Sha256, StringComparison.Ordinal))
                            {
                                throw new InvalidDataException($"Shard corrupted or truncated: {sref.Path}");
                            }
                            shardBytesMap[sref.Path] = got.Content;
                            if (allowCache) _cachedSubObjects[sref.Path] = got.Content;
                        }
                    }).ConfigureAwait(false);

                foreach (var fetched in toFetch)
                {
                    LastShardOrDeltaBytes += fetched.Bytes;
                }

                foreach (var sref in root.Shards)
                {
                    var shard = JsonSerializer.Deserialize<ManifestShardPayloadDto>(shardBytesMap[sref.Path])
                        ?? throw new InvalidDataException($"Shard JSON invalid: {sref.Path}");
                    if (shard.LibraryId != LibraryId || shard.DeviceId != devId || shard.ShardIndex != sref.ShardIndex
                        || shard.KeyFingerprint != Session.SyncKeyFingerprint)
                    {
                        throw new InvalidDataException($"Shard identity mismatch: {sref.Path}");
                    }
                    if (allowCache && toFetch.All(f => f.Path != sref.Path))
                    {
                        // Cache hit: do NOT count as newly deserialized wire work if only merging unchanged?
                        // We still track descriptor count loaded for honest accounting.
                    }
                    descDeserialized += shard.Descriptors.Count;
                    foreach (var d in shard.Descriptors) AddDesc(d);
                    foreach (var t in shard.Tombstones) AddTomb(t);
                }
            }
            else if (Strategy == ManifestStrategy.E_BaseDelta)
            {
                var root = VerifyBaseDeltaRoot(rootBytes, devId)
                    ?? throw new InvalidDataException($"Invalid base+delta root for {devId}");
                CheckRollback(devId, root.Revision);
                _observedRevisions[devId] = root.Revision;
                if (allowCache) _cachedRootBytes[path] = rootBytes;
                if (devId == DeviceId)
                {
                    _ownRevision = Math.Max(_ownRevision, root.Revision);
                    _ownBaseDeltaRoot = root;
                }

                // Validate delta sequence continuity (no gaps allowed!).
                var baseSeq = root.BaseRef?.Seq ?? 0;
                long expectedSeq = baseSeq + 1;
                foreach (var dref in root.Deltas.OrderBy(d => d.Seq))
                {
                    if (dref.Seq != expectedSeq)
                    {
                        throw new InvalidDataException($"Delta sequence gap for {devId}: expected {expectedSeq}, got {dref.Seq}");
                    }
                    expectedSeq++;
                }

                var subRefs = new List<(BaseOrDeltaRefDto Ref, bool IsBase)>();
                if (root.BaseRef is not null) subRefs.Add((root.BaseRef, true));
                foreach (var dref in root.Deltas) subRefs.Add((dref, false));

                var subBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var (sref, isBase) in subRefs)
                {
                    if (allowCache && _cachedSubObjects.TryGetValue(sref.Path, out var cached)
                        && cached.LongLength == sref.Bytes
                        && string.Equals(SyncKeyDerivation.Sha256Hex(cached), sref.Sha256, StringComparison.Ordinal))
                    {
                        subBytes[sref.Path] = cached;
                    }
                    else
                    {
                        using (ValidationDavClient.PushCategory(ValidationCategory.BodyGet))
                        {
                            var got = await Client.GetAsync(sref.Path, ct).ConfigureAwait(false);
                            if (got.Content.LongLength != sref.Bytes
                                || !string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), sref.Sha256, StringComparison.Ordinal))
                            {
                                throw new InvalidDataException($"Base/Delta corrupted or truncated: {sref.Path}");
                            }
                            subBytes[sref.Path] = got.Content;
                            if (allowCache) _cachedSubObjects[sref.Path] = got.Content;
                            if (isBase) LastBaseOrFullBytes += sref.Bytes;
                            else LastShardOrDeltaBytes += sref.Bytes;
                        }
                    }
                }

                foreach (var (sref, _) in subRefs)
                {
                    var batch = JsonSerializer.Deserialize<DeltaBatchPayloadDto>(subBytes[sref.Path])
                        ?? throw new InvalidDataException($"Batch JSON invalid: {sref.Path}");
                    if (batch.LibraryId != LibraryId || batch.DeviceId != devId || batch.Seq != sref.Seq
                        || batch.KeyFingerprint != Session.SyncKeyFingerprint)
                    {
                        throw new InvalidDataException($"Batch identity mismatch: {sref.Path}");
                    }
                    descDeserialized += batch.Upserts.Count;
                    foreach (var d in batch.Upserts) AddDesc(d);
                    foreach (var t in batch.Tombstones) AddTomb(t);
                }
            }
        }

        // Apply deterministic merge via real SyncMergeCore (tombstones always win over descriptors).
        _mergedTombstones.Clear();
        foreach (var (id, t) in allTombstones) _mergedTombstones[id] = t;

        _mergedWinners.Clear();
        foreach (var (id, list) in candidates)
        {
            if (_mergedTombstones.ContainsKey(id)) continue;
            var reduced = SyncMergeCore.ReduceCandidates(list.Select(d => d.ToCoreDescriptor()).ToList(), null).Remote;
            if (reduced is not null)
            {
                _mergedWinners[id] = list.First(d => d.SemanticHash == reduced.SemanticHash && d.DeviceId == reduced.DeviceId);
            }
        }

        swVer.Stop();
        LastCpu = new CpuWorkStats
        {
            DescriptorsDeserialized = descDeserialized,
            FullScanOnDeserialize = descDeserialized >= 10000,
            VerifyAndParseMs = swVer.Elapsed.TotalMilliseconds,
            DecompressMs = decompMs,
        };
    }

    private void CheckRollback(string devId, long remoteRevision)
    {
        if (_observedRevisions.TryGetValue(devId, out var prev) && remoteRevision < prev)
        {
            throw new InvalidDataException($"Manifest revision rollback detected for {devId}: {remoteRevision} < {prev}");
        }
    }

    // --- Verifiers ---

    internal GroupedManifest? VerifyFullManifest(byte[] jsonBytes, string expectedDeviceId)
    {
        GroupedManifest? m;
        try { m = JsonSerializer.Deserialize<GroupedManifest>(jsonBytes); }
        catch (JsonException) { return null; }

        if (m is null || m.Schema != 1 || m.LibraryId != LibraryId || m.DeviceId != expectedDeviceId || m.Revision < 1)
            return null;

        var expectedHmac = ComputeHmac(JsonSerializer.SerializeToUtf8Bytes(m with { Hmac = "" }));
        return string.Equals(expectedHmac, m.Hmac, StringComparison.Ordinal) ? m : null;
    }

    internal ShardedRootIndexDto? VerifyShardedRoot(byte[] jsonBytes, string expectedDeviceId)
    {
        ShardedRootIndexDto? r;
        try { r = JsonSerializer.Deserialize<ShardedRootIndexDto>(jsonBytes); }
        catch (JsonException) { return null; }

        if (r is null || r.Schema != 1 || r.LibraryId != LibraryId || r.DeviceId != expectedDeviceId
            || r.Generation != Generation || r.KeyFingerprint != Session.SyncKeyFingerprint || r.Revision < 1
            || r.ShardCount != ManifestStrategyInfo.ShardCount(Strategy))
            return null;

        var expectedHmac = ComputeHmac(JsonSerializer.SerializeToUtf8Bytes(r with { Hmac = "" }));
        return string.Equals(expectedHmac, r.Hmac, StringComparison.Ordinal) ? r : null;
    }

    internal BaseDeltaRootIndexDto? VerifyBaseDeltaRoot(byte[] jsonBytes, string expectedDeviceId)
    {
        BaseDeltaRootIndexDto? r;
        try { r = JsonSerializer.Deserialize<BaseDeltaRootIndexDto>(jsonBytes); }
        catch (JsonException) { return null; }

        if (r is null || r.Schema != 1 || r.LibraryId != LibraryId || r.DeviceId != expectedDeviceId
            || r.Generation != Generation || r.KeyFingerprint != Session.SyncKeyFingerprint || r.Revision < 1)
            return null;

        var expectedHmac = ComputeHmac(JsonSerializer.SerializeToUtf8Bytes(r with { Hmac = "" }));
        return string.Equals(expectedHmac, r.Hmac, StringComparison.Ordinal) ? r : null;
    }

    public static (int ActiveFiles, long ActiveBytes, int OrphanFiles, long OrphanBytes) AuditManifestStorage(
        ValidationDavServer server, string root, IReadOnlyList<ManifestSyncDevice> devices)
    {
        var normPrefix = $"{root.Trim('/')}/manifests/";
        var activePaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in devices)
        {
            activePaths.Add(d.OwnEntryPath.Trim('/'));
            if (d._ownShardedRoot is not null)
            {
                foreach (var s in d._ownShardedRoot.Shards) activePaths.Add(s.Path.Trim('/'));
            }
            if (d._ownBaseDeltaRoot is not null)
            {
                if (d._ownBaseDeltaRoot.BaseRef is not null) activePaths.Add(d._ownBaseDeltaRoot.BaseRef.Path.Trim('/'));
                foreach (var dl in d._ownBaseDeltaRoot.Deltas) activePaths.Add(dl.Path.Trim('/'));
            }
        }

        int af = 0, of = 0;
        long ab = 0, ob = 0;
        foreach (var (path, size) in server.SnapshotObjectSizes())
        {
            if (!path.StartsWith(normPrefix, StringComparison.Ordinal)) continue;
            if (activePaths.Contains(path)) { af++; ab += size; }
            else { of++; ob += size; }
        }

        return (af, ab, of, ob);
    }
}
