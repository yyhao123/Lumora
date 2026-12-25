using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Sync;

/// <summary>
/// V4 path helpers and constants for manifests under <c>shiguang-sync/content/v4/manifests/</c>.
/// Extends <see cref="ContentPackV4Paths"/> without altering V1–V3 paths.
/// </summary>
public static class ContentManifestV4Paths
{
    public const string LibraryMarkerPath = SyncLayout.Root + "/library.json";
    public const string ManifestsDirectory = ContentPackV4Paths.RootPrefix + "/manifests";
    public const string RootsDirectory = ManifestsDirectory + "/roots";
    public const string BaseDirectory = ManifestsDirectory + "/base";
    public const string DeltasDirectory = ManifestsDirectory + "/deltas";

    public static string RootPath(string deviceId)
    {
        EnsureCanonicalDeviceId(deviceId, nameof(deviceId));
        return $"{RootsDirectory}/{deviceId}.json";
    }

    public static string BaseDeviceDirectory(string deviceId)
    {
        EnsureCanonicalDeviceId(deviceId, nameof(deviceId));
        return $"{BaseDirectory}/{deviceId}";
    }

    public static string BasePath(string deviceId, int baseGeneration, string sha256)
    {
        EnsureCanonicalDeviceId(deviceId, nameof(deviceId));
        if (baseGeneration < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(baseGeneration), "baseGeneration must be >= 1.");
        }

        EnsureLowerHex64(sha256, nameof(sha256));
        return $"{BaseDirectory}/{deviceId}/b-{baseGeneration:D6}-{sha256}.json.gz";
    }

    public static string DeltaDeviceDirectory(string deviceId)
    {
        EnsureCanonicalDeviceId(deviceId, nameof(deviceId));
        return $"{DeltasDirectory}/{deviceId}";
    }

    public static string DeltaPath(string deviceId, long deltaSeq, string sha256)
    {
        EnsureCanonicalDeviceId(deviceId, nameof(deviceId));
        if (deltaSeq < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(deltaSeq), "deltaSeq must be >= 1.");
        }

        EnsureLowerHex64(sha256, nameof(sha256));
        return $"{DeltasDirectory}/{deviceId}/d-{deltaSeq:D8}-{sha256}.json";
    }

    public static bool IsValidRootPath(string? path, out string deviceId)
    {
        deviceId = "";
        if (!ContentPackV4Paths.IsSafeRelativePath(path, RootsDirectory))
        {
            return false;
        }

        var fileName = path![(RootsDirectory.Length + 1)..];
        if (fileName.Contains('/') || !fileName.EndsWith(".json", StringComparison.Ordinal))
        {
            return false;
        }

        var id = fileName[..^5];
        if (!ContentPackV4Paths.IsCanonicalGuid(id))
        {
            return false;
        }

        deviceId = id;
        return true;
    }

    public static bool IsValidBasePath(string? path, string expectedDeviceId, int expectedGen, out string sha256)
    {
        sha256 = "";
        var dir = BaseDeviceDirectory(expectedDeviceId);
        if (!ContentPackV4Paths.IsSafeRelativePath(path, dir))
        {
            return false;
        }

        var expectedPrefix = $"b-{expectedGen:D6}-";
        var fileName = path![(dir.Length + 1)..];
        if (fileName.Contains('/')
            || !fileName.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || !fileName.EndsWith(".json.gz", StringComparison.Ordinal)
            || fileName.Length != expectedPrefix.Length + 64 + 8)
        {
            return false;
        }

        var hex = fileName.AsSpan(expectedPrefix.Length, 64);
        if (!ContentPackV4Paths.IsLowerHex64(hex))
        {
            return false;
        }

        sha256 = hex.ToString();
        return true;
    }

    public static bool IsValidDeltaPath(string? path, string expectedDeviceId, long expectedSeq, out string sha256)
    {
        sha256 = "";
        var dir = DeltaDeviceDirectory(expectedDeviceId);
        if (!ContentPackV4Paths.IsSafeRelativePath(path, dir))
        {
            return false;
        }

        var expectedPrefix = $"d-{expectedSeq:D8}-";
        var fileName = path![(dir.Length + 1)..];
        if (fileName.Contains('/')
            || !fileName.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || !fileName.EndsWith(".json", StringComparison.Ordinal)
            || fileName.Length != expectedPrefix.Length + 64 + 5)
        {
            return false;
        }

        var hex = fileName.AsSpan(expectedPrefix.Length, 64);
        if (!ContentPackV4Paths.IsLowerHex64(hex))
        {
            return false;
        }

        sha256 = hex.ToString();
        return true;
    }

    private static void EnsureLowerHex64(string value, string paramName)
    {
        if (!ContentPackV4Paths.IsLowerHex64(value))
        {
            throw new ArgumentException("Expected 64-character lowercase hex SHA-256.", paramName);
        }
    }

    private static void EnsureCanonicalDeviceId(string value, string paramName)
    {
        if (!ContentPackV4Paths.IsCanonicalGuid(value))
        {
            throw new ArgumentException("Expected non-empty lowercase UUID in 'D' format.", paramName);
        }
    }
}

