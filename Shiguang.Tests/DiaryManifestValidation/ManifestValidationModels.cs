using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;
using Shiguang.Tests.DiaryLayoutValidation;

namespace Shiguang.Tests.DiaryManifestValidation;

internal enum ManifestStrategy
{
    R_FullRaw,
    A_FullGzip,
    B_Shard64,
    C_Shard128,
    D_Shard256,
    E_BaseDelta,
}

internal static class ManifestStrategyInfo
{
    public static readonly ManifestStrategy[] All =
    [
        ManifestStrategy.R_FullRaw,
        ManifestStrategy.A_FullGzip,
        ManifestStrategy.B_Shard64,
        ManifestStrategy.C_Shard128,
        ManifestStrategy.D_Shard256,
        ManifestStrategy.E_BaseDelta,
    ];

    public static string Code(ManifestStrategy s) => s switch
    {
        ManifestStrategy.R_FullRaw => "R-FullRaw",
        ManifestStrategy.A_FullGzip => "A-FullGzip",
        ManifestStrategy.B_Shard64 => "B-Shard64",
        ManifestStrategy.C_Shard128 => "C-Shard128",
        ManifestStrategy.D_Shard256 => "D-Shard256",
        ManifestStrategy.E_BaseDelta => "E-BaseDelta",
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, null),
    };

    public static int ShardCount(ManifestStrategy s) => s switch
    {
        ManifestStrategy.B_Shard64 => 64,
        ManifestStrategy.C_Shard128 => 128,
        ManifestStrategy.D_Shard256 => 256,
        _ => 0,
    };

    /// <summary>
    /// Stable cross-platform shard assignment using SHA-256 over canonical lowercase UUID.
    /// Does NOT depend on title, diary date, year, month, or any time attribute
    /// so diary entries and timeless knowledge notes share the exact same layout.
    /// </summary>
    public static int StableShardIndex(string canonicalObjectId, int shardCount)
    {
        if (shardCount <= 0) throw new ArgumentOutOfRangeException(nameof(shardCount));
        Span<byte> utf8 = stackalloc byte[36];
        var normalized = canonicalObjectId.ToLowerInvariant();
        var written = Encoding.ASCII.GetBytes(normalized, utf8);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(utf8[..written], hash);
        var val = BitConverter.ToUInt32(hash[..4]);
        return (int)(val % (uint)shardCount);
    }

    public static byte[] CompressGzip(ReadOnlySpan<byte> raw)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(raw);
        }

        return ms.ToArray();
    }

    public static byte[] DecompressGzipWithLimit(byte[] compressed, int maxDecompressedBytes)
    {
        using var src = new MemoryStream(compressed);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        var buf = new byte[81920];
        long total = 0;
        int read;
        while ((read = gz.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxDecompressedBytes)
            {
                throw new InvalidDataException($"Decompressed manifest exceeds limit {maxDecompressedBytes} bytes.");
            }

            dst.Write(buf, 0, read);
        }

        return dst.ToArray();
    }
}

// --- DTOs ---

internal sealed record ShardedRootIndexDto
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("strategy")] public string Strategy { get; init; } = "";
    [JsonPropertyName("generation")] public int Generation { get; init; } = 1;
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("shardCount")] public int ShardCount { get; init; }
    [JsonPropertyName("totalDescriptors")] public int TotalDescriptors { get; init; }
    [JsonPropertyName("totalTombstones")] public int TotalTombstones { get; init; }
    [JsonPropertyName("shards")] public List<ShardRefDto> Shards { get; init; } = [];
    [JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

internal sealed record ShardRefDto(
    [property: JsonPropertyName("idx")] int ShardIndex,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha")] string Sha256,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("rev")] long ShardRevision,
    [property: JsonPropertyName("cnt")] int DescriptorCount,
    [property: JsonPropertyName("tcnt")] int TombstoneCount);

internal sealed record ManifestShardPayloadDto
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("generation")] public int Generation { get; init; } = 1;
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("idx")] public int ShardIndex { get; init; }
    [JsonPropertyName("rev")] public long ShardRevision { get; init; }
    [JsonPropertyName("descriptors")] public List<GroupedDescriptor> Descriptors { get; init; } = [];
    [JsonPropertyName("tombstones")] public List<SyncTombstoneRecord> Tombstones { get; init; } = [];
}

