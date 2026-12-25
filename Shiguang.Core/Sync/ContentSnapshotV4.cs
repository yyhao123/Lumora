using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Sync;

/// <summary>Authoritative winner key used to match disposable V4 snapshots.</summary>
public readonly record struct ContentSnapshotWinnerKey(
    string ObjectType,
    string ObjectId,
    string SemanticHash);

/// <summary>One candidate eligible standalone object for V4 snapshot packing.</summary>
public sealed record ContentSnapshotCandidate(
    string ObjectType,
    string ObjectId,
    string SemanticHash,
    ReadOnlyMemory<byte> Payload);

public sealed record ContentSnapshotChunkRefV4
{
    [JsonPropertyName("bucket")] public int Bucket { get; init; }
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("bytes")] public int Bytes { get; init; }
    [JsonPropertyName("rawBytes")] public int RawBytes { get; init; }
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("itemCount")] public int ItemCount { get; init; }
}

public sealed record ContentSnapshotHeadV4
{
    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = ContentSnapshotV4.HeadFormatName;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = ContentSnapshotV4.SchemaVersion;
    [JsonRequired, JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonRequired, JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonRequired, JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonRequired, JsonPropertyName("snapGeneration")] public int SnapGeneration { get; init; } = 1;
    [JsonRequired, JsonPropertyName("headRevision")] public int HeadRevision { get; init; } = 1;
    [JsonRequired, JsonPropertyName("bucketCount")] public int BucketCount { get; init; } = 1;
    [JsonRequired, JsonPropertyName("packCount")] public int PackCount { get; init; }
    [JsonRequired, JsonPropertyName("coveredCount")] public int CoveredCount { get; init; }
    [JsonRequired, JsonPropertyName("indexChunks")] public List<ContentSnapshotChunkRefV4> IndexChunks { get; init; } = [];
    [JsonRequired, JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

public sealed record ContentSnapshotIndexEntryV4
{
    [JsonRequired, JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonRequired, JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonRequired, JsonPropertyName("h")] public string SemanticHash { get; init; } = "";
    [JsonRequired, JsonPropertyName("pack")] public string PackSha256 { get; init; } = "";
    [JsonRequired, JsonPropertyName("off")] public int Offset { get; init; }
    [JsonRequired, JsonPropertyName("len")] public int Length { get; init; }
    [JsonRequired, JsonPropertyName("sha")] public string PayloadSha256 { get; init; } = "";
    [JsonRequired, JsonPropertyName("packBytes")] public int PackBytes { get; init; }
}

public sealed record ContentSnapshotIndexChunkV4
{
    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = ContentSnapshotV4.IndexFormatName;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = ContentSnapshotV4.SchemaVersion;
    [JsonRequired, JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonRequired, JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonRequired, JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonRequired, JsonPropertyName("snapGeneration")] public int SnapGeneration { get; init; } = 1;
    [JsonRequired, JsonPropertyName("bucket")] public int Bucket { get; init; }
    [JsonRequired, JsonPropertyName("bucketCount")] public int BucketCount { get; init; } = 1;
    [JsonRequired, JsonPropertyName("items")] public List<ContentSnapshotIndexEntryV4> Items { get; init; } = [];
}

/// <summary>
/// Serializable, replayable compaction task progress record for S4-C
/// persistence. Once started at ≥64 eligible small packs, the selected
/// source pack set is frozen and processed at ≤16 packs per round even
/// after the remaining count drops below 64.
/// </summary>
public sealed record ContentSnapshotCompactionStateV4
{
    public const string StatusRunning = "running";
    public const string StatusCompleted = "completed";

    [JsonPropertyName("taskId")] public string TaskId { get; init; } = "";
    [JsonPropertyName("bindingFingerprint")] public string BindingFingerprint { get; init; } = "";
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("status")] public string Status { get; init; } = StatusRunning;
    [JsonPropertyName("frozenSourcePacks")] public List<string> FrozenSourcePacks { get; init; } = [];
    [JsonPropertyName("remainingSourcePacks")] public List<string> RemainingSourcePacks { get; init; } = [];
    [JsonPropertyName("outputPacks")] public List<string> OutputPacks { get; init; } = [];
    [JsonPropertyName("processedRounds")] public int ProcessedRounds { get; init; }
    [JsonPropertyName("startedAtUtc")] public string StartedAtUtc { get; init; } = "";
    [JsonPropertyName("updatedAtUtc")] public string UpdatedAtUtc { get; init; } = "";

    public byte[] ToUtf8Json() =>
        JsonSerializer.SerializeToUtf8Bytes(this, SyncJsonContext.Default.ContentSnapshotCompactionStateV4);

    public static ContentSnapshotCompactionStateV4? TryFromUtf8Json(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > ContentSnapshotV4.MaxHeadBytes)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.ContentSnapshotCompactionStateV4);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Serializable local coverage/head state so a new instance can restore
/// verified snapshot coverage after restart without re-scanning all packs.
/// </summary>
public sealed record ContentSnapshotCoverageStateV4
{
    [JsonPropertyName("bindingFingerprint")] public string BindingFingerprint { get; init; } = "";
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("snapGeneration")] public int SnapGeneration { get; init; }
    [JsonPropertyName("headRevision")] public int HeadRevision { get; init; }
    [JsonPropertyName("headSha256")] public string HeadSha256 { get; init; } = "";
    [JsonPropertyName("bucketCount")] public int BucketCount { get; init; }
    [JsonPropertyName("coveredCount")] public int CoveredCount { get; init; }
    [JsonPropertyName("packCount")] public int PackCount { get; init; }

    public byte[] ToUtf8Json() =>
        JsonSerializer.SerializeToUtf8Bytes(this, SyncJsonContext.Default.ContentSnapshotCoverageStateV4);

    public static ContentSnapshotCoverageStateV4? TryFromUtf8Json(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > ContentSnapshotV4.MaxHeadBytes)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.ContentSnapshotCoverageStateV4);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Narrow persistence boundary for V4 snapshot coverage and compaction
/// progress (implemented by SQLite in S4-C; in-memory or file-backed in tests).
/// </summary>
public interface IContentSnapshotV4StateStore
{
    ContentSnapshotCoverageStateV4? LoadCoverage(string libraryId, string deviceId);
    void SaveCoverage(ContentSnapshotCoverageStateV4 state);
    ContentSnapshotCompactionStateV4? LoadCompaction(string libraryId, string deviceId);
    void SaveCompaction(ContentSnapshotCompactionStateV4 state);
    void ClearCompaction(string libraryId, string deviceId);
}

public sealed class InMemoryContentSnapshotV4StateStore : IContentSnapshotV4StateStore
{
    private readonly Dictionary<(string, string), ContentSnapshotCoverageStateV4> _coverage = [];
    private readonly Dictionary<(string, string), ContentSnapshotCompactionStateV4> _compaction = [];

    public ContentSnapshotCoverageStateV4? LoadCoverage(string libraryId, string deviceId) =>
        _coverage.TryGetValue((libraryId, deviceId), out var s) ? s : null;

    public void SaveCoverage(ContentSnapshotCoverageStateV4 state) =>
        _coverage[(state.LibraryId, state.DeviceId)] = state;

    public ContentSnapshotCompactionStateV4? LoadCompaction(string libraryId, string deviceId) =>
        _compaction.TryGetValue((libraryId, deviceId), out var s) ? s : null;

    public void SaveCompaction(ContentSnapshotCompactionStateV4 state) =>
        _compaction[(state.LibraryId, state.DeviceId)] = state;

    public void ClearCompaction(string libraryId, string deviceId) =>
        _compaction.Remove((libraryId, deviceId));
}

public sealed record ContentSnapshotPolicyV4
{
    public static ContentSnapshotPolicyV4 Default { get; } = new();

    public int ProbeMinPulls { get; init; } = ContentSnapshotV4.DefaultProbeMinPulls;
    public int DeltaThreshold { get; init; } = ContentSnapshotV4.DefaultDeltaThreshold;
    public int TargetPackBytes { get; init; } = ContentPackV4Format.TargetPackBytes;
    public int MaxPackBytes { get; init; } = ContentPackV4Format.MaxPackBytes;
    public int MaxEntriesPerPack { get; init; } = ContentPackV4Format.MaxEntriesPerPack;
    public int SmallPackCeilingBytes { get; init; } = ContentSnapshotV4.DefaultSmallPackCeilingBytes;
    public int CompactionTriggerPacks { get; init; } = ContentSnapshotV4.DefaultCompactionTriggerPacks;
    public int CompactionMaxInputPacksPerRound { get; init; } = ContentSnapshotV4.DefaultCompactionMaxInputPacksPerRound;
    public int MaxIndexChunkCompressedBytes { get; init; } = ContentSnapshotV4.MaxIndexChunkCompressedBytes;
    public int MaxIndexChunkRawBytes { get; init; } = ContentSnapshotV4.MaxIndexChunkRawBytes;
    public int MaxRebucketAttempts { get; init; } = 8;
}