/// <summary>
/// V4 library marker (<c>shiguang-sync/library.json</c>).
/// Legacy V1–V3 clients check <c>schemaVersion</c> and stop at <c>UpgradeRequired</c>.
/// </summary>
public sealed record ContentV4LibraryMarker
{
    public const string FormatName = "shiguang-content-sync";
    public const string ModeName = "base-delta-hybrid";
    public const int SchemaVersionValue = 4;

    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = FormatName;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = SchemaVersionValue;
    [JsonRequired, JsonPropertyName("minReaderVersion")] public int MinReaderVersion { get; init; } = SchemaVersionValue;
    [JsonRequired, JsonPropertyName("minWriterVersion")] public int MinWriterVersion { get; init; } = SchemaVersionValue;
    [JsonRequired, JsonPropertyName("mode")] public string Mode { get; init; } = ModeName;
    [JsonRequired, JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonRequired, JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";

    /// <summary>
    /// Password-wrapped diary key material (same shape the legacy
    /// manifest carries), so a fresh device can recover the diary
    /// key by entering the diary password. The fingerprint alone
    /// only proves identity; without this a second device can
    /// never join. Optional on the wire so markers written before
    /// S5 still parse — such libraries cannot accept new devices
    /// until a same-key device refreshes the marker.
    /// </summary>
    [JsonPropertyName("keyMaterial")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SyncKeyMaterial? KeyMaterial { get; init; }
}

/// <summary>Reference to a device's immutable base manifest in <c>roots/{deviceId}.json</c>.</summary>
public sealed record ContentV4BaseRef
{
    [JsonRequired, JsonPropertyName("gen")] public int Generation { get; init; }
    [JsonRequired, JsonPropertyName("baseSeq")] public long BaseSeq { get; init; }
    [JsonRequired, JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonRequired, JsonPropertyName("bytes")] public int Bytes { get; init; }
    [JsonRequired, JsonPropertyName("rawBytes")] public int RawBytes { get; init; }
    [JsonRequired, JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonRequired, JsonPropertyName("itemCount")] public int ItemCount { get; init; }
    [JsonRequired, JsonPropertyName("tombstoneCount")] public int TombstoneCount { get; init; }
}

/// <summary>Reference to one immutable delta batch in <c>roots/{deviceId}.json</c>.</summary>
public sealed record ContentV4DeltaRef
{
    [JsonRequired, JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonRequired, JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonRequired, JsonPropertyName("bytes")] public int Bytes { get; init; }
    [JsonRequired, JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonRequired, JsonPropertyName("upsertCount")] public int UpsertCount { get; init; }
    [JsonRequired, JsonPropertyName("tombstoneCount")] public int TombstoneCount { get; init; }
}

/// <summary>
/// V4 descriptor carried inside base manifests and delta batches.
/// Keeps exact compatibility with <see cref="SyncObjectDescriptor"/> for merge arbitration
/// while adding V4 <c>loc</c> (body objects only; inline objects MUST NOT carry <c>loc</c>).
/// </summary>
public sealed record ContentV4Descriptor
{
    [JsonRequired, JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonRequired, JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonRequired, JsonPropertyName("h")] public string SemanticHash { get; init; } = "";
    [JsonPropertyName("p")] public string? ParentHash { get; init; }
    [JsonRequired, JsonPropertyName("d")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("hlc")] public long EditHlc { get; init; }
    [JsonPropertyName("seq")] public long PublishSeq { get; init; }
    [JsonPropertyName("del")] public bool Deleted { get; init; }
    [JsonPropertyName("disp")] public string? DisplayUpdatedAt { get; init; }
    [JsonPropertyName("loc")] public ContentPackV4Loc? Location { get; init; }
    [JsonPropertyName("pl")] public JsonElement? Payload { get; init; }
    [JsonPropertyName("anc")] public List<string>? Ancestors { get; init; }
    [JsonPropertyName("ext")] public Dictionary<string, JsonElement>? Extension { get; init; }

    public SyncObjectDescriptor ToSyncDescriptor()
    {
        Dictionary<string, JsonElement>? ext = null;
        if (Extension is { Count: > 0 })
        {
            ext = new Dictionary<string, JsonElement>(Extension, StringComparer.Ordinal);
        }

        if (Ancestors is { Count: > 0 })
        {
            ext ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            ext[SyncMergeCore.AncestorChainExtensionKey] =
                JsonSerializer.SerializeToElement(
                    Ancestors.OrderBy(a => a, StringComparer.Ordinal).ToList(),
                    SyncJsonContext.Default.ListString);
        }

        return new SyncObjectDescriptor
        {
            ObjectType = ObjectType,
            ObjectId = ObjectId,
            SemanticHash = SemanticHash,
            ParentHash = ParentHash,
            DeviceId = DeviceId,
            EditHlc = EditHlc,
            Deleted = Deleted,
            DisplayUpdatedAt = DisplayUpdatedAt,
            Payload = Payload,
            // ExtensionData BEFORE PublishSeq: the PublishSeq
            // init setter stores seq inside ExtensionData, and
            // assigning ExtensionData afterwards would wipe it
            // (arbitration then compares seq=0 for everyone).
            ExtensionData = ext,
            PublishSeq = PublishSeq,
        };
    }

    public static ContentV4Descriptor FromSyncDescriptor(
        SyncObjectDescriptor descriptor,
        ContentPackV4Loc? location = null)
    {
        List<string>? ancestors = null;
        Dictionary<string, JsonElement>? ext = null;
        if (descriptor.ExtensionData is { Count: > 0 })
        {
            foreach (var (k, v) in descriptor.ExtensionData)
            {
                if (string.Equals(k, "seq", StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(k, SyncMergeCore.AncestorChainExtensionKey, StringComparison.Ordinal)
                    && v.ValueKind == JsonValueKind.Array)
                {
                    ancestors = v.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!)
                        .Distinct(StringComparer.Ordinal)
                        .OrderBy(a => a, StringComparer.Ordinal)
                        .ToList();
                    continue;
                }

                ext ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                ext[k] = v.Clone();
            }
        }

        return new ContentV4Descriptor
        {
            ObjectType = descriptor.ObjectType,
            ObjectId = descriptor.ObjectId,
            SemanticHash = descriptor.SemanticHash,
            ParentHash = descriptor.ParentHash,
            DeviceId = descriptor.DeviceId,
            EditHlc = descriptor.EditHlc,
            PublishSeq = descriptor.PublishSeq,
            Deleted = descriptor.Deleted,
            DisplayUpdatedAt = descriptor.DisplayUpdatedAt,
            Location = location,
            Payload = descriptor.Payload?.Clone(),
            Ancestors = ancestors,
            Extension = ext,
        };
    }
}

/// <summary>Per-device small mutable root index (<c>manifests/roots/{deviceId}.json</c>, ≤256 KiB).</summary>
public sealed record ContentRootV4
{
    public const string FormatName = "shiguang-content-root";

    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = FormatName;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = ContentManifestV4.SchemaVersion;
    [JsonRequired, JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonRequired, JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonRequired, JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonRequired, JsonPropertyName("rootRevision")] public long RootRevision { get; init; }
    [JsonPropertyName("prevRootSha256")] public string? PrevRootSha256 { get; init; }
    [JsonPropertyName("retired")] public bool Retired { get; init; }
    [JsonPropertyName("maxPublishSeq")] public long MaxPublishSeq { get; init; }
    [JsonPropertyName("tombstoneHorizon")] public long TombstoneHorizon { get; init; }
    [JsonPropertyName("keyMaterial")] public SyncKeyMaterial? KeyMaterial { get; init; }
    [JsonPropertyName("baseRef")] public ContentV4BaseRef? BaseRef { get; init; }
    [JsonRequired, JsonPropertyName("deltas")] public List<ContentV4DeltaRef> Deltas { get; init; } = [];
    [JsonRequired, JsonPropertyName("hmac")] public string Hmac { get; init; } = "";

    public long LastDeltaSeq => Deltas.Count > 0 ? Deltas[^1].Seq : BaseRef?.BaseSeq ?? 0;
    public long TotalDeltaBytes => Deltas.Sum(d => (long)d.Bytes);
}

/// <summary>Per-device immutable GZip base manifest (<c>b-{gen:D6}-{sha}.json.gz</c>).</summary>
public sealed record ContentBaseManifestV4
{
    public const string FormatName = "shiguang-content-base";

    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = FormatName;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = ContentManifestV4.SchemaVersion;
    [JsonRequired, JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonRequired, JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonRequired, JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonRequired, JsonPropertyName("baseGeneration")] public int BaseGeneration { get; init; }
    [JsonRequired, JsonPropertyName("baseSeq")] public long BaseSeq { get; init; }
    [JsonPropertyName("maxPublishSeq")] public long MaxPublishSeq { get; init; }
    [JsonPropertyName("tombstoneHorizon")] public long TombstoneHorizon { get; init; }
    [JsonRequired, JsonPropertyName("descriptors")] public List<ContentV4Descriptor> Descriptors { get; init; } = [];
    [JsonRequired, JsonPropertyName("tombstones")] public List<SyncTombstoneRecord> Tombstones { get; init; } = [];
    [JsonRequired, JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

/// <summary>Per-device immutable delta batch (<c>d-{seq:D8}-{sha}.json</c>, ≤4 MiB uncompressed).</summary>
public sealed record ContentDeltaManifestV4
{
    public const string FormatName = "shiguang-content-delta";

    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = FormatName;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = ContentManifestV4.SchemaVersion;
    [JsonRequired, JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonRequired, JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonRequired, JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonRequired, JsonPropertyName("deltaSeq")] public long DeltaSeq { get; init; }
    [JsonPropertyName("baseGeneration")] public int BaseGeneration { get; init; }
    [JsonPropertyName("maxPublishSeq")] public long MaxPublishSeq { get; init; }
    [JsonRequired, JsonPropertyName("upserts")] public List<ContentV4Descriptor> Upserts { get; init; } = [];
    [JsonRequired, JsonPropertyName("tombstones")] public List<SyncTombstoneRecord> Tombstones { get; init; } = [];
    [JsonRequired, JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

public enum ManifestDeltaErrorKind
{
    None,
    FormatInvalid,
    SizeLimitExceeded,
    HmacInvalid,
    LibraryMismatch,
    KeyFingerprintMismatch,
    DeviceMismatch,
    SchemaUnsupported,
    RootRollback,
    RootFork,
    DeltaGap,
    DeltaSequenceInvalid,
    HashMismatch,
    PathInvalid,
    NotFound,
    ReadBackMismatch,
    PredecessorChanged,
    MissingKnownDevice,
    HardLimitReached,
}

public sealed class ManifestDeltaException(ManifestDeltaErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ManifestDeltaErrorKind Kind { get; } = kind;
}

/// <summary>Threshold policy constants and configurable overrides for testing boundaries (§8.1).</summary>
public sealed record ContentManifestV4Limits
{
    public static ContentManifestV4Limits Default { get; } = new();

    public int MaxLibraryMarkerBytes { get; init; } = ContentManifestV4.MaxLibraryMarkerBytes;
    public int MaxRootBytes { get; init; } = ContentManifestV4.MaxRootBytes;
    public int MaxDeltaBytes { get; init; } = ContentManifestV4.MaxDeltaBytes;
    public int MaxBaseCompressedBytes { get; init; } = ContentManifestV4.MaxBaseCompressedBytes;
    public int MaxBaseRawBytes { get; init; } = ContentManifestV4.MaxBaseRawBytes;

    public int SoftDeltaCount { get; init; } = ContentManifestV4.SoftDeltaCount;
    public long SoftDeltaBytes { get; init; } = ContentManifestV4.SoftDeltaBytes;
    public int HardDeltaCount { get; init; } = ContentManifestV4.HardDeltaCount;
    public long HardDeltaBytes { get; init; } = ContentManifestV4.HardDeltaBytes;
}

/// <summary>
/// Deterministic codec, HMAC signer/verifier, and strict structural validator
/// for V4 library markers, roots, bases, and deltas.
/// </summary>
public static class ContentManifestV4
{
    public const int SchemaVersion = 4;

    public const string RootHmacLabel = "shiguang/diary-sync/v4/root";
    public const string BaseHmacLabel = "shiguang/diary-sync/v4/base";
    public const string DeltaHmacLabel = "shiguang/diary-sync/v4/delta";

    public const int MaxLibraryMarkerBytes = 16 * 1024;
    public const int MaxRootBytes = 256 * 1024;
    public const int MaxDeltaBytes = 4 * 1024 * 1024;
    public const int MaxBaseCompressedBytes = 64 * 1024 * 1024;
    public const int MaxBaseRawBytes = 128 * 1024 * 1024;

    public const int SoftDeltaCount = 64;
    public const long SoftDeltaBytes = 4L * 1024 * 1024;
    public const int HardDeltaCount = 128;
    public const long HardDeltaBytes = 8L * 1024 * 1024;

    // ---- Library marker ----

    public static byte[] SerializeLibraryMarker(ContentV4LibraryMarker marker) =>
        JsonSerializer.SerializeToUtf8Bytes(marker, SyncJsonContext.Default.ContentV4LibraryMarker);

    public static ContentV4LibraryMarker ParseAndValidateLibraryMarker(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxLibraryMarkerBytes || ContentSnapshotV4.HasDuplicateJsonKeys(bytes))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "V4 library marker is empty, oversized, or has duplicate keys.");
        }

        ContentV4LibraryMarker? marker;
        try
        {
            marker = JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.ContentV4LibraryMarker);
        }
        catch (JsonException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Failed to parse V4 library marker.", ex);
        }

        if (marker is null)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "V4 library marker deserialized to null.");
        }

        if (marker.SchemaVersion > SchemaVersion)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SchemaUnsupported, $"Unsupported future schemaVersion {marker.SchemaVersion}.");
        }

        if (marker.SchemaVersion != SchemaVersion
            || !string.Equals(marker.Format, ContentV4LibraryMarker.FormatName, StringComparison.Ordinal)
            || !string.Equals(marker.Mode, ContentV4LibraryMarker.ModeName, StringComparison.Ordinal)
            || marker.MinReaderVersion != SchemaVersion
            || marker.MinWriterVersion != SchemaVersion
            || !ContentPackV4Paths.IsCanonicalGuid(marker.LibraryId)
            || marker.KeyFingerprint is not { Length: 22 }
            || (marker.KeyMaterial is not null
                && marker.KeyMaterial.TryToMetaRecord() is null))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "V4 library marker fields do not match v4 specification.");
        }

        return marker;
    }

    // ---- Root ----

    public static ContentRootV4 SignRoot(ContentRootV4 root, IDiaryEncryptionSession session)
    {
        var canonical = CanonicalizeRoot(root) with { Hmac = "" };
        var hmac = session.ComputeSyncSemanticHash(
            RootHmacLabel,
            JsonSerializer.SerializeToUtf8Bytes(canonical, SyncJsonContext.Default.ContentRootV4));
        return canonical with { Hmac = hmac };
    }

    public static byte[] SerializeRoot(ContentRootV4 root, ContentManifestV4Limits? limits = null)
    {
        var max = limits?.MaxRootBytes ?? MaxRootBytes;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(CanonicalizeRoot(root), SyncJsonContext.Default.ContentRootV4);
        if (bytes.Length > max)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, $"Root size {bytes.Length} exceeds {max} bytes.");
        }

        return bytes;
    }

    public static ContentRootV4 ParseAndVerifyRoot(
        ReadOnlySpan<byte> bytes,
        string expectedLibraryId,
        string expectedKeyFingerprint,
        string expectedDeviceId,
        IDiaryEncryptionSession session,
        ContentManifestV4Limits? limits = null)
    {
        var effective = limits ?? ContentManifestV4Limits.Default;
        if (bytes.Length == 0 || bytes.Length > effective.MaxRootBytes)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, $"Root size {bytes.Length} out of bounds.");
        }

        if (ContentSnapshotV4.HasDuplicateJsonKeys(bytes))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Root JSON contains duplicate keys.");
        }

        ContentRootV4? root;
        try
        {
            root = JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.ContentRootV4);
        }
        catch (JsonException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Failed to parse V4 root JSON.", ex);
        }

        if (root is null || root.Deltas is null)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "V4 root is null or missing deltas.");
        }

        if (root.SchemaVersion > SchemaVersion)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SchemaUnsupported, $"Unsupported root schemaVersion {root.SchemaVersion}.");
        }

        if (!string.Equals(root.Format, ContentRootV4.FormatName, StringComparison.Ordinal)
            || root.SchemaVersion != SchemaVersion
            || root.RootRevision < 1)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Invalid root format/version/revision.");
        }

        if (!string.Equals(root.LibraryId, expectedLibraryId, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.LibraryMismatch, "Root libraryId mismatch.");
        }

        if (!string.Equals(root.DeviceId, expectedDeviceId, StringComparison.Ordinal)
            || !ContentPackV4Paths.IsCanonicalGuid(root.DeviceId))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.DeviceMismatch, "Root deviceId mismatch.");
        }

        if (!string.Equals(root.KeyFingerprint, expectedKeyFingerprint, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.KeyFingerprintMismatch, "Root keyFingerprint mismatch.");
        }

        if (root.RootRevision == 1 && root.PrevRootSha256 is not null
            || root.RootRevision > 1 && !ContentPackV4Paths.IsLowerHex64(root.PrevRootSha256))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Invalid prevRootSha256 for rootRevision.");
        }

        if (root.Deltas.Count > effective.HardDeltaCount)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, $"Root delta count {root.Deltas.Count} exceeds hard limit {effective.HardDeltaCount}.");
        }

        long baseSeq = 0;
        if (root.BaseRef is { } b)
        {
            if (b.Generation < 1 || b.BaseSeq < 0
                || b.Bytes <= 0 || b.Bytes > effective.MaxBaseCompressedBytes
                || b.RawBytes <= 0 || b.RawBytes > effective.MaxBaseRawBytes
                || b.ItemCount < 0 || b.TombstoneCount < 0
                || !ContentPackV4Paths.IsLowerHex64(b.Sha256)
                || !ContentManifestV4Paths.IsValidBasePath(b.Path, expectedDeviceId, b.Generation, out var pathSha)
                || !string.Equals(pathSha, b.Sha256, StringComparison.Ordinal))
            {
                throw new ManifestDeltaException(ManifestDeltaErrorKind.PathInvalid, "Root baseRef is malformed or unsafe.");
            }

            baseSeq = b.BaseSeq;
        }

        long expectedSeq = baseSeq + 1;
        long totalDeltaBytes = 0;
        foreach (var d in root.Deltas)
        {
            if (d is null
                || d.Seq != expectedSeq
                || d.Bytes <= 0 || d.Bytes > effective.MaxDeltaBytes
                || d.UpsertCount < 0 || d.TombstoneCount < 0
                || !ContentPackV4Paths.IsLowerHex64(d.Sha256)
                || !ContentManifestV4Paths.IsValidDeltaPath(d.Path, expectedDeviceId, d.Seq, out var pathSha)
                || !string.Equals(pathSha, d.Sha256, StringComparison.Ordinal))
            {
                throw new ManifestDeltaException(
                    d is not null && d.Seq != expectedSeq
                        ? ManifestDeltaErrorKind.DeltaGap
                        : ManifestDeltaErrorKind.PathInvalid,
                    $"Root deltaRef invalid or non-contiguous at expected seq {expectedSeq}.");
            }

            totalDeltaBytes += d.Bytes;
            expectedSeq++;
        }

        if (totalDeltaBytes > effective.HardDeltaBytes)
        {
            throw new ManifestDeltaException(
                ManifestDeltaErrorKind.SizeLimitExceeded,
                $"Root cumulative delta bytes {totalDeltaBytes} exceeds hard limit {effective.HardDeltaBytes}.");
        }

        var canonicalForHmac = CanonicalizeRoot(root) with { Hmac = "" };
        var expectedHmac = session.ComputeSyncSemanticHash(
            RootHmacLabel,
            JsonSerializer.SerializeToUtf8Bytes(canonicalForHmac, SyncJsonContext.Default.ContentRootV4));
        if (!string.Equals(expectedHmac, root.Hmac, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.HmacInvalid, "Root HMAC verification failed.");
        }

        return root;
    }

    private static ContentRootV4 CanonicalizeRoot(ContentRootV4 root) =>
        root with
        {
            Deltas = root.Deltas.OrderBy(d => d.Seq).ToList(),
        };

    // ---- Base manifest (GZip) ----

    public static ContentBaseManifestV4 SignBase(ContentBaseManifestV4 manifest, IDiaryEncryptionSession session)
    {
        var canonical = CanonicalizeBase(manifest) with { Hmac = "" };
        var hmac = session.ComputeSyncSemanticHash(
            BaseHmacLabel,
            JsonSerializer.SerializeToUtf8Bytes(canonical, SyncJsonContext.Default.ContentBaseManifestV4));
        return canonical with { Hmac = hmac };
    }

    public static (byte[] CompressedBytes, int RawBytes, string Sha256) EncodeBase(
        ContentBaseManifestV4 manifest,
        ContentManifestV4Limits? limits = null)
    {
        var effective = limits ?? ContentManifestV4Limits.Default;
        var raw = JsonSerializer.SerializeToUtf8Bytes(
            CanonicalizeBase(manifest), SyncJsonContext.Default.ContentBaseManifestV4);
        if (raw.Length > effective.MaxBaseRawBytes)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, $"Base raw size {raw.Length} exceeds {effective.MaxBaseRawBytes}.");
        }

        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw);
        }

        var compressed = ms.ToArray();
        if (compressed.Length > effective.MaxBaseCompressedBytes)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, $"Base compressed size {compressed.Length} exceeds {effective.MaxBaseCompressedBytes}.");
        }

        return (compressed, raw.Length, SyncKeyDerivation.Sha256Hex(compressed));
    }

    public static ContentBaseManifestV4 DecodeAndVerifyBase(
        ReadOnlySpan<byte> compressedBytes,
        ContentV4BaseRef baseRef,
        string expectedLibraryId,
        string expectedKeyFingerprint,
        string expectedDeviceId,
        IDiaryEncryptionSession session,
        ContentManifestV4Limits? limits = null)
    {
        var effective = limits ?? ContentManifestV4Limits.Default;
        if (compressedBytes.Length == 0
            || compressedBytes.Length > effective.MaxBaseCompressedBytes
            || compressedBytes.Length != baseRef.Bytes)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "Base compressed length mismatch or out of bounds.");
        }

        if (!string.Equals(SyncKeyDerivation.Sha256Hex(compressedBytes), baseRef.Sha256, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.HashMismatch, "Base SHA-256 mismatch.");
        }

        if (!ContentSnapshotV4.TryDecompressGZipBounded(compressedBytes, effective.MaxBaseRawBytes, out var rawBytes)
            || rawBytes.Length != baseRef.RawBytes)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "Base GZip decompression failed or raw length mismatch.");
        }

        if (ContentSnapshotV4.HasDuplicateJsonKeys(rawBytes))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Base manifest contains duplicate JSON keys.");
        }

        ContentBaseManifestV4? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(rawBytes, SyncJsonContext.Default.ContentBaseManifestV4);
        }
        catch (JsonException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Failed to parse base manifest.", ex);
        }

        if (manifest is null || manifest.Descriptors is null || manifest.Tombstones is null)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Base manifest missing required fields.");
        }

        if (manifest.SchemaVersion > SchemaVersion)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SchemaUnsupported, $"Unsupported base schemaVersion {manifest.SchemaVersion}.");
        }

        if (!string.Equals(manifest.Format, ContentBaseManifestV4.FormatName, StringComparison.Ordinal)
            || manifest.SchemaVersion != SchemaVersion
            || manifest.BaseGeneration != baseRef.Generation
            || manifest.BaseSeq != baseRef.BaseSeq
            || manifest.Descriptors.Count != baseRef.ItemCount
            || manifest.Tombstones.Count != baseRef.TombstoneCount)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Base manifest header/counts do not match baseRef.");
        }

        if (!string.Equals(manifest.LibraryId, expectedLibraryId, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.LibraryMismatch, "Base libraryId mismatch.");
        }

        if (!string.Equals(manifest.DeviceId, expectedDeviceId, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.DeviceMismatch, "Base deviceId mismatch.");
        }

        if (!string.Equals(manifest.KeyFingerprint, expectedKeyFingerprint, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.KeyFingerprintMismatch, "Base keyFingerprint mismatch.");
        }

        ValidateDescriptors(manifest.Descriptors);
        ValidateTombstones(manifest.Tombstones);

        var canonicalForHmac = CanonicalizeBase(manifest) with { Hmac = "" };
        var expectedHmac = session.ComputeSyncSemanticHash(
            BaseHmacLabel,
            JsonSerializer.SerializeToUtf8Bytes(canonicalForHmac, SyncJsonContext.Default.ContentBaseManifestV4));
        if (!string.Equals(expectedHmac, manifest.Hmac, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.HmacInvalid, "Base manifest HMAC verification failed.");
        }

        return manifest;
    }

    private static ContentBaseManifestV4 CanonicalizeBase(ContentBaseManifestV4 manifest) =>
        manifest with
        {
            Descriptors = manifest.Descriptors
                .OrderBy(d => d.ObjectType, StringComparer.Ordinal)
                .ThenBy(d => d.ObjectId, StringComparer.Ordinal)
                .ToList(),
            Tombstones = manifest.Tombstones
                .OrderBy(t => t.ObjectType, StringComparer.Ordinal)
                .ThenBy(t => t.ObjectId, StringComparer.Ordinal)
                .ToList(),
        };

    // ---- Delta batch ----

    public static ContentDeltaManifestV4 SignDelta(ContentDeltaManifestV4 delta, IDiaryEncryptionSession session)
    {
        var canonical = CanonicalizeDelta(delta) with { Hmac = "" };
        var hmac = session.ComputeSyncSemanticHash(
            DeltaHmacLabel,
            JsonSerializer.SerializeToUtf8Bytes(canonical, SyncJsonContext.Default.ContentDeltaManifestV4));
        return canonical with { Hmac = hmac };
    }

    public static (byte[] Bytes, string Sha256) EncodeDelta(
        ContentDeltaManifestV4 delta,
        ContentManifestV4Limits? limits = null)
    {
        var max = limits?.MaxDeltaBytes ?? MaxDeltaBytes;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            CanonicalizeDelta(delta), SyncJsonContext.Default.ContentDeltaManifestV4);
        if (bytes.Length > max)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, $"Delta size {bytes.Length} exceeds {max} bytes.");
        }

        return (bytes, SyncKeyDerivation.Sha256Hex(bytes));
    }

    public static ContentDeltaManifestV4 DecodeAndVerifyDelta(
        ReadOnlySpan<byte> bytes,
        ContentV4DeltaRef deltaRef,
        string expectedLibraryId,
        string expectedKeyFingerprint,
        string expectedDeviceId,
        IDiaryEncryptionSession session,
        ContentManifestV4Limits? limits = null)
    {
        var effective = limits ?? ContentManifestV4Limits.Default;
        if (bytes.Length == 0 || bytes.Length > effective.MaxDeltaBytes || bytes.Length != deltaRef.Bytes)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "Delta length mismatch or exceeds hard limit.");
        }

        if (!string.Equals(SyncKeyDerivation.Sha256Hex(bytes), deltaRef.Sha256, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.HashMismatch, "Delta SHA-256 mismatch.");
        }

        if (ContentSnapshotV4.HasDuplicateJsonKeys(bytes))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Delta JSON contains duplicate keys.");
        }

        ContentDeltaManifestV4? delta;
        try
        {
            delta = JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.ContentDeltaManifestV4);
        }
        catch (JsonException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Failed to parse delta JSON.", ex);
        }

        if (delta is null || delta.Upserts is null || delta.Tombstones is null)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Delta missing required fields.");
        }

        if (delta.SchemaVersion > SchemaVersion)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SchemaUnsupported, $"Unsupported delta schemaVersion {delta.SchemaVersion}.");
        }

        if (!string.Equals(delta.Format, ContentDeltaManifestV4.FormatName, StringComparison.Ordinal)
            || delta.SchemaVersion != SchemaVersion
            || delta.DeltaSeq != deltaRef.Seq
            || delta.Upserts.Count != deltaRef.UpsertCount
            || delta.Tombstones.Count != deltaRef.TombstoneCount)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.FormatInvalid, "Delta header/counts do not match deltaRef.");
        }

        if (!string.Equals(delta.LibraryId, expectedLibraryId, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.LibraryMismatch, "Delta libraryId mismatch.");
        }

        if (!string.Equals(delta.DeviceId, expectedDeviceId, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.DeviceMismatch, "Delta deviceId mismatch.");
        }

        if (!string.Equals(delta.KeyFingerprint, expectedKeyFingerprint, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.KeyFingerprintMismatch, "Delta keyFingerprint mismatch.");
        }

        ValidateDescriptors(delta.Upserts);
        ValidateTombstones(delta.Tombstones);

        var canonicalForHmac = CanonicalizeDelta(delta) with { Hmac = "" };
        var expectedHmac = session.ComputeSyncSemanticHash(
            DeltaHmacLabel,
            JsonSerializer.SerializeToUtf8Bytes(canonicalForHmac, SyncJsonContext.Default.ContentDeltaManifestV4));
        if (!string.Equals(expectedHmac, delta.Hmac, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.HmacInvalid, "Delta HMAC verification failed.");
        }

        return delta;
    }

    private static ContentDeltaManifestV4 CanonicalizeDelta(ContentDeltaManifestV4 delta) =>
        delta with
        {
            Upserts = delta.Upserts
                .OrderBy(d => d.ObjectType, StringComparer.Ordinal)
                .ThenBy(d => d.ObjectId, StringComparer.Ordinal)
                .ToList(),
            Tombstones = delta.Tombstones
                .OrderBy(t => t.ObjectType, StringComparer.Ordinal)
                .ThenBy(t => t.ObjectId, StringComparer.Ordinal)
                .ToList(),
        };

    // ---- Shared descriptor/tombstone validation ----

    private static void ValidateDescriptors(IReadOnlyList<ContentV4Descriptor> descriptors)
    {
        var seen = new HashSet<(string, string)>();
        foreach (var d in descriptors)
        {
            if (d is null
                || string.IsNullOrEmpty(d.ObjectId)
                || !ContentPackV4Paths.IsSemanticHash(d.SemanticHash)
                || !ContentPackV4Paths.IsCanonicalGuid(d.DeviceId)
                || !seen.Add((d.ObjectType, d.ObjectId))
                || !ContentPackV4Loc.ValidateForObjectType(d.ObjectType, d.Location))
            {
                throw new ManifestDeltaException(
                    ManifestDeltaErrorKind.FormatInvalid,
                    $"Invalid descriptor ({d?.ObjectType}, {d?.ObjectId}).");
            }
        }
    }

    private static void ValidateTombstones(IReadOnlyList<SyncTombstoneRecord> tombstones)
    {
        var seen = new HashSet<(string, string)>();
        foreach (var t in tombstones)
        {
            if (t is null
                || string.IsNullOrEmpty(t.ObjectType)
                || string.IsNullOrEmpty(t.ObjectId)
                || !seen.Add((t.ObjectType, t.ObjectId)))
            {
                throw new ManifestDeltaException(
                    ManifestDeltaErrorKind.FormatInvalid,
                    $"Invalid or duplicate tombstone ({t?.ObjectType}, {t?.ObjectId}).");
            }
        }
    }
}