internal sealed record BaseDeltaRootIndexDto
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("strategy")] public string Strategy { get; init; } = "";
    [JsonPropertyName("generation")] public int Generation { get; init; } = 1;
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("baseRef")] public BaseOrDeltaRefDto? BaseRef { get; init; }
    [JsonPropertyName("deltas")] public List<BaseOrDeltaRefDto> Deltas { get; init; } = [];
    [JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

internal sealed record BaseOrDeltaRefDto(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha")] string Sha256,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("cnt")] int DescriptorCount,
    [property: JsonPropertyName("tcnt")] int TombstoneCount);

internal sealed record DeltaBatchPayloadDto
{
    [JsonPropertyName("schema")] public int Schema { get; init; } = 1;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("generation")] public int Generation { get; init; } = 1;
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonPropertyName("baseSeq")] public long BaseSeq { get; init; }
    [JsonPropertyName("upserts")] public List<GroupedDescriptor> Upserts { get; init; } = [];
    [JsonPropertyName("tombstones")] public List<SyncTombstoneRecord> Tombstones { get; init; } = [];
}

// Persisted disk cache for simulating app restart with durable metadata cache.
internal sealed record PersistedDeviceCacheDto
{
    public string DeviceId { get; init; } = "";
    public Dictionary<string, long> ObservedRevisions { get; init; } = new();
    public Dictionary<string, byte[]> CachedRootBytes { get; init; } = new();
    public Dictionary<string, byte[]> CachedSubObjects { get; init; } = new();
}

// --- CPU / Work Metrics ---

internal sealed record CpuWorkStats
{
    public int DescriptorsSerialized { get; init; }
    public int DescriptorsDeserialized { get; init; }
    public int DescriptorsSorted { get; init; }
    public int DescriptorsHmacComputed { get; init; }
    public bool FullScanOnSerialize { get; init; }
    public bool FullScanOnDeserialize { get; init; }
    public bool FullScanOnSort { get; init; }
    public bool FullScanOnHmac { get; init; }
    public double SerializeAndSignMs { get; init; }
    public double VerifyAndParseMs { get; init; }
    public double CompressMs { get; init; }
    public double DecompressMs { get; init; }
}

internal sealed record ManifestOpMetrics
{
    public required string Strategy { get; init; }
    public required string Scenario { get; init; }
    public required int TotalObjects { get; init; }
    public required int DeviceCount { get; init; }
    public required string CacheState { get; init; }
    public required bool HasChanges { get; init; }
    public required string Role { get; init; } // Writer / Peer / ColdRestore / MultiDeviceTotal
    public int Repetitions { get; init; } = 1;
    public required int TotalRequests { get; init; }
    public int GetCount { get; init; }
    public int PutCount { get; init; }
    public int PropFindCount { get; init; }
    public int FailedRequests { get; init; }
    public long TotalUploadBytes { get; init; }
    public long TotalDownloadBytes { get; init; }
    public long TotalBidirectionalBytes => TotalUploadBytes + TotalDownloadBytes;
    public long RootIndexBytes { get; init; }
    public long ShardOrDeltaBytes { get; init; }
    public long BaseOrFullBytes { get; init; }
    public long ReadBackBytes { get; init; }
    public double P50BidirectionalBytes { get; init; }
    public double P95BidirectionalBytes { get; init; }
    public double P50Requests { get; init; }
    public double P95Requests { get; init; }
    public double P50WallMs { get; init; }
    public double P95WallMs { get; init; }
    public double BudgetWaitMin { get; init; }
    public int OrphanFilesOnServer { get; init; }
    public long OrphanBytesOnServer { get; init; }
    public long ActiveServerBytes { get; init; }
    public double PeakWorkingSetMb { get; init; }
    public CpuWorkStats? Cpu { get; init; }
    public string? Notes { get; init; }
}