public sealed record ContentSnapshotPublishResultV4(
    bool Published,
    ContentSnapshotHeadV4? Head,
    string? HeadSha256,
    int NewPacksUploaded,
    int NewChunksUploaded,
    int OversizedSkipped,
    string? Diagnostic = null);

public sealed record ContentSnapshotLoadResultV4(
    bool Probed,
    Dictionary<ContentSnapshotWinnerKey, byte[]> Hits,
    int HeadsRead,
    int ChunksRead,
    int PacksDownloaded,
    int DeduplicatedPackSkips,
    int FallbackItems);

public sealed record ContentSnapshotCompactionRoundResultV4(
    bool Executed,
    bool TaskCompleted,
    int InputPacksProcessed,
    int OutputPacksCreated,
    int RemainingSourcePacks,
    ContentSnapshotCompactionStateV4? State,
    ContentSnapshotHeadV4? Head,
    string? Diagnostic = null);

/// <summary>
/// Deterministic bucket router, strict JSON/GZip codec and validator
/// for V4 layered cumulative recovery snapshots.
/// </summary>
public static class ContentSnapshotV4
{
    public const string HeadFormatName = "shiguang-content-snap-head";
    public const string IndexFormatName = "shiguang-content-snap-index";
    public const int SchemaVersion = 4;
    public const string HeadHmacLabel = "shiguang/diary-sync/v4/snap-head";

    public const int MaxHeadBytes = 1 * 1024 * 1024;
    public const int MaxIndexChunkCompressedBytes = 4 * 1024 * 1024;
    public const int MaxIndexChunkRawBytes = 32 * 1024 * 1024;
    public const int MaxBucketCount = 4096;

    public const int DefaultProbeMinPulls = 16;
    public const int DefaultDeltaThreshold = 128;
    public const int DefaultSmallPackCeilingBytes = 2 * 1024 * 1024;
    public const int DefaultCompactionTriggerPacks = 64;
    public const int DefaultCompactionMaxInputPacksPerRound = 16;

    /// <summary>
    /// Deterministic bucket routing rule (§7.2):
    /// <c>uint32_be(SHA256(UTF8(objectType + "|" + objectId))[0..4]) % bucketCount</c>.
    /// </summary>
    public static int ComputeBucket(string objectType, string objectId, int bucketCount)
    {
        if (!ContentPackV4Paths.IsSupportedBodyType(objectType))
        {
            throw new ArgumentException("ObjectType must be 'entry' or 'template'.", nameof(objectType));
        }

        if (!ContentPackV4Paths.IsCanonicalGuid(objectId))
        {
            throw new ArgumentException("ObjectId must be a lowercase UUID in 'D' format.", nameof(objectId));
        }

        if (!IsValidBucketCount(bucketCount))
        {
            throw new ArgumentOutOfRangeException(
                nameof(bucketCount), "bucketCount must be a positive power of 2 up to MaxBucketCount.");
        }

        var keyBytes = Encoding.UTF8.GetBytes($"{objectType}|{objectId}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(keyBytes, hash);
        var value = BinaryPrimitives.ReadUInt32BigEndian(hash[..4]);
        return (int)(value % (uint)bucketCount);
    }

    public static bool IsValidBucketCount(int bucketCount) =>
        bucketCount >= 1
        && bucketCount <= MaxBucketCount
        && (bucketCount & (bucketCount - 1)) == 0;

    public static byte[] CanonicalHeadBytes(ContentSnapshotHeadV4 head)
    {
        var canonical = head with
        {
            Hmac = "",
            IndexChunks = head.IndexChunks
                .OrderBy(c => c.Bucket)
                .ToList(),
        };
        return JsonSerializer.SerializeToUtf8Bytes(
            canonical, SyncJsonContext.Default.ContentSnapshotHeadV4);
    }

    public static byte[] SerializeHead(ContentSnapshotHeadV4 head) =>
        JsonSerializer.SerializeToUtf8Bytes(head, SyncJsonContext.Default.ContentSnapshotHeadV4);

    public static ContentSnapshotHeadV4? TryDeserializeHeadStrict(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxHeadBytes || HasDuplicateJsonKeys(bytes))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.ContentSnapshotHeadV4);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool IsHeadWellFormed(
        ContentSnapshotHeadV4? head,
        string expectedLibraryId,
        string expectedKeyFingerprint,
        string expectedDeviceId)
    {
        if (head is null || head.IndexChunks is null
            || !string.Equals(head.Format, HeadFormatName, StringComparison.Ordinal)
            || head.SchemaVersion != SchemaVersion
            || !ContentPackV4Paths.IsCanonicalGuid(head.LibraryId)
            || !ContentPackV4Paths.IsCanonicalGuid(head.DeviceId)
            || !string.Equals(head.LibraryId, expectedLibraryId, StringComparison.Ordinal)
            || !string.Equals(head.DeviceId, expectedDeviceId, StringComparison.Ordinal)
            || head.KeyFingerprint is not { Length: 22 }
            || !string.Equals(head.KeyFingerprint, expectedKeyFingerprint, StringComparison.Ordinal)
            || head.Hmac is not { Length: 43 }
            || !ContentPackV4Paths.IsSemanticHash(head.Hmac)
            || head.SnapGeneration < 1
            || head.HeadRevision < 1
            || !IsValidBucketCount(head.BucketCount)
            || head.PackCount < 0
            || head.CoveredCount < 0
            || head.IndexChunks.Count > head.BucketCount)
        {
            return false;
        }

        var seenBuckets = new HashSet<int>();
        long totalItems = 0;
        foreach (var chunk in head.IndexChunks)
        {
            if (chunk is null
                || chunk.Bucket < 0 || chunk.Bucket >= head.BucketCount
                || !seenBuckets.Add(chunk.Bucket)
                || chunk.Bytes <= 0 || chunk.Bytes > MaxIndexChunkCompressedBytes
                || chunk.RawBytes <= 0 || chunk.RawBytes > MaxIndexChunkRawBytes
                || chunk.ItemCount <= 0
                || !ContentPackV4Paths.IsLowerHex64(chunk.Sha256)
                || !ContentPackV4Paths.IsValidSnapIndexPath(chunk.Path, out var pathSha)
                || !string.Equals(pathSha, chunk.Sha256, StringComparison.Ordinal))
            {
                return false;
            }

            totalItems += chunk.ItemCount;
        }

        return totalItems == head.CoveredCount;
    }

    public static (byte[] CompressedBytes, int RawBytes, string Sha256) EncodeIndexChunk(
        ContentSnapshotIndexChunkV4 chunk,
        int maxCompressedBytes = MaxIndexChunkCompressedBytes,
        int maxRawBytes = MaxIndexChunkRawBytes)
    {
        var effectiveMaxCompressed = Math.Clamp(maxCompressedBytes, 1, MaxIndexChunkCompressedBytes);
        var effectiveMaxRaw = Math.Clamp(maxRawBytes, 1, MaxIndexChunkRawBytes);
        var sorted = chunk with
        {
            Items = chunk.Items
                .OrderBy(i => i.ObjectType, StringComparer.Ordinal)
                .ThenBy(i => i.ObjectId, StringComparer.Ordinal)
                .ToList(),
        };
        var rawBytes = JsonSerializer.SerializeToUtf8Bytes(
            sorted, SyncJsonContext.Default.ContentSnapshotIndexChunkV4);
        if (rawBytes.Length > effectiveMaxRaw)
        {
            throw new ContentPackException(
                ContentPackErrorKind.SizeLimitExceeded,
                $"Snapshot index chunk raw size {rawBytes.Length} exceeds {effectiveMaxRaw} bytes.");
        }

        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(rawBytes);
        }

        var compressed = ms.ToArray();
        if (compressed.Length > effectiveMaxCompressed)
        {
            throw new ContentPackException(
                ContentPackErrorKind.SizeLimitExceeded,
                $"Snapshot index chunk compressed size {compressed.Length} exceeds {effectiveMaxCompressed} bytes.");
        }