/// <summary>Result of listing and reading a device root index.</summary>
public sealed record ContentRootReadResultV4(
    string DeviceId,
    ContentRootV4 Root,
    byte[] RawBytes,
    string Sha256);

/// <summary>
/// Transport boundary for V4 incremental manifest protocol (per-device roots,
/// immutable base manifests, immutable delta batches).
/// </summary>
public interface IManifestDeltaTransport
{
    Task<ContentV4LibraryMarker?> ReadLibraryMarkerAsync(CancellationToken cancellationToken = default);
    Task WriteLibraryMarkerCreateOnlyAsync(ContentV4LibraryMarker marker, CancellationToken cancellationToken = default);

    /// <summary>Overwrites library.json (key-material refresh) and read-back verifies the exact bytes.</summary>
    Task WriteLibraryMarkerAsync(ContentV4LibraryMarker marker, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListRootDeviceIdsAsync(CancellationToken cancellationToken = default);
    Task<ContentRootReadResultV4?> ReadRootAsync(
        string deviceId,
        string expectedLibraryId,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default);
    Task<ContentBaseManifestV4> ReadBaseAsync(
        string deviceId,
        ContentV4BaseRef baseRef,
        string expectedLibraryId,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default);
    Task<ContentDeltaManifestV4> ReadDeltaAsync(
        string deviceId,
        ContentV4DeltaRef deltaRef,
        string expectedLibraryId,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default);
    Task UploadImmutableBaseAndVerifyAsync(
        string deviceId,
        ContentV4BaseRef baseRef,
        byte[] compressedBytes,
        CancellationToken cancellationToken = default);
    Task UploadImmutableDeltaAndVerifyAsync(
        string deviceId,
        ContentV4DeltaRef deltaRef,
        byte[] bytes,
        CancellationToken cancellationToken = default);
    Task UploadRootAndVerifyAsync(
        string deviceId,
        byte[] rootBytes,
        string expectedSha256,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Production <see cref="IManifestDeltaTransport"/> over <see cref="IWebDavClient"/>.
/// Uses bounded streaming GET, content-addressed immutable PUT, and read-back verification.
/// </summary>
public sealed class ManifestDeltaTransportV4 : IManifestDeltaTransport
{
    private const string JsonContentType = "application/json";
    private const string GzipContentType = "application/gzip";

    private readonly IWebDavClient _client;
    private readonly ContentManifestV4Limits _limits;
    private readonly WebDavCollectionCache _collectionCache;

    public ManifestDeltaTransportV4(
        IWebDavClient client,
        ContentManifestV4Limits? limits = null,
        WebDavCollectionCache? collectionCache = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _limits = limits ?? ContentManifestV4Limits.Default;
        _collectionCache = collectionCache ?? new WebDavCollectionCache(client.ServerBindingFingerprint);
    }

    public async Task<ContentV4LibraryMarker?> ReadLibraryMarkerAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var got = await _client.GetBoundedAsync(
                ContentManifestV4Paths.LibraryMarkerPath, _limits.MaxLibraryMarkerBytes, cancellationToken)
                .ConfigureAwait(false);
            return ContentManifestV4.ParseAndValidateLibraryMarker(got.Content);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
        catch (WebDavSizeLimitException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "library.json exceeds limit.", ex);
        }
    }

    public async Task WriteLibraryMarkerCreateOnlyAsync(
        ContentV4LibraryMarker marker,
        CancellationToken cancellationToken = default)
    {
        var bytes = ContentManifestV4.SerializeLibraryMarker(marker);
        try
        {
            await ContentV4DavHelpers.PutWithCollectionRecoveryAsync(
                _client, _collectionCache, SyncLayout.Root,
                ContentManifestV4Paths.LibraryMarkerPath, bytes, WebDavWriteCondition.CreateOnly, JsonContentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Verify existing marker matches before accepting.
        }

        var readBack = await _client.GetBoundedAsync(
            ContentManifestV4Paths.LibraryMarkerPath, _limits.MaxLibraryMarkerBytes, cancellationToken)
            .ConfigureAwait(false);
        var expectedSha = SyncKeyDerivation.Sha256Hex(bytes);
        if (!string.Equals(SyncKeyDerivation.Sha256Hex(readBack.Content), expectedSha, StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.ReadBackMismatch, "library.json read-back mismatch.");
        }
    }

    public async Task WriteLibraryMarkerAsync(
        ContentV4LibraryMarker marker,
        CancellationToken cancellationToken = default)
    {
        var bytes = ContentManifestV4.SerializeLibraryMarker(marker);
        await ContentV4DavHelpers.PutWithCollectionRecoveryAsync(
            _client, _collectionCache, SyncLayout.Root,
            ContentManifestV4Paths.LibraryMarkerPath, bytes, WebDavWriteCondition.None, JsonContentType, cancellationToken)
            .ConfigureAwait(false);
        var readBack = await _client.GetBoundedAsync(
            ContentManifestV4Paths.LibraryMarkerPath, _limits.MaxLibraryMarkerBytes, cancellationToken)
            .ConfigureAwait(false);
        if (!string.Equals(
                SyncKeyDerivation.Sha256Hex(readBack.Content),
                SyncKeyDerivation.Sha256Hex(bytes),
                StringComparison.Ordinal))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.ReadBackMismatch, "library.json read-back mismatch.");
        }
    }