// --- Realistic Metadata Dataset Generator ---

internal static class ManifestDatasetGenerator
{
    public const int DefaultSeed = 20261225;

    private static string RandomHex(Random rng, int byteCount)
    {
        Span<byte> buf = stackalloc byte[byteCount];
        rng.NextBytes(buf);
        return Convert.ToHexStringLower(buf);
    }

    private static Guid NextGuid(Random rng)
    {
        Span<byte> b = stackalloc byte[16];
        rng.NextBytes(b);
        return new Guid(b);
    }

    /// <summary>
    /// Pre-generates realistic GroupedDescriptor items with random GUIDs,
    /// incompressible SHA-256 hex hashes, realistic parent/ancestor chains,
    /// pack locations, HLCs, and tombstones. Assigned across the supplied deviceIds.
    /// </summary>
    public static (List<GroupedDescriptor> Descriptors, List<SyncTombstoneRecord> Tombstones) Generate(
        int count,
        IReadOnlyList<string> deviceIds,
        int seed = DefaultSeed,
        double tombstoneRatio = 0.01)
    {
        var rng = new Random(seed);
        var descriptors = new List<GroupedDescriptor>(count);
        var baseHlc = HybridLogicalClock.Next(0, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tombCount = Math.Max(0, (int)(count * tombstoneRatio));

        for (var i = 0; i < count; i++)
        {
            var id = NextGuid(rng);
            var dev = deviceIds[i % deviceIds.Count];
            var semHash = RandomHex(rng, 32);
            var hasParent = (i % 5) != 0;
            var parentHash = hasParent ? RandomHex(rng, 32) : null;
            var ancCount = i % 4;
            List<string>? ancestors = null;
            if (ancCount > 0)
            {
                ancestors = new List<string>(ancCount);
                for (var a = 0; a < ancCount; a++) ancestors.Add(RandomHex(rng, 32));
            }

            var packSha = RandomHex(rng, 12);
            var payloadSha = RandomHex(rng, 32);
            var isInitial = i < 50;
            var grp = isInitial ? "base" : $"d-{id:N}";
            var path = isInitial ? $"packs/base-{packSha[..20]}.pack" : $"deltas/{packSha}.pack";
            var loc = new PackedEntryLocation(path, grp, rng.Next(0, 65536), rng.Next(800, 12000), payloadSha);

            descriptors.Add(new GroupedDescriptor(
                SyncObjectType.Entry,
                id.ToString("D").ToLowerInvariant(),
                semHash,
                parentHash,
                ancestors,
                dev,
                baseHlc + i * 1000L,
                i + 1L,
                (i % 200) == 0,
                loc));
        }

        var tombstones = new List<SyncTombstoneRecord>(tombCount);
        for (var t = 0; t < tombCount; t++)
        {
            tombstones.Add(new SyncTombstoneRecord
            {
                ObjectType = SyncObjectType.Entry,
                ObjectId = NextGuid(rng).ToString("D").ToLowerInvariant(),
                DeletedHlc = baseHlc + (count + t) * 1000L,
                DeviceId = deviceIds[t % deviceIds.Count],
            });
        }

        return (descriptors, tombstones);
    }

    public static GroupedDescriptor CreateEditedVersion(GroupedDescriptor orig, string editorDeviceId, long newSeq, long newHlc, Random rng)
    {
        var newHash = RandomHex(rng, 32);
        var packSha = RandomHex(rng, 12);
        var payloadSha = RandomHex(rng, 32);
        var anc = new List<string> { orig.SemanticHash };
        if (orig.Ancestors is not null) anc.AddRange(orig.Ancestors.Take(3));

        var loc = new PackedEntryLocation(
            $"deltas/{packSha}.pack",
            $"d-{Guid.Parse(orig.ObjectId):N}",
            0,
            rng.Next(800, 12000),
            payloadSha);

        return new GroupedDescriptor(
            SyncObjectType.Entry,
            orig.ObjectId,
            newHash,
            orig.SemanticHash,
            anc,
            editorDeviceId,
            newHlc,
            newSeq,
            orig.Deleted,
            loc);
    }
}