        return (compressed, rawBytes.Length, SyncKeyDerivation.Sha256Hex(compressed));
    }

    public static ContentSnapshotIndexChunkV4? TryDecodeIndexChunkStrict(
        ReadOnlySpan<byte> compressedBytes,
        ContentSnapshotChunkRefV4 chunkRef,
        ContentSnapshotHeadV4 ownerHead)
    {
        if (compressedBytes.Length == 0
            || compressedBytes.Length > MaxIndexChunkCompressedBytes
            || compressedBytes.Length != chunkRef.Bytes
            || !string.Equals(SyncKeyDerivation.Sha256Hex(compressedBytes), chunkRef.Sha256, StringComparison.Ordinal))
        {
            return null;
        }

        byte[] rawBytes;
        if (!TryDecompressGZipBounded(compressedBytes, MaxIndexChunkRawBytes, out rawBytes)
            || rawBytes.Length != chunkRef.RawBytes
            || HasDuplicateJsonKeys(rawBytes))
        {
            return null;
        }

        ContentSnapshotIndexChunkV4? chunk;
        try
        {
            chunk = JsonSerializer.Deserialize(rawBytes, SyncJsonContext.Default.ContentSnapshotIndexChunkV4);
        }
        catch (JsonException)
        {
            return null;
        }

        if (chunk is null || chunk.Items is null
            || !string.Equals(chunk.Format, IndexFormatName, StringComparison.Ordinal)
            || chunk.SchemaVersion != SchemaVersion
            || !string.Equals(chunk.LibraryId, ownerHead.LibraryId, StringComparison.Ordinal)
            || !string.Equals(chunk.DeviceId, ownerHead.DeviceId, StringComparison.Ordinal)
            || !string.Equals(chunk.KeyFingerprint, ownerHead.KeyFingerprint, StringComparison.Ordinal)
            || chunk.SnapGeneration != ownerHead.SnapGeneration
            || chunk.Bucket != chunkRef.Bucket
            || chunk.BucketCount != ownerHead.BucketCount
            || chunk.Items.Count != chunkRef.ItemCount)
        {
            return null;
        }

        var seenKeys = new HashSet<(string, string)>();
        var seenOffsets = new HashSet<(string, int)>();
        foreach (var item in chunk.Items)
        {
            if (item is null
                || !ContentPackV4Paths.IsSupportedBodyType(item.ObjectType)
                || !ContentPackV4Paths.IsCanonicalGuid(item.ObjectId)
                || !ContentPackV4Paths.IsSemanticHash(item.SemanticHash)
                || !ContentPackV4Paths.IsLowerHex64(item.PackSha256)
                || !ContentPackV4Paths.IsLowerHex64(item.PayloadSha256)
                || item.Offset < ContentPackV4Format.MinFirstEntryPayloadOffset
                || item.Length <= 0
                || item.PackBytes <= 0
                || item.PackBytes > ContentPackV4Format.MaxPackBytes
                || (long)item.Offset + item.Length + ContentPackV4Format.PayloadTrailerBytes > item.PackBytes
                || ComputeBucket(item.ObjectType, item.ObjectId, chunk.BucketCount) != chunk.Bucket
                || !seenKeys.Add((item.ObjectType, item.ObjectId))
                || !seenOffsets.Add((item.PackSha256, item.Offset)))
            {
                return null;
            }
        }

        return chunk;
    }

    public static bool TryDecompressGZipBounded(
        ReadOnlySpan<byte> compressed,
        int maxRawBytes,
        out byte[] rawBytes)
    {
        rawBytes = [];
        try
        {
            using var input = new MemoryStream(compressed.ToArray());
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxRawBytes)
                {
                    return false;
                }

                output.Write(buffer, 0, read);
            }

            rawBytes = output.ToArray();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Rejects duplicate property names at any nesting depth so forged
    /// JSON payloads cannot exploit last-write-wins parsing.
    /// </summary>
    public static bool HasDuplicateJsonKeys(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
            {
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            var stack = new Stack<HashSet<string>>();
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        stack.Push(new HashSet<string>(StringComparer.Ordinal));
                        break;
                    case JsonTokenType.EndObject:
                        if (stack.Count > 0) stack.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        var name = reader.GetString() ?? "";
                        if (stack.Count > 0 && !stack.Peek().Add(name))
                        {
                            return true;
                        }

                        break;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }
}

public enum SnapshotHeadState
{
    Uninitialized,
    ConfirmedNotFound,
    Verified,
    CorruptOrIncomplete,
    ReadFailed,
}

/// <summary>
/// Production V4 layered cumulative recovery snapshot store.
/// Manages deterministic bucketed indexes, strict publish ordering
/// (packs → index chunks → head), automatic pre-publish remote
/// reconciliation, restart coverage recovery, multi-device deduplicated
/// reads with per-object fallback, and crash-recoverable cross-round
/// compaction of small packs (&lt; 2 MiB).
/// <para>
/// Concurrency note: local maintenance calls on the same instance are
/// serialized via an internal lock. WebDAV without conditional writes
/// cannot provide cross-device locks; callers should serialize maintenance
/// per binding/device, and this store also performs a stale-predecessor
/// check before publishing a head.
/// </para>
/// </summary>
public sealed class ContentSnapshotV4Store
{
    private const string BinaryContentType = "application/octet-stream";
    private const string JsonContentType = "application/json";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ContextLocks =
        new(StringComparer.Ordinal);

    private readonly IWebDavClient _client;
    private readonly IDiaryEncryptionSession _session;
    private readonly string _libraryId;
    private readonly string _deviceId;
    private readonly IContentSnapshotV4StateStore _stateStore;
    private readonly ContentSnapshotPolicyV4 _policy;

    private SnapshotHeadState _headState = SnapshotHeadState.Uninitialized;
    private ContentSnapshotHeadV4? _verifiedOwnHead;
    private string? _verifiedOwnHeadSha256;
    private Dictionary<(string, string), ContentSnapshotIndexEntryV4> _ownEntries = [];

    private SemaphoreSlim AcquireContextLock()
    {
        var key = $"{_client.ServerBindingFingerprint}|{_libraryId}|{_deviceId}|{_session.SyncKeyFingerprint}";
        return ContextLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
    }

    public ContentSnapshotV4Store(
        IWebDavClient client,
        IDiaryEncryptionSession session,
        string libraryId,
        string deviceId,
        IContentSnapshotV4StateStore? stateStore = null,
        ContentSnapshotPolicyV4? policy = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        if (!ContentPackV4Paths.IsCanonicalGuid(libraryId))
        {
            throw new ArgumentException("libraryId must be a lowercase UUID.", nameof(libraryId));
        }

        if (!ContentPackV4Paths.IsCanonicalGuid(deviceId))
        {
            throw new ArgumentException("deviceId must be a lowercase UUID.", nameof(deviceId));
        }

        _libraryId = libraryId;
        _deviceId = deviceId;
        _stateStore = stateStore ?? new InMemoryContentSnapshotV4StateStore();
        _policy = policy ?? ContentSnapshotPolicyV4.Default;
    }

    public SnapshotHeadState HeadState => _headState;
    public ContentSnapshotHeadV4? VerifiedOwnHead => _verifiedOwnHead;
    public int CoveredItemCount => _ownEntries.Count;

    public bool IsCovered(string objectType, string objectId, string semanticHash) =>
        _ownEntries.TryGetValue((objectType, objectId), out var entry)
        && string.Equals(entry.SemanticHash, semanticHash, StringComparison.Ordinal);