    public async Task<IReadOnlyList<string>> ListRootDeviceIdsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<WebDavResourceEntry> entries;
        try
        {
            entries = await _client.ListAsync(ContentManifestV4Paths.RootsDirectory, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return [];
        }

        var deviceIds = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.IsCollection || !entry.Name.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }

            var id = entry.Name[..^5];
            if (ContentPackV4Paths.IsCanonicalGuid(id))
            {
                deviceIds.Add(id);
            }
        }

        deviceIds.Sort(StringComparer.Ordinal);
        return deviceIds;
    }

    public async Task<ContentRootReadResultV4?> ReadRootAsync(
        string deviceId,
        string expectedLibraryId,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default)
    {
        var path = ContentManifestV4Paths.RootPath(deviceId);
        WebDavGetResult got;
        try
        {
            got = await _client.GetBoundedAsync(path, _limits.MaxRootBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
        catch (WebDavSizeLimitException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "Root exceeds max bytes.", ex);
        }

        var root = ContentManifestV4.ParseAndVerifyRoot(
            got.Content, expectedLibraryId, session.SyncKeyFingerprint, deviceId, session, _limits);
        return new ContentRootReadResultV4(deviceId, root, got.Content, SyncKeyDerivation.Sha256Hex(got.Content));
    }

    public async Task<ContentBaseManifestV4> ReadBaseAsync(
        string deviceId,
        ContentV4BaseRef baseRef,
        string expectedLibraryId,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default)
    {
        WebDavGetResult got;
        try
        {
            got = await _client.GetBoundedAsync(baseRef.Path, _limits.MaxBaseCompressedBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSizeLimitException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "Base exceeds max bytes.", ex);
        }

        return ContentManifestV4.DecodeAndVerifyBase(
            got.Content, baseRef, expectedLibraryId, session.SyncKeyFingerprint, deviceId, session, _limits);
    }

    public async Task<ContentDeltaManifestV4> ReadDeltaAsync(
        string deviceId,
        ContentV4DeltaRef deltaRef,
        string expectedLibraryId,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default)
    {
        WebDavGetResult got;
        try
        {
            got = await _client.GetBoundedAsync(deltaRef.Path, _limits.MaxDeltaBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSizeLimitException ex)
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.SizeLimitExceeded, "Delta exceeds max bytes.", ex);
        }

        return ContentManifestV4.DecodeAndVerifyDelta(
            got.Content, deltaRef, expectedLibraryId, session.SyncKeyFingerprint, deviceId, session, _limits);
    }

    public async Task UploadImmutableBaseAndVerifyAsync(
        string deviceId,
        ContentV4BaseRef baseRef,
        byte[] compressedBytes,
        CancellationToken cancellationToken = default)
    {
        var dir = ContentManifestV4Paths.BaseDeviceDirectory(deviceId);
        await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, dir, _collectionCache, cancellationToken)
            .ConfigureAwait(false);
        await UploadImmutableWithReadBackAsync(
            baseRef.Path, compressedBytes, baseRef.Sha256, _limits.MaxBaseCompressedBytes, GzipContentType, dir, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UploadImmutableDeltaAndVerifyAsync(
        string deviceId,
        ContentV4DeltaRef deltaRef,
        byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        var dir = ContentManifestV4Paths.DeltaDeviceDirectory(deviceId);
        await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, dir, _collectionCache, cancellationToken)
            .ConfigureAwait(false);
        await UploadImmutableWithReadBackAsync(
            deltaRef.Path, bytes, deltaRef.Sha256, _limits.MaxDeltaBytes, JsonContentType, dir, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task UploadRootAndVerifyAsync(
        string deviceId,
        byte[] rootBytes,
        string expectedSha256,
        CancellationToken cancellationToken = default)
    {
        var path = ContentManifestV4Paths.RootPath(deviceId);
        try
        {
            await ContentV4DavHelpers.PutWithCollectionRecoveryAsync(
                _client, _collectionCache, ContentManifestV4Paths.RootsDirectory,
                path, rootBytes, WebDavWriteCondition.None, JsonContentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NetworkError)
        {
            if (await VerifyReadBackAsync(path, rootBytes.Length, expectedSha256, _limits.MaxRootBytes, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            throw;
        }

        if (!await VerifyReadBackAsync(path, rootBytes.Length, expectedSha256, _limits.MaxRootBytes, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.ReadBackMismatch, "Root failed exact read-back verification.");
        }
    }

    private async Task UploadImmutableWithReadBackAsync(
        string path,
        byte[] bytes,
        string expectedSha256,
        int maxBytes,
        string contentType,
        string directoryPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await ContentV4DavHelpers.PutWithCollectionRecoveryAsync(
                _client, _collectionCache, directoryPath,
                path, bytes, WebDavWriteCondition.CreateOnly, contentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Immutable content-addressed path already exists; verify via read-back below.
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NetworkError)
        {
            if (await VerifyReadBackAsync(path, bytes.Length, expectedSha256, maxBytes, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            throw;
        }

        if (!await VerifyReadBackAsync(path, bytes.Length, expectedSha256, maxBytes, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new ManifestDeltaException(ManifestDeltaErrorKind.ReadBackMismatch, $"Immutable artifact failed read-back: {path}.");
        }
    }

    private async Task<bool> VerifyReadBackAsync(
        string path,
        int expectedLength,
        string expectedSha256,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            var got = await _client.GetBoundedAsync(path, maxBytes, cancellationToken).ConfigureAwait(false);
            return got.Content.Length == expectedLength
                   && string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), expectedSha256, StringComparison.Ordinal);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return false;
        }
        catch (WebDavSizeLimitException)
        {
            return false;
        }
    }
}