    /// <summary>
    /// Recovers this device's verified snapshot head and coverage map
    /// after restart. Distinguishes not-found, verified, corrupt, and
    /// read-failed states; never treats transient errors as an empty library.
    /// </summary>
    public async Task<bool> ReconcileOwnHeadAsync(CancellationToken cancellationToken = default)
    {
        var gate = AcquireContextLock();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReconcileOwnHeadInternalAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> ReconcileOwnHeadInternalAsync(CancellationToken cancellationToken)
    {
        EnsureUnlocked();
        var (trustedRev, trustedSha) = GetTrustedHistoryBaseline();
        var headPath = ContentPackV4Paths.SnapHeadPath(_deviceId);
        WebDavGetResult got;
        try
        {
            got = await _client.GetBoundedAsync(
                headPath, ContentSnapshotV4.MaxHeadBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            if (trustedRev >= 1)
            {
                // Preserve trusted history when remote unexpectedly returns 404.
                _headState = SnapshotHeadState.CorruptOrIncomplete;
                return false;
            }

            ResetOwnState(SnapshotHeadState.ConfirmedNotFound);
            return false;
        }
        catch (WebDavSizeLimitException)
        {
            _headState = SnapshotHeadState.CorruptOrIncomplete;
            return false;
        }
        catch (WebDavSyncException)
        {
            _headState = SnapshotHeadState.ReadFailed;
            throw;
        }

        var head = VerifyHeadBytes(got.Content, _deviceId);
        if (head is null)
        {
            _headState = SnapshotHeadState.CorruptOrIncomplete;
            return false;
        }

        var headSha = SyncKeyDerivation.Sha256Hex(got.Content);

        // Enforce monotonic revision & fork protection against trusted local history BEFORE installing.
        if (trustedRev >= 1)
        {
            if (head.HeadRevision < trustedRev)
            {
                _headState = SnapshotHeadState.CorruptOrIncomplete;
                return false;
            }

            if (head.HeadRevision == trustedRev
                && !string.Equals(headSha, trustedSha, StringComparison.Ordinal))
            {
                _headState = SnapshotHeadState.CorruptOrIncomplete;
                return false;
            }
        }

        var loadedEntries = new Dictionary<(string, string), ContentSnapshotIndexEntryV4>(head.CoveredCount);
        foreach (var chunkRef in head.IndexChunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WebDavGetResult chunkGot;
            try
            {
                chunkGot = await _client.GetBoundedAsync(
                    chunkRef.Path, ContentSnapshotV4.MaxIndexChunkCompressedBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                _headState = SnapshotHeadState.CorruptOrIncomplete;
                return false;
            }
            catch (WebDavSizeLimitException)
            {
                _headState = SnapshotHeadState.CorruptOrIncomplete;
                return false;
            }
            catch (WebDavSyncException)
            {
                _headState = SnapshotHeadState.ReadFailed;
                throw;
            }

            var chunk = ContentSnapshotV4.TryDecodeIndexChunkStrict(chunkGot.Content, chunkRef, head);
            if (chunk is null)
            {
                _headState = SnapshotHeadState.CorruptOrIncomplete;
                return false;
            }

            foreach (var item in chunk.Items)
            {
                if (!loadedEntries.TryAdd((item.ObjectType, item.ObjectId), item))
                {
                    _headState = SnapshotHeadState.CorruptOrIncomplete;
                    return false;
                }
            }
        }

        EnsureUnlocked();
        cancellationToken.ThrowIfCancellationRequested();
        _verifiedOwnHead = head;
        _verifiedOwnHeadSha256 = headSha;
        _ownEntries = loadedEntries;
        _headState = SnapshotHeadState.Verified;
        SaveCoverageState(head, headSha);
        return true;
    }

    private (int HeadRevision, string? HeadSha256) GetTrustedHistoryBaseline()
    {
        var persisted = LoadTrustedCoverage();
        var memRev = _verifiedOwnHead?.HeadRevision ?? 0;
        var memSha = _verifiedOwnHeadSha256;
        var diskRev = persisted?.HeadRevision ?? 0;
        var diskSha = persisted?.HeadSha256;

        return memRev >= diskRev ? (memRev, memSha) : (diskRev, diskSha);
    }

    /// <summary>
    /// Publishes an incremental cumulative snapshot when uncovered
    /// eligible standalone versions reach <c>policy.DeltaThreshold</c> (default 128),
    /// or when <paramref name="winnersAreComplete"/> is true and historical entries
    /// were invalidated. Automatically reconciles remote head state first if
    /// uninitialized so a new instance can never overwrite historical snapshots.
    /// </summary>
    public async Task<ContentSnapshotPublishResultV4> PublishSnapshotAsync(
        IReadOnlyList<ContentSnapshotCandidate> eligibleCandidates,
        IReadOnlySet<ContentSnapshotWinnerKey> authoritativeWinners,
        bool forceEvenBelowThreshold = false,
        CancellationToken cancellationToken = default,
        bool winnersAreComplete = true)
    {
        var gate = AcquireContextLock();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await PublishSnapshotInternalAsync(
                eligibleCandidates, authoritativeWinners, forceEvenBelowThreshold, winnersAreComplete, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ContentSnapshotPublishResultV4> PublishSnapshotInternalAsync(
        IReadOnlyList<ContentSnapshotCandidate> eligibleCandidates,
        IReadOnlySet<ContentSnapshotWinnerKey> authoritativeWinners,
        bool forceEvenBelowThreshold,
        bool winnersAreComplete,
        CancellationToken cancellationToken)
    {
        EnsureUnlocked();
        ArgumentNullException.ThrowIfNull(eligibleCandidates);
        ArgumentNullException.ThrowIfNull(authoritativeWinners);

        // Automatically reconcile remote head on first use of a new instance.
        if (_headState is SnapshotHeadState.Uninitialized or SnapshotHeadState.ReadFailed)
        {
            await ReconcileOwnHeadInternalAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_headState == SnapshotHeadState.CorruptOrIncomplete)
        {
            return new ContentSnapshotPublishResultV4(
                false, _verifiedOwnHead, _verifiedOwnHeadSha256, 0, 0, 0,
                "Remote snapshot head or index is corrupt/incomplete; refusing to overwrite automatically.");
        }

        // Guard against resetting revision to 1 when trusted local coverage history exists.
        if (_headState == SnapshotHeadState.ConfirmedNotFound)
        {
            var localHistory = LoadTrustedCoverage();
            if (localHistory is not null && localHistory.HeadRevision >= 1)
            {
                return new ContentSnapshotPublishResultV4(
                    false, _verifiedOwnHead, _verifiedOwnHeadSha256, 0, 0, 0,
                    "Remote snapshot head returned 404 despite existing local coverage history; refusing to reset revision.");
            }
        }

        // Keep historical entries that still match authoritativeWinners (or all if partial set).
        var mergedEntries = new Dictionary<(string, string), ContentSnapshotIndexEntryV4>();
        var invalidatedCount = 0;
        foreach (var (key, existing) in _ownEntries)
        {
            var winnerKey = new ContentSnapshotWinnerKey(existing.ObjectType, existing.ObjectId, existing.SemanticHash);
            if (!winnersAreComplete || authoritativeWinners.Contains(winnerKey))
            {
                mergedEntries[key] = existing;
            }
            else
            {
                invalidatedCount++;
            }
        }

        var uncovered = new List<ContentSnapshotCandidate>();
        var oversizedSkipped = 0;
        foreach (var candidate in eligibleCandidates)
        {
            if (!ContentPackV4Paths.IsSupportedBodyType(candidate.ObjectType)
                || !ContentPackV4Paths.IsCanonicalGuid(candidate.ObjectId)
                || !ContentPackV4Paths.IsSemanticHash(candidate.SemanticHash)
                || candidate.Payload.IsEmpty)
            {
                continue;
            }

            var winnerKey = new ContentSnapshotWinnerKey(candidate.ObjectType, candidate.ObjectId, candidate.SemanticHash);
            if (!authoritativeWinners.Contains(winnerKey))
            {
                continue;
            }

            if (mergedEntries.TryGetValue((candidate.ObjectType, candidate.ObjectId), out var covered)
                && string.Equals(covered.SemanticHash, candidate.SemanticHash, StringComparison.Ordinal))
            {
                continue;
            }

            var frameBytes = ContentPackV4Format.ComputeFrameBytes(
                candidate.ObjectType, candidate.ObjectId, candidate.SemanticHash, candidate.Payload.Length);
            if (ContentPackV4Format.HeaderBytes + frameBytes > _policy.MaxPackBytes)
            {
                // Valid oversized entry stays on the authoritative fallback path.
                oversizedSkipped++;
                continue;
            }

            uncovered.Add(candidate);
        }

        var shouldPublishNew = forceEvenBelowThreshold
            ? uncovered.Count > 0
            : uncovered.Count >= _policy.DeltaThreshold;
        var shouldRepublishInvalidation = invalidatedCount > 0 && _verifiedOwnHead is not null;

        if (!shouldPublishNew && !shouldRepublishInvalidation)
        {
            return new ContentSnapshotPublishResultV4(
                false, _verifiedOwnHead, _verifiedOwnHeadSha256, 0, 0, oversizedSkipped,
                "Below snapshot delta threshold.");
        }

        var ensuredDirs = new HashSet<string>(StringComparer.Ordinal);
        await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, ContentPackV4Paths.BootstrapPacksDirectory, ensuredDirs, cancellationToken)
            .ConfigureAwait(false);
        await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, ContentPackV4Paths.BootstrapIndexesDirectory, ensuredDirs, cancellationToken)
            .ConfigureAwait(false);
        await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, ContentPackV4Paths.BootstrapHeadsDirectory, ensuredDirs, cancellationToken)
            .ConfigureAwait(false);

        // 1. Build, upload and read-back verify new SGSNAP01 packs (only when publishing new items).
        var newPacksUploaded = 0;
        if (shouldPublishNew && uncovered.Count > 0)
        {
            uncovered.Sort(static (a, b) =>
            {
                var c = string.CompareOrdinal(a.ObjectType, b.ObjectType);
                return c != 0 ? c : string.CompareOrdinal(a.ObjectId, b.ObjectId);
            });

            var packBatches = SplitCandidatesIntoPacks(uncovered, _policy.TargetPackBytes, _policy.MaxPackBytes, _policy.MaxEntriesPerPack);
            foreach (var batch in packBatches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var built = ContentPackV4Format.BuildSnapshotPack(batch);
                var packPath = ContentPackV4Paths.SnapPackPath(built.PackSha256);
                await UploadImmutableWithReadBackAsync(
                    packPath, built.PackBytes, built.PackSha256, ContentPackV4Format.MaxPackBytes,
                    isSnapshotPack: true, cancellationToken).ConfigureAwait(false);
                newPacksUploaded++;

                foreach (var span in built.Entries)
                {
                    mergedEntries[(span.ObjectType, span.ObjectId)] = new ContentSnapshotIndexEntryV4
                    {
                        ObjectType = span.ObjectType,
                        ObjectId = span.ObjectId,
                        SemanticHash = span.SemanticHash,
                        PackSha256 = built.PackSha256,
                        Offset = span.PayloadOffset,
                        Length = span.PayloadLength,
                        PayloadSha256 = span.PayloadSha256,
                        PackBytes = built.PackBytes.Length,
                    };
                }
            }
        }

        // 2. Compute true symmetric diff of touched buckets against previous head entries.
        var previousHead = _verifiedOwnHead;
        var bucketCount = previousHead?.BucketCount ?? 1;
        var touchedBuckets = ComputeTouchedBuckets(_ownEntries, mergedEntries, bucketCount);

        // 3. Build, upload and read-back verify index chunks (reusing unchanged chunks), then head.
        var publishOutcome = await PublishIndexAndHeadAsync(
            mergedEntries,
            touchedBuckets,
            previousHead: previousHead,
            previousHeadSha256: _verifiedOwnHeadSha256,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new ContentSnapshotPublishResultV4(
            true,
            publishOutcome.Head,
            publishOutcome.HeadSha256,
            newPacksUploaded,
            publishOutcome.NewChunksUploaded,
            oversizedSkipped);
    }

    /// <summary>
    /// Reads candidate objects from multi-device snapshots using deterministic
    /// bucketed index lookup. Skips probing when fewer than
    /// <c>policy.ProbeMinPulls</c> (default 16) objects are needed.
    /// Deduplicates packs across devices and falls back only affected items
    /// on missing/corrupt indexes or packs. Auth/rate-limit/cancel abort immediately.
    /// </summary>
    public async Task<ContentSnapshotLoadResultV4> TryLoadObjectsAsync(
        IReadOnlyList<ContentSnapshotWinnerKey> needed,
        int maxDeviceHeads = 16,
        CancellationToken cancellationToken = default)
    {
        EnsureUnlocked();
        var hits = new Dictionary<ContentSnapshotWinnerKey, byte[]>();
        if (needed is null || needed.Count < _policy.ProbeMinPulls)
        {
            return new ContentSnapshotLoadResultV4(false, hits, 0, 0, 0, 0, needed?.Count ?? 0);
        }

        IReadOnlyList<WebDavResourceEntry> headFiles;
        try
        {
            headFiles = await _client.ListAsync(
                ContentPackV4Paths.BootstrapHeadsDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return new ContentSnapshotLoadResultV4(true, hits, 0, 0, 0, 0, needed.Count);
        }

        var neededSet = new HashSet<ContentSnapshotWinnerKey>(needed);
        var pendingByKey = new HashSet<ContentSnapshotWinnerKey>(needed);
        var candidateEntriesByPack = new Dictionary<string, List<(ContentSnapshotWinnerKey Key, ContentSnapshotIndexEntryV4 Entry)>>(StringComparer.Ordinal);
        var downloadedPacks = new HashSet<string>(StringComparer.Ordinal);
        var headsRead = 0;
        var chunksRead = 0;
        var dedupSkips = 0;

        foreach (var file in headFiles
                     .Where(f => !f.IsCollection && f.Name.EndsWith(".json", StringComparison.Ordinal))
                     .OrderBy(f => f.Name, StringComparer.Ordinal)
                     .Take(Math.Max(1, maxDeviceHeads)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pendingByKey.Count == 0)
            {
                break;
            }

            var devId = file.Name[..^5];
            if (!ContentPackV4Paths.IsCanonicalGuid(devId))
            {
                continue;
            }

            headsRead++;
            WebDavGetResult headGot;
            try
            {
                headGot = await _client.GetBoundedAsync(
                    ContentPackV4Paths.SnapHeadPath(devId), ContentSnapshotV4.MaxHeadBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                continue;
            }
            catch (WebDavSizeLimitException)
            {
                continue;
            }

            var head = VerifyHeadBytes(headGot.Content, devId);
            if (head is null)
            {
                continue;
            }

            // Compute only the buckets needed by remaining unhit objects.
            var neededBuckets = new HashSet<int>();
            foreach (var key in pendingByKey)
            {
                if (!ContentPackV4Paths.IsSupportedBodyType(key.ObjectType)
                    || !ContentPackV4Paths.IsCanonicalGuid(key.ObjectId))
                {
                    continue;
                }

                neededBuckets.Add(ContentSnapshotV4.ComputeBucket(key.ObjectType, key.ObjectId, head.BucketCount));
            }

            foreach (var chunkRef in head.IndexChunks.Where(c => neededBuckets.Contains(c.Bucket)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                chunksRead++;
                WebDavGetResult chunkGot;
                try
                {
                    chunkGot = await _client.GetBoundedAsync(
                        chunkRef.Path, ContentSnapshotV4.MaxIndexChunkCompressedBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    continue;
                }
                catch (WebDavSizeLimitException)
                {
                    continue;
                }

                var chunk = ContentSnapshotV4.TryDecodeIndexChunkStrict(chunkGot.Content, chunkRef, head);
                if (chunk is null)
                {
                    continue;
                }

                foreach (var item in chunk.Items)
                {
                    var key = new ContentSnapshotWinnerKey(item.ObjectType, item.ObjectId, item.SemanticHash);
                    if (!neededSet.Contains(key) || !pendingByKey.Contains(key))
                    {
                        continue;
                    }

                    if (!candidateEntriesByPack.TryGetValue(item.PackSha256, out var list))
                    {
                        list = [];
                        candidateEntriesByPack[item.PackSha256] = list;
                    }

                    if (list.Any(x => x.Key == key))
                    {
                        dedupSkips++;
                        continue;
                    }

                    list.Add((key, item));
                }
            }
        }

        // Download each unique snapshot pack at most once.
        foreach (var (packSha, items) in candidateEntriesByPack)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!downloadedPacks.Add(packSha))
            {
                dedupSkips += items.Count;
                continue;
            }

            var stillNeeded = items.Where(x => pendingByKey.Contains(x.Key)).ToList();
            if (stillNeeded.Count == 0)
            {
                continue;
            }

            WebDavGetResult packGot;
            try
            {
                packGot = await _client.GetBoundedAsync(
                    ContentPackV4Paths.SnapPackPath(packSha), ContentPackV4Format.MaxPackBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                continue;
            }
            catch (WebDavSizeLimitException)
            {
                continue;
            }

            if (!string.Equals(SyncKeyDerivation.Sha256Hex(packGot.Content), packSha, StringComparison.Ordinal)
                || !ContentPackV4Format.TryParseSnapshotPack(packGot.Content, out var parsedEntries, out _))
            {
                continue;
            }

            var entryIndex = new Dictionary<(int, int), ContentPackEntrySpan>(parsedEntries.Count);
            foreach (var e in parsedEntries)
            {
                entryIndex[(e.PayloadOffset, e.PayloadLength)] = e;
            }

            foreach (var (key, entry) in stillNeeded)
            {
                if (entryIndex.TryGetValue((entry.Offset, entry.Length), out var span)
                    && string.Equals(span.ObjectType, entry.ObjectType, StringComparison.Ordinal)
                    && string.Equals(span.ObjectId, entry.ObjectId, StringComparison.Ordinal)
                    && string.Equals(span.SemanticHash, entry.SemanticHash, StringComparison.Ordinal)
                    && string.Equals(span.PayloadSha256, entry.PayloadSha256, StringComparison.Ordinal))
                {
                    hits[key] = packGot.Content.AsSpan(span.PayloadOffset, span.PayloadLength).ToArray();
                    pendingByKey.Remove(key);
                }
            }
        }

        return new ContentSnapshotLoadResultV4(
            true,
            hits,
            headsRead,
            chunksRead,
            downloadedPacks.Count,
            dedupSkips,
            needed.Count - hits.Count);
    }

    /// <summary>
    /// Executes at most one compaction round (≤16 input packs) for this
    /// device's own snapshot. Only packs strictly smaller than 2 MiB are
    /// eligible. Once ≥64 eligible small packs start a task, the selected
    /// source pack set is frozen and processed across rounds even when
    /// fewer than 64 remain. Newly generated packs never re-enter the
    /// same task, and large packs (≥2 MiB) are never rewritten.
    /// </summary>
    public async Task<ContentSnapshotCompactionRoundResultV4> RunCompactionRoundAsync(
        IReadOnlySet<ContentSnapshotWinnerKey> authoritativeWinners,
        CancellationToken cancellationToken = default)
    {
        var gate = AcquireContextLock();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunCompactionRoundInternalAsync(authoritativeWinners, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<ContentSnapshotCompactionRoundResultV4> RunCompactionRoundInternalAsync(
        IReadOnlySet<ContentSnapshotWinnerKey> authoritativeWinners,
        CancellationToken cancellationToken)
    {
        EnsureUnlocked();
        ArgumentNullException.ThrowIfNull(authoritativeWinners);

        if (_headState is SnapshotHeadState.Uninitialized or SnapshotHeadState.ReadFailed)
        {
            var loaded = await ReconcileOwnHeadInternalAsync(cancellationToken).ConfigureAwait(false);
            if (!loaded || _verifiedOwnHead is null)
            {
                return new ContentSnapshotCompactionRoundResultV4(
                    false, false, 0, 0, 0, null, null, "No verified snapshot head.");
            }
        }

        if (_verifiedOwnHead is null || _headState != SnapshotHeadState.Verified)
        {
            return new ContentSnapshotCompactionRoundResultV4(
                false, false, 0, 0, 0, null, null, "Snapshot head is not in a verified state.");
        }

        var existingTask = LoadTrustedCompaction();
        var packSizes = _ownEntries.Values
            .GroupBy(e => e.PackSha256, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().PackBytes, StringComparer.Ordinal);

        ContentSnapshotCompactionStateV4 task;
        if (existingTask is not null && existingTask.Status == ContentSnapshotCompactionStateV4.StatusRunning)
        {
            task = existingTask;
        }
        else
        {
            var eligibleSmallPacks = packSizes
                .Where(kv => kv.Value < _policy.SmallPackCeilingBytes)
                .Select(kv => kv.Key)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();

            if (eligibleSmallPacks.Count < _policy.CompactionTriggerPacks)
            {
                return new ContentSnapshotCompactionRoundResultV4(
                    false, false, 0, 0, eligibleSmallPacks.Count, existingTask, _verifiedOwnHead,
                    $"Eligible small packs ({eligibleSmallPacks.Count}) below trigger ({_policy.CompactionTriggerPacks}).");
            }

            var now = DateTimeOffset.UtcNow.ToString("O");
            task = new ContentSnapshotCompactionStateV4
            {
                TaskId = Guid.NewGuid().ToString("D"),
                BindingFingerprint = _client.ServerBindingFingerprint,
                LibraryId = _libraryId,
                DeviceId = _deviceId,
                KeyFingerprint = _session.SyncKeyFingerprint,
                Status = ContentSnapshotCompactionStateV4.StatusRunning,
                FrozenSourcePacks = eligibleSmallPacks,
                RemainingSourcePacks = [.. eligibleSmallPacks],
                OutputPacks = [],
                ProcessedRounds = 0,
                StartedAtUtc = now,
                UpdatedAtUtc = now,
            };
            _stateStore.SaveCompaction(task);
        }

        var outputSet = new HashSet<string>(task.OutputPacks, StringComparer.Ordinal);
        // Never allow newly created packs from this task to re-enter compaction.
        var roundPacks = task.RemainingSourcePacks
            .Where(p => !outputSet.Contains(p))
            .Take(_policy.CompactionMaxInputPacksPerRound)
            .ToList();

        if (roundPacks.Count == 0)
        {
            var doneState = task with
            {
                Status = ContentSnapshotCompactionStateV4.StatusCompleted,
                RemainingSourcePacks = [],
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
            };
            _stateStore.SaveCompaction(doneState);
            return new ContentSnapshotCompactionRoundResultV4(
                false, true, 0, 0, 0, doneState, _verifiedOwnHead, "Compaction task already finished.");
        }

        var roundPackSet = new HashSet<string>(roundPacks, StringComparer.Ordinal);
        var entriesToCompact = _ownEntries.Values
            .Where(e => roundPackSet.Contains(e.PackSha256))
            .Where(e => authoritativeWinners.Contains(new ContentSnapshotWinnerKey(e.ObjectType, e.ObjectId, e.SemanticHash)))
            .ToList();

        // Download the selected small packs (at most 16). Large packs (>= 2 MiB) are never touched.
        var downloadedByPack = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var packSha in roundPacks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!packSizes.TryGetValue(packSha, out var size) || size >= _policy.SmallPackCeilingBytes)
            {
                // Pack is gone or no longer qualifies as small; skip without rewriting.
                continue;
            }

            try
            {
                var got = await _client.GetBoundedAsync(
                    ContentPackV4Paths.SnapPackPath(packSha), ContentPackV4Format.MaxPackBytes, cancellationToken).ConfigureAwait(false);
                if (string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), packSha, StringComparison.Ordinal)
                    && ContentPackV4Format.TryParseSnapshotPack(got.Content, out _, out _))
                {
                    downloadedByPack[packSha] = got.Content;
                }
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                // Leave missing pack un-compacted; authoritative fallback still exists.
            }
        }

        var candidates = new List<ContentSnapshotCandidate>();
        var compactedKeys = new HashSet<(string, string)>();
        foreach (var entry in entriesToCompact)
        {
            if (!downloadedByPack.TryGetValue(entry.PackSha256, out var packBytes))
            {
                continue;
            }

            if (ContentPackV4Format.TryReadVerifiedSnapshotSlice(
                    packBytes,
                    entry.Offset,
                    entry.Length,
                    entry.PayloadSha256,
                    entry.ObjectType,
                    entry.ObjectId,
                    entry.SemanticHash,
                    out var slice,
                    out _))
            {
                candidates.Add(new ContentSnapshotCandidate(
                    entry.ObjectType, entry.ObjectId, entry.SemanticHash, slice.ToArray()));
                compactedKeys.Add((entry.ObjectType, entry.ObjectId));
            }
        }

        var remaining = task.RemainingSourcePacks
            .Where(p => !roundPackSet.Contains(p))
            .ToList();
        var newOutputs = new List<string>(task.OutputPacks);
        var createdCount = 0;
        ContentSnapshotHeadV4? updatedHead = _verifiedOwnHead;

        if (candidates.Count > 0)
        {
            var newPackBatches = SplitCandidatesIntoPacks(
                candidates, _policy.TargetPackBytes, _policy.MaxPackBytes, _policy.MaxEntriesPerPack);

            // No-benefit guard: avoid spinning if compaction would not reduce pack count.
            var benefit = newPackBatches.Count < downloadedByPack.Count
                          || entriesToCompact.Count < _ownEntries.Values.Count(e => roundPackSet.Contains(e.PackSha256));
            if (benefit)
            {
                var mergedEntries = new Dictionary<(string, string), ContentSnapshotIndexEntryV4>(_ownEntries);
                var bucketCount = _verifiedOwnHead.BucketCount;

                var ensuredDirs = new HashSet<string>(StringComparer.Ordinal);
                await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, ContentPackV4Paths.BootstrapPacksDirectory, ensuredDirs, cancellationToken)
                    .ConfigureAwait(false);
                await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, ContentPackV4Paths.BootstrapIndexesDirectory, ensuredDirs, cancellationToken)
                    .ConfigureAwait(false);
                await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, ContentPackV4Paths.BootstrapHeadsDirectory, ensuredDirs, cancellationToken)
                    .ConfigureAwait(false);

                // Remove stale entries from the compacted source packs before inserting new refs.
                foreach (var key in _ownEntries
                             .Where(kv => roundPackSet.Contains(kv.Value.PackSha256)
                                          && downloadedByPack.ContainsKey(kv.Value.PackSha256))
                             .Select(kv => kv.Key)
                             .ToList())
                {
                    mergedEntries.Remove(key);
                }

                foreach (var batch in newPackBatches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var built = ContentPackV4Format.BuildSnapshotPack(batch);
                    var packPath = ContentPackV4Paths.SnapPackPath(built.PackSha256);
                    await UploadImmutableWithReadBackAsync(
                        packPath, built.PackBytes, built.PackSha256, ContentPackV4Format.MaxPackBytes,
                        isSnapshotPack: true, cancellationToken).ConfigureAwait(false);
                    newOutputs.Add(built.PackSha256);
                    createdCount++;

                    foreach (var span in built.Entries)
                    {
                        mergedEntries[(span.ObjectType, span.ObjectId)] = new ContentSnapshotIndexEntryV4
                        {
                            ObjectType = span.ObjectType,
                            ObjectId = span.ObjectId,
                            SemanticHash = span.SemanticHash,
                            PackSha256 = built.PackSha256,
                            Offset = span.PayloadOffset,
                            Length = span.PayloadLength,
                            PayloadSha256 = span.PayloadSha256,
                            PackBytes = built.PackBytes.Length,
                        };
                    }
                }

                var touchedBuckets = ComputeTouchedBuckets(_ownEntries, mergedEntries, bucketCount);
                var outcome = await PublishIndexAndHeadAsync(
                    mergedEntries,
                    touchedBuckets,
                    previousHead: _verifiedOwnHead,
                    previousHeadSha256: _verifiedOwnHeadSha256,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                updatedHead = outcome.Head;
            }
        }

        var completed = remaining.Count == 0;
        var nextState = task with
        {
            Status = completed
                ? ContentSnapshotCompactionStateV4.StatusCompleted
                : ContentSnapshotCompactionStateV4.StatusRunning,
            RemainingSourcePacks = remaining,
            OutputPacks = newOutputs,
            ProcessedRounds = task.ProcessedRounds + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O"),
        };
        _stateStore.SaveCompaction(nextState);

        return new ContentSnapshotCompactionRoundResultV4(
            true,
            completed,
            roundPacks.Count,
            createdCount,
            remaining.Count,
            nextState,
            updatedHead);
    }

    private async Task<(ContentSnapshotHeadV4 Head, string HeadSha256, int NewChunksUploaded)>
        PublishIndexAndHeadAsync(
            Dictionary<(string, string), ContentSnapshotIndexEntryV4> mergedEntries,
            HashSet<int> touchedBuckets,
            ContentSnapshotHeadV4? previousHead,
            string? previousHeadSha256,
            CancellationToken cancellationToken)
    {
        var bucketCount = previousHead?.BucketCount ?? 1;
        var snapGen = previousHead?.SnapGeneration ?? 1;
        var headRev = (previousHead?.HeadRevision ?? 0) + 1;
        var mustRebuildAll = previousHead is null;

        var existingChunkRefs = previousHead?.IndexChunks.ToDictionary(c => c.Bucket)
                                ?? new Dictionary<int, ContentSnapshotChunkRefV4>();

        for (var attempt = 0; attempt <= _policy.MaxRebucketAttempts; attempt++)
        {
            var newChunks = new List<(ContentSnapshotChunkRefV4 Ref, byte[] Bytes)>();
            var finalChunkRefs = new List<ContentSnapshotChunkRefV4>();
            var needsRebucket = false;

            var byBucket = mergedEntries.Values
                .GroupBy(e => ContentSnapshotV4.ComputeBucket(e.ObjectType, e.ObjectId, bucketCount))
                .ToDictionary(g => g.Key, g => g.ToList());

            for (var bucket = 0; bucket < bucketCount; bucket++)
            {
                var hasItems = byBucket.TryGetValue(bucket, out var items) && items.Count > 0;
                if (!mustRebuildAll && !touchedBuckets.Contains(bucket))
                {
                    if (existingChunkRefs.TryGetValue(bucket, out var reused))
                    {
                        finalChunkRefs.Add(reused);
                    }

                    continue;
                }

                if (!hasItems)
                {
                    continue;
                }

                var chunkObj = new ContentSnapshotIndexChunkV4
                {
                    LibraryId = _libraryId,
                    DeviceId = _deviceId,
                    KeyFingerprint = _session.SyncKeyFingerprint,
                    SnapGeneration = snapGen,
                    Bucket = bucket,
                    BucketCount = bucketCount,
                    Items = items!,
                };

                try
                {
                    var (compressed, rawLen, sha) = ContentSnapshotV4.EncodeIndexChunk(
                        chunkObj, _policy.MaxIndexChunkCompressedBytes, _policy.MaxIndexChunkRawBytes);
                    var chunkRef = new ContentSnapshotChunkRefV4
                    {
                        Bucket = bucket,
                        Path = ContentPackV4Paths.SnapIndexPath(sha),
                        Bytes = compressed.Length,
                        RawBytes = rawLen,
                        Sha256 = sha,
                        ItemCount = items!.Count,
                    };
                    newChunks.Add((chunkRef, compressed));
                    finalChunkRefs.Add(chunkRef);
                }
                catch (ContentPackException ex) when (ex.Kind == ContentPackErrorKind.SizeLimitExceeded)
                {
                    needsRebucket = true;
                    break;
                }
            }

            if (needsRebucket)
            {
                if (bucketCount >= ContentSnapshotV4.MaxBucketCount)
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.SizeLimitExceeded,
                        "Snapshot index exceeded maximum bucket count.");
                }

                bucketCount *= 2;
                snapGen++;
                mustRebuildAll = true;
                continue;
            }

            // Pre-publish strict self-check before uploading any head.
            var distinctPacks = mergedEntries.Values
                .Select(e => e.PackSha256)
                .Distinct(StringComparer.Ordinal)
                .Count();

            var orderedChunkRefs = finalChunkRefs.OrderBy(c => c.Bucket).ToList();
            var unsignedHead = new ContentSnapshotHeadV4
            {
                LibraryId = _libraryId,
                DeviceId = _deviceId,
                KeyFingerprint = _session.SyncKeyFingerprint,
                SnapGeneration = snapGen,
                HeadRevision = headRev,
                BucketCount = bucketCount,
                PackCount = distinctPacks,
                CoveredCount = mergedEntries.Count,
                IndexChunks = orderedChunkRefs,
                Hmac = "",
            };
            var signedHead = unsignedHead with
            {
                Hmac = _session.ComputeSyncSemanticHash(
                    ContentSnapshotV4.HeadHmacLabel,
                    ContentSnapshotV4.CanonicalHeadBytes(unsignedHead)),
            };
            if (!ContentSnapshotV4.IsHeadWellFormed(signedHead, _libraryId, _session.SyncKeyFingerprint, _deviceId))
            {
                throw new ContentPackException(
                    ContentPackErrorKind.InvalidInput,
                    "Constructed snapshot head failed pre-publish self-verification (bucket/count/sum mismatch).");
            }

            // Upload and read-back verify every new index chunk BEFORE final predecessor re-check and head PUT.
            foreach (var (chunkRef, bytes) in newChunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await UploadImmutableWithReadBackAsync(
                    chunkRef.Path, bytes, chunkRef.Sha256, ContentSnapshotV4.MaxIndexChunkCompressedBytes,
                    isSnapshotPack: false, cancellationToken).ConfigureAwait(false);
            }

            // Final predecessor re-check immediately before mutable head PUT (covers BOTH update and first-create!).
            // Note: on WebDAV without conditional writes, a tiny cross-process window still remains between GET and PUT.
            var headPath = ContentPackV4Paths.SnapHeadPath(_deviceId);
            EnsureUnlocked();
            cancellationToken.ThrowIfCancellationRequested();
            if (previousHeadSha256 is not null)
            {
                try
                {
                    var currentRemote = await _client.GetBoundedAsync(
                        headPath, ContentSnapshotV4.MaxHeadBytes, cancellationToken).ConfigureAwait(false);
                    var currentSha = SyncKeyDerivation.Sha256Hex(currentRemote.Content);
                    if (!string.Equals(currentSha, previousHeadSha256, StringComparison.Ordinal))
                    {
                        _headState = SnapshotHeadState.Uninitialized;
                        throw new ContentPackException(
                            ContentPackErrorKind.ConflictExistingMismatch,
                            "Remote snapshot head changed before head PUT; re-reconcile before publishing.");
                    }
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    _headState = SnapshotHeadState.Uninitialized;
                    throw new ContentPackException(
                        ContentPackErrorKind.ConflictExistingMismatch,
                        "Remote snapshot head disappeared before head PUT; refusing to reset revision.");
                }
            }
            else
            {
                // First create: confirm remote head is STILL absent right before PUT.
                var remoteExists = false;
                try
                {
                    await _client.GetBoundedAsync(
                        headPath, ContentSnapshotV4.MaxHeadBytes, cancellationToken).ConfigureAwait(false);
                    remoteExists = true;
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    // Expected: still absent.
                }

                if (remoteExists)
                {
                    _headState = SnapshotHeadState.Uninitialized;
                    throw new ContentPackException(
                        ContentPackErrorKind.ConflictExistingMismatch,
                        "Remote snapshot head was created by another writer before first publish; re-reconcile first.");
                }
            }

            var headBytes = ContentSnapshotV4.SerializeHead(signedHead);
            if (headBytes.Length > ContentSnapshotV4.MaxHeadBytes)
            {
                throw new ContentPackException(
                    ContentPackErrorKind.SizeLimitExceeded,
                    $"Snapshot head size {headBytes.Length} exceeds {ContentSnapshotV4.MaxHeadBytes} bytes.");
            }

            EnsureUnlocked();
            cancellationToken.ThrowIfCancellationRequested();
            var headSha = SyncKeyDerivation.Sha256Hex(headBytes);
            await UploadHeadWithReadBackAsync(headPath, headBytes, headSha, cancellationToken).ConfigureAwait(false);

            // Commit in-memory and local coverage state ONLY after head read-back succeeds and session is valid.
            EnsureUnlocked();
            cancellationToken.ThrowIfCancellationRequested();
            _verifiedOwnHead = signedHead;
            _verifiedOwnHeadSha256 = headSha;
            _ownEntries = mergedEntries;
            _headState = SnapshotHeadState.Verified;
            SaveCoverageState(signedHead, headSha);
            return (signedHead, headSha, newChunks.Count);
        }

        throw new ContentPackException(
            ContentPackErrorKind.SizeLimitExceeded,
            "Exceeded maximum snapshot re-bucketing attempts.");
    }

    private static HashSet<int> ComputeTouchedBuckets(
        Dictionary<(string, string), ContentSnapshotIndexEntryV4> previousEntries,
        Dictionary<(string, string), ContentSnapshotIndexEntryV4> nextEntries,
        int bucketCount)
    {
        var touched = new HashSet<int>();
        foreach (var (key, prev) in previousEntries)
        {
            if (!nextEntries.TryGetValue(key, out var next) || next != prev)
            {
                touched.Add(ContentSnapshotV4.ComputeBucket(key.Item1, key.Item2, bucketCount));
            }
        }

        foreach (var (key, next) in nextEntries)
        {
            if (!previousEntries.ContainsKey(key))
            {
                touched.Add(ContentSnapshotV4.ComputeBucket(key.Item1, key.Item2, bucketCount));
            }
        }

        return touched;
    }

    private async Task UploadImmutableWithReadBackAsync(
        string remotePath,
        byte[] bytes,
        string sha256,
        int maxBytes,
        bool isSnapshotPack,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client.PutAsync(
                remotePath, bytes, WebDavWriteCondition.CreateOnly, BinaryContentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Already exists on immutable content-addressed path; verify via read-back.
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NetworkError)
        {
            var reconciled = await VerifyRemoteImmutableAsync(remotePath, bytes.Length, sha256, maxBytes, isSnapshotPack, cancellationToken)
                .ConfigureAwait(false);
            if (reconciled is true) return;
            throw;
        }

        var ok = await VerifyRemoteImmutableAsync(remotePath, bytes.Length, sha256, maxBytes, isSnapshotPack, cancellationToken)
            .ConfigureAwait(false);
        if (ok is not true)
        {
            throw new ContentPackException(
                ContentPackErrorKind.ReadBackMismatch,
                "Snapshot artifact failed read-back verification.");
        }
    }

    private async Task<bool?> VerifyRemoteImmutableAsync(
        string remotePath,
        int expectedLength,
        string expectedSha256,
        int maxBytes,
        bool isSnapshotPack,
        CancellationToken cancellationToken)
    {
        WebDavGetResult got;
        try
        {
            got = await _client.GetBoundedAsync(remotePath, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
        catch (WebDavSizeLimitException)
        {
            return false;
        }

        if (got.Content.Length != expectedLength
            || !string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), expectedSha256, StringComparison.Ordinal))
        {
            return false;
        }

        if (isSnapshotPack && !ContentPackV4Format.TryParseSnapshotPack(got.Content, out _, out _))
        {
            return false;
        }

        return true;
    }

    private async Task UploadHeadWithReadBackAsync(
        string headPath,
        byte[] headBytes,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        try
        {
            await _client.PutAsync(
                headPath, headBytes, WebDavWriteCondition.None, JsonContentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NetworkError)
        {
            // Reconcile lost response before giving up; do not assume server retained old head.
            var read = await TryVerifyHeadReadBackAsync(headPath, headBytes.Length, expectedSha256, cancellationToken)
                .ConfigureAwait(false);
            if (read) return;
            throw;
        }

        if (!await TryVerifyHeadReadBackAsync(headPath, headBytes.Length, expectedSha256, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new ContentPackException(
                ContentPackErrorKind.ReadBackMismatch,
                "Snapshot head failed exact-byte read-back verification.");
        }
    }

    private async Task<bool> TryVerifyHeadReadBackAsync(
        string headPath,
        int expectedLength,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        WebDavGetResult got;
        try
        {
            got = await _client.GetBoundedAsync(headPath, ContentSnapshotV4.MaxHeadBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return false;
        }
        catch (WebDavSizeLimitException)
        {
            return false;
        }

        return got.Content.Length == expectedLength
               && string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), expectedSha256, StringComparison.Ordinal);
    }

    private ContentSnapshotHeadV4? VerifyHeadBytes(ReadOnlySpan<byte> bytes, string expectedDeviceId)
    {
        var head = ContentSnapshotV4.TryDeserializeHeadStrict(bytes);
        if (head is null
            || !ContentSnapshotV4.IsHeadWellFormed(head, _libraryId, _session.SyncKeyFingerprint, expectedDeviceId))
        {
            return null;
        }

        var expectedHmac = _session.ComputeSyncSemanticHash(
            ContentSnapshotV4.HeadHmacLabel,
            ContentSnapshotV4.CanonicalHeadBytes(head));
        return string.Equals(expectedHmac, head.Hmac, StringComparison.Ordinal) ? head : null;
    }

    private ContentSnapshotCoverageStateV4? LoadTrustedCoverage()
    {
        var state = _stateStore.LoadCoverage(_libraryId, _deviceId);
        if (state is null) return null;
        if (!string.Equals(state.BindingFingerprint, _client.ServerBindingFingerprint, StringComparison.Ordinal)
            || !string.Equals(state.KeyFingerprint, _session.SyncKeyFingerprint, StringComparison.Ordinal))
        {
            return null;
        }

        return state;
    }

    private ContentSnapshotCompactionStateV4? LoadTrustedCompaction()
    {
        var state = _stateStore.LoadCompaction(_libraryId, _deviceId);
        if (state is null) return null;
        if (!string.Equals(state.BindingFingerprint, _client.ServerBindingFingerprint, StringComparison.Ordinal)
            || !string.Equals(state.KeyFingerprint, _session.SyncKeyFingerprint, StringComparison.Ordinal))
        {
            return null;
        }

        return state;
    }

    private void SaveCoverageState(ContentSnapshotHeadV4 head, string headSha)
    {
        _stateStore.SaveCoverage(new ContentSnapshotCoverageStateV4
        {
            BindingFingerprint = _client.ServerBindingFingerprint,
            LibraryId = _libraryId,
            DeviceId = _deviceId,
            KeyFingerprint = _session.SyncKeyFingerprint,
            SnapGeneration = head.SnapGeneration,
            HeadRevision = head.HeadRevision,
            HeadSha256 = headSha,
            BucketCount = head.BucketCount,
            CoveredCount = head.CoveredCount,
            PackCount = head.PackCount,
        });
    }

    private void ResetOwnState(SnapshotHeadState state = SnapshotHeadState.Uninitialized)
    {
        _headState = state;
        _verifiedOwnHead = null;
        _verifiedOwnHeadSha256 = null;
        _ownEntries = [];
    }

    private void EnsureUnlocked()
    {
        if (!_session.IsUnlocked)
        {
            throw new InvalidOperationException("Encryption session must be unlocked for V4 snapshot operations.");
        }
    }

    private static List<List<ContentPackInput>> SplitCandidatesIntoPacks(
        List<ContentSnapshotCandidate> candidates,
        int targetPackBytes,
        int maxPackBytes,
        int maxEntriesPerPack)
    {
        var batches = new List<List<ContentPackInput>>();
        var current = new List<ContentPackInput>();
        long currentBytes = ContentPackV4Format.HeaderBytes;

        foreach (var c in candidates)
        {
            var frameBytes = ContentPackV4Format.ComputeFrameBytes(
                c.ObjectType, c.ObjectId, c.SemanticHash, c.Payload.Length);
            if (current.Count > 0
                && (currentBytes + frameBytes > targetPackBytes
                    || currentBytes + frameBytes > maxPackBytes
                    || current.Count >= maxEntriesPerPack))
            {
                batches.Add(current);
                current = [];
                currentBytes = ContentPackV4Format.HeaderBytes;
            }

            current.Add(new ContentPackInput(c.ObjectType, c.ObjectId, c.SemanticHash, c.Payload));
            currentBytes += frameBytes;
        }

        if (current.Count > 0)
        {
            batches.Add(current);
        }

        return batches;
    }
}
