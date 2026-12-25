using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Shiguang.Core.Sync;

/// <summary>
/// V4 content storage constants and safe path builder under
/// <c>shiguang-sync/content/v4/</c>. Never modifies or reads
/// V1–V3 paths or other business modules.
/// </summary>
public static class ContentPackV4Paths
{
    public const string RootPrefix = SyncLayout.Root + "/content/v4";
    public const string BodyPacksDirectory = RootPrefix + "/body/packs";
    public const string BodyEntriesDirectory = RootPrefix + "/body/entries";
    public const string BootstrapDirectory = RootPrefix + "/bootstrap";
    public const string BootstrapHeadsDirectory = BootstrapDirectory + "/heads";
    public const string BootstrapIndexesDirectory = BootstrapDirectory + "/indexes";
    public const string BootstrapPacksDirectory = BootstrapDirectory + "/packs";

    public static string PackPath(string packSha256)
    {
        EnsureLowerHex64(packSha256, nameof(packSha256));
        return $"{BodyPacksDirectory}/p-{packSha256}.bin";
    }

    public static string EntryPath(string entrySha256)
    {
        EnsureLowerHex64(entrySha256, nameof(entrySha256));
        return $"{BodyEntriesDirectory}/e-{entrySha256}.bin";
    }

    public static string SnapHeadPath(string deviceId)
    {
        EnsureCanonicalDeviceId(deviceId, nameof(deviceId));
        return $"{BootstrapHeadsDirectory}/{deviceId}.json";
    }

    public static string SnapIndexPath(string indexSha256)
    {
        EnsureLowerHex64(indexSha256, nameof(indexSha256));
        return $"{BootstrapIndexesDirectory}/i-{indexSha256}.json.gz";
    }

    public static string SnapPackPath(string packSha256)
    {
        EnsureLowerHex64(packSha256, nameof(packSha256));
        return $"{BootstrapPacksDirectory}/s-{packSha256}.bin";
    }

    public static bool IsLowerHex64(ReadOnlySpan<char> value) =>
        value.Length == 64 && DiarySnapshot.IsLowerHex(value);

    public static bool IsCanonicalGuid(string? value) =>
        value is { Length: 36 }
        && Guid.TryParseExact(value, "D", out var guid)
        && guid != Guid.Empty
        && string.Equals(value, guid.ToString("D").ToLowerInvariant(), StringComparison.Ordinal);

    public static bool IsSemanticHash(string? value)
    {
        if (value is not { Length: 43 })
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
                or (>= '0' and <= '9') or '-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsSupportedBodyType(string? objectType) =>
        objectType is SyncObjectType.Entry or SyncObjectType.Template;

    public static bool IsInlineObjectType(string? objectType) =>
        objectType is SyncObjectType.Category or SyncObjectType.Directory
            or SyncObjectType.Book or SyncObjectType.Setting;

    public static bool IsSafeRelativePath(string? path, string expectedDirectoryPrefix)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(expectedDirectoryPrefix))
        {
            return false;
        }

        if (path[0] == '/' || path.Contains('\\') || path.Contains("://", StringComparison.Ordinal)
            || path.Contains('?') || path.Contains('#'))
        {
            return false;
        }

        foreach (var c in path)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        var prefix = expectedDirectoryPrefix.EndsWith('/')
            ? expectedDirectoryPrefix
            : expectedDirectoryPrefix + "/";
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidPackPath(string? path, out string sha256)
    {
        sha256 = "";
        if (!IsSafeRelativePath(path, BodyPacksDirectory))
        {
            return false;
        }

        var fileName = path!.AsSpan(BodyPacksDirectory.Length + 1);
        if (fileName.Length != 70 || fileName.IndexOf('/') >= 0
            || !fileName.StartsWith("p-", StringComparison.Ordinal)
            || !fileName.EndsWith(".bin", StringComparison.Ordinal))
        {
            return false;
        }

        var hex = fileName.Slice(2, 64);
        if (!IsLowerHex64(hex))
        {
            return false;
        }

        sha256 = hex.ToString();
        return true;
    }

    public static bool IsValidEntryPath(string? path, out string sha256)
    {
        sha256 = "";
        if (!IsSafeRelativePath(path, BodyEntriesDirectory))
        {
            return false;
        }

        var fileName = path!.AsSpan(BodyEntriesDirectory.Length + 1);
        if (fileName.Length != 70 || fileName.IndexOf('/') >= 0
            || !fileName.StartsWith("e-", StringComparison.Ordinal)
            || !fileName.EndsWith(".bin", StringComparison.Ordinal))
        {
            return false;
        }

        var hex = fileName.Slice(2, 64);
        if (!IsLowerHex64(hex))
        {
            return false;
        }

        sha256 = hex.ToString();
        return true;
    }

    public static bool IsValidSnapIndexPath(string? path, out string sha256)
    {
        sha256 = "";
        if (!IsSafeRelativePath(path, BootstrapIndexesDirectory))
        {
            return false;
        }

        var fileName = path!.AsSpan(BootstrapIndexesDirectory.Length + 1);
        if (fileName.Length != 74 || fileName.IndexOf('/') >= 0
            || !fileName.StartsWith("i-", StringComparison.Ordinal)
            || !fileName.EndsWith(".json.gz", StringComparison.Ordinal))
        {
            return false;
        }

        var hex = fileName.Slice(2, 64);
        if (!IsLowerHex64(hex))
        {
            return false;
        }

        sha256 = hex.ToString();
        return true;
    }

    public static bool IsValidSnapPackPath(string? path, out string sha256)
    {
        sha256 = "";
        if (!IsSafeRelativePath(path, BootstrapPacksDirectory))
        {
            return false;
        }

        var fileName = path!.AsSpan(BootstrapPacksDirectory.Length + 1);
        if (fileName.Length != 70 || fileName.IndexOf('/') >= 0
            || !fileName.StartsWith("s-", StringComparison.Ordinal)
            || !fileName.EndsWith(".bin", StringComparison.Ordinal))
        {
            return false;
        }

        var hex = fileName.Slice(2, 64);
        if (!IsLowerHex64(hex))
        {
            return false;
        }

        sha256 = hex.ToString();
        return true;
    }

    private static void EnsureLowerHex64(string value, string paramName)
    {
        if (!IsLowerHex64(value))
        {
            throw new ArgumentException(
                "Expected a 64-character lowercase hex SHA-256 string.", paramName);
        }
    }

    private static void EnsureCanonicalDeviceId(string value, string paramName)
    {
        if (!IsCanonicalGuid(value))
        {
            throw new ArgumentException(
                "Expected a non-empty lowercase UUID string in 'D' format.", paramName);
        }
    }
}

/// <summary>
/// V4 descriptor <c>loc</c> contract (§6.2). Entries and templates
/// MUST carry a valid <c>loc</c>; inline small objects MUST NOT.
/// Changing <c>loc</c> does not alter <c>semanticHash</c>, author,
/// ancestors, timestamps, or publish order.
/// </summary>
public sealed record ContentPackV4Loc
{
    public const string KindEntry = "entry";
    public const string KindPack = "pack";

    [JsonPropertyName("k")] public string Kind { get; init; } = "";
    [JsonPropertyName("pack")] public string? PackSha256 { get; init; }
    [JsonPropertyName("off")] public int? Offset { get; init; }
    [JsonPropertyName("len")] public int Length { get; init; }
    [JsonPropertyName("sha")] public string PayloadSha256 { get; init; } = "";

    public static ContentPackV4Loc ForStandalone(string payloadSha256, int length) => new()
    {
        Kind = KindEntry,
        Length = length,
        PayloadSha256 = payloadSha256,
    };

    public static ContentPackV4Loc ForPackEntry(
        string packSha256, int offset, int length, string payloadSha256) => new()
    {
        Kind = KindPack,
        PackSha256 = packSha256,
        Offset = offset,
        Length = length,
        PayloadSha256 = payloadSha256,
    };

    public bool IsWellFormed()
    {
        if (!ContentPackV4Paths.IsLowerHex64(PayloadSha256) || Length <= 0)
        {
            return false;
        }

        return Kind switch
        {
            KindEntry => PackSha256 is null
                && Offset is null
                && Length <= ContentPackV4Format.MaxStandaloneBytes,
            KindPack => ContentPackV4Paths.IsLowerHex64(PackSha256)
                && Offset is >= ContentPackV4Format.MinFirstEntryPayloadOffset
                && Length <= ContentPackV4Format.MaxPackBytes
                && (long)Offset.Value + Length + ContentPackV4Format.PayloadTrailerBytes
                    <= ContentPackV4Format.MaxPackBytes,
            _ => false,
        };
    }

    public static bool ValidateForObjectType(string objectType, ContentPackV4Loc? loc)
    {
        if (ContentPackV4Paths.IsSupportedBodyType(objectType))
        {
            return loc is not null && loc.IsWellFormed();
        }

        if (ContentPackV4Paths.IsInlineObjectType(objectType))
        {
            return loc is null;
        }

        return false;
    }

    public string ResolveRemotePath() => Kind switch
    {
        KindEntry => ContentPackV4Paths.EntryPath(PayloadSha256),
        KindPack => ContentPackV4Paths.PackPath(PackSha256 ?? ""),
        _ => throw new ContentPackException(
            ContentPackErrorKind.InvalidLocation, "Unsupported loc kind."),
    };
}

/// <summary>One parsed entry header and payload slice location inside a pack.</summary>
public readonly record struct ContentPackEntrySpan(
    string ObjectType,
    string ObjectId,
    string SemanticHash,
    int PayloadOffset,
    int PayloadLength,
    string PayloadSha256);

/// <summary>
/// Authoritative V4 binary pack codec (<c>SGPACK01</c>).
/// Separate magic from disposable snapshot packs (<c>SGSNAP01</c>)
/// so the two formats can never be confused.
/// </summary>
public static class ContentPackV4Format
{
    public const int HeaderBytes = 12; // 8 magic + 4 entryCount
    public const int PayloadTrailerBytes = 32; // raw SHA-256 of payload
    public const int MinFirstEntryPayloadOffset = HeaderBytes + 1 + 5 + 1 + 36 + 1 + 43 + 4; // 103

    public const int TargetPackBytes = 4 * 1024 * 1024;
    public const int MaxPackBytes = 8 * 1024 * 1024;
    public const int MaxEntriesPerPack = 2000;
    public const int MaxStandaloneBytes = 16 * 1024 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    public static ReadOnlySpan<byte> PackMagic => "SGPACK01"u8;
    public static ReadOnlySpan<byte> SnapshotMagic => "SGSNAP01"u8;

    /// <summary>Exact encoded frame byte count (excluding the 12-byte pack header).</summary>
    public static long ComputeFrameBytes(string objectType, string objectId, string semanticHash, int payloadLength)
    {
        var typeLen = StrictUtf8.GetByteCount(objectType);
        var idLen = StrictUtf8.GetByteCount(objectId);
        var hashLen = StrictUtf8.GetByteCount(semanticHash);
        return 1L + typeLen + 1L + idLen + 1L + hashLen + 4L + payloadLength + PayloadTrailerBytes;
    }

    public static bool CanFitInSinglePack(ContentPackInput item, int maxPackBytes = MaxPackBytes)
    {
        if (!IsValidInput(item, out _))
        {
            return false;
        }

        var total = HeaderBytes + ComputeFrameBytes(
            item.ObjectType, item.ObjectId, item.SemanticHash, item.Payload.Length);
        return total <= maxPackBytes;
    }

    /// <summary>
    /// Builds a deterministic <c>SGPACK01</c> pack sorted by
    /// <c>(ObjectType, ObjectId)</c>. Returns exact bytes, SHA-256
    /// of the whole pack, and exact <c>loc</c> entries pointing to
    /// each payload's absolute byte offset.
    /// </summary>
    public static ContentPackBuildOutput BuildPack(IReadOnlyList<ContentPackInput> items) =>
        BuildWithMagic(items, PackMagic, MaxPackBytes, MaxEntriesPerPack);

    /// <summary>
    /// Builds a deterministic <c>SGSNAP01</c> snapshot pack with the
    /// exact same frame layout and a distinct magic tag so snapshot
    /// and authoritative packs can never be confused.
    /// </summary>
    public static ContentPackBuildOutput BuildSnapshotPack(IReadOnlyList<ContentPackInput> items) =>
        BuildWithMagic(items, SnapshotMagic, MaxPackBytes, MaxEntriesPerPack);

    private static ContentPackBuildOutput BuildWithMagic(
        IReadOnlyList<ContentPackInput> items,
        ReadOnlySpan<byte> magic,
        int maxPackBytes,
        int maxEntries)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ContentPackException(
                ContentPackErrorKind.EmptyPack, "A content pack must contain at least 1 entry.");
        }

        if (items.Count > maxEntries)
        {
            throw new ContentPackException(
                ContentPackErrorKind.SizeLimitExceeded,
                $"Pack entry count {items.Count} exceeds limit {maxEntries}.");
        }

        var sorted = new List<ContentPackInput>(items.Count);
        foreach (var item in items)
        {
            if (!IsValidInput(item, out var reason))
            {
                throw new ContentPackException(ContentPackErrorKind.InvalidInput, reason);
            }

            sorted.Add(item);
        }

        sorted.Sort(static (a, b) =>
        {
            var c = string.CompareOrdinal(a.ObjectType, b.ObjectType);
            return c != 0 ? c : string.CompareOrdinal(a.ObjectId, b.ObjectId);
        });

        // Pre-validate duplicate keys and exact total byte size before allocating.
        long totalBytes = HeaderBytes;
        for (var i = 0; i < sorted.Count; i++)
        {
            var item = sorted[i];
            if (i > 0
                && string.Equals(sorted[i - 1].ObjectType, item.ObjectType, StringComparison.Ordinal)
                && string.Equals(sorted[i - 1].ObjectId, item.ObjectId, StringComparison.Ordinal))
            {
                throw new ContentPackException(
                    ContentPackErrorKind.DuplicateKey,
                    $"Duplicate key ({item.ObjectType}, {item.ObjectId}) in pack.");
            }

            totalBytes += ComputeFrameBytes(
                item.ObjectType, item.ObjectId, item.SemanticHash, item.Payload.Length);
            if (totalBytes > maxPackBytes)
            {
                throw new ContentPackException(
                    ContentPackErrorKind.SizeLimitExceeded,
                    $"Encoded pack size exceeds hard limit {maxPackBytes} bytes.");
            }
        }

        var buffer = new byte[(int)totalBytes];
        magic.CopyTo(buffer);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(8, 4), sorted.Count);

        var offset = HeaderBytes;
        var entries = new List<ContentPackEntrySpan>(sorted.Count);
        Span<byte> shaRaw = stackalloc byte[PayloadTrailerBytes];

        foreach (var item in sorted)
        {
            WriteShortAscii(buffer, ref offset, item.ObjectType);
            WriteShortAscii(buffer, ref offset, item.ObjectId);
            WriteShortAscii(buffer, ref offset, item.SemanticHash);
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(offset, 4), item.Payload.Length);
            offset += 4;

            var payloadOffset = offset;
            item.Payload.Span.CopyTo(buffer.AsSpan(offset, item.Payload.Length));
            offset += item.Payload.Length;

            SHA256.HashData(item.Payload.Span, shaRaw);
            shaRaw.CopyTo(buffer.AsSpan(offset, PayloadTrailerBytes));
            offset += PayloadTrailerBytes;

            var payloadSha = Convert.ToHexString(shaRaw).ToLowerInvariant();
            entries.Add(new ContentPackEntrySpan(
                item.ObjectType,
                item.ObjectId,
                item.SemanticHash,
                payloadOffset,
                item.Payload.Length,
                payloadSha));
        }

        if (offset != buffer.Length)
        {
            throw new InvalidOperationException("Pack encoding length mismatch.");
        }

        var packSha256 = SyncKeyDerivation.Sha256Hex(buffer);
        return new ContentPackBuildOutput(buffer, packSha256, entries);
    }

    /// <summary>Parses and strictly validates an authoritative <c>SGPACK01</c> pack.</summary>
    public static bool TryParsePack(
        ReadOnlySpan<byte> pack,
        out List<ContentPackEntrySpan> entries,
        out ContentPackErrorKind error) =>
        TryParseWithMagic(pack, PackMagic, MaxPackBytes, MaxEntriesPerPack, out entries, out error);

    /// <summary>Parses and strictly validates a disposable <c>SGSNAP01</c> snapshot pack.</summary>
    public static bool TryParseSnapshotPack(
        ReadOnlySpan<byte> pack,
        out List<ContentPackEntrySpan> entries,
        out ContentPackErrorKind error) =>
        TryParseWithMagic(pack, SnapshotMagic, MaxPackBytes, MaxEntriesPerPack, out entries, out error);

    /// <summary>
    /// Verifies that a <see cref="ContentPackV4Loc"/> slice points to the
    /// exact payload bytes of the specified object inside an already-fetched pack.
    /// Rejects offsets targeting headers, trailers, adjacent records, or wrong hashes.
    /// </summary>
    public static bool TryReadVerifiedSlice(
        ReadOnlySpan<byte> pack,
        ContentPackV4Loc loc,
        string expectedObjectType,
        string expectedObjectId,
        string expectedSemanticHash,
        out ReadOnlySpan<byte> payload,
        out ContentPackErrorKind error) =>
        TryReadVerifiedSliceWithMagic(
            pack, PackMagic, loc, expectedObjectType, expectedObjectId, expectedSemanticHash,
            out payload, out error);

    /// <summary>
    /// Verifies that a snapshot slice points to the exact payload bytes of
    /// the specified object inside an already-fetched <c>SGSNAP01</c> pack.
    /// </summary>
    public static bool TryReadVerifiedSnapshotSlice(
        ReadOnlySpan<byte> pack,
        int payloadOffset,
        int payloadLength,
        string payloadSha256,
        string expectedObjectType,
        string expectedObjectId,
        string expectedSemanticHash,
        out ReadOnlySpan<byte> payload,
        out ContentPackErrorKind error)
    {
        var loc = ContentPackV4Loc.ForPackEntry(
            new string('0', 64), payloadOffset, payloadLength, payloadSha256);
        return TryReadVerifiedSliceWithMagic(
            pack, SnapshotMagic, loc, expectedObjectType, expectedObjectId, expectedSemanticHash,
            out payload, out error);
    }

    private static bool TryReadVerifiedSliceWithMagic(
        ReadOnlySpan<byte> pack,
        ReadOnlySpan<byte> expectedMagic,
        ContentPackV4Loc loc,
        string expectedObjectType,
        string expectedObjectId,
        string expectedSemanticHash,
        out ReadOnlySpan<byte> payload,
        out ContentPackErrorKind error)
    {
        payload = default;
        if (loc.Kind != ContentPackV4Loc.KindPack || !loc.IsWellFormed()
            || !ContentPackV4Paths.IsSupportedBodyType(expectedObjectType)
            || !ContentPackV4Paths.IsCanonicalGuid(expectedObjectId)
            || !ContentPackV4Paths.IsSemanticHash(expectedSemanticHash))
        {
            error = ContentPackErrorKind.InvalidLocation;
            return false;
        }

        if (!TryParseWithMagic(pack, expectedMagic, MaxPackBytes, MaxEntriesPerPack, out var entries, out error))
        {
            return false;
        }

        foreach (var entry in entries)
        {
            if (entry.PayloadOffset == loc.Offset!.Value
                && entry.PayloadLength == loc.Length)
            {
                if (!string.Equals(entry.ObjectType, expectedObjectType, StringComparison.Ordinal)
                    || !string.Equals(entry.ObjectId, expectedObjectId, StringComparison.Ordinal)
                    || !string.Equals(entry.SemanticHash, expectedSemanticHash, StringComparison.Ordinal)
                    || !string.Equals(entry.PayloadSha256, loc.PayloadSha256, StringComparison.Ordinal))
                {
                    error = ContentPackErrorKind.WrongObject;
                    return false;
                }

                payload = pack.Slice(entry.PayloadOffset, entry.PayloadLength);
                error = ContentPackErrorKind.None;
                return true;
            }
        }

        error = ContentPackErrorKind.InvalidLocation;
        return false;
    }

    private static bool TryParseWithMagic(
        ReadOnlySpan<byte> pack,
        ReadOnlySpan<byte> expectedMagic,
        int maxPackBytes,
        int maxEntries,
        out List<ContentPackEntrySpan> entries,
        out ContentPackErrorKind error)
    {
        entries = [];
        if (pack.Length < HeaderBytes)
        {
            error = ContentPackErrorKind.Truncated;
            return false;
        }

        if (pack.Length > maxPackBytes)
        {
            error = ContentPackErrorKind.SizeLimitExceeded;
            return false;
        }

        if (!pack[..expectedMagic.Length].SequenceEqual(expectedMagic))
        {
            error = ContentPackErrorKind.InvalidMagic;
            return false;
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(pack.Slice(8, 4));
        if (count <= 0 || count > maxEntries)
        {
            error = count == 0 ? ContentPackErrorKind.EmptyPack : ContentPackErrorKind.InvalidCount;
            return false;
        }

        var list = new List<ContentPackEntrySpan>(Math.Min(count, 256));
        var seen = new HashSet<(string, string)>();
        var offset = HeaderBytes;
        Span<byte> computedSha = stackalloc byte[PayloadTrailerBytes];

        for (var i = 0; i < count; i++)
        {
            if (!TryReadStrictShortString(pack, ref offset, out var type, out error)
                || !TryReadStrictShortString(pack, ref offset, out var id, out error)
                || !TryReadStrictShortString(pack, ref offset, out var hash, out error))
            {
                return false;
            }

            if (!ContentPackV4Paths.IsSupportedBodyType(type)
                || !ContentPackV4Paths.IsCanonicalGuid(id)
                || !ContentPackV4Paths.IsSemanticHash(hash))
            {
                error = ContentPackErrorKind.InvalidInput;
                return false;
            }

            if (offset > pack.Length - 4)
            {
                error = ContentPackErrorKind.Truncated;
                return false;
            }

            var payloadLen = BinaryPrimitives.ReadInt32LittleEndian(pack.Slice(offset, 4));
            offset += 4;
            if (payloadLen <= 0 || payloadLen > maxPackBytes)
            {
                error = ContentPackErrorKind.InvalidLength;
                return false;
            }

            // Overflow-safe remaining-length check before slicing.
            if (pack.Length - offset < (long)payloadLen + PayloadTrailerBytes)
            {
                error = ContentPackErrorKind.Truncated;
                return false;
            }

            var payloadOffset = offset;
            var payload = pack.Slice(offset, payloadLen);
            offset += payloadLen;
            var trailer = pack.Slice(offset, PayloadTrailerBytes);
            offset += PayloadTrailerBytes;

            SHA256.HashData(payload, computedSha);
            if (!CryptographicOperations.FixedTimeEquals(computedSha, trailer))
            {
                error = ContentPackErrorKind.HashMismatch;
                return false;
            }

            if (!seen.Add((type, id)))
            {
                error = ContentPackErrorKind.DuplicateKey;
                return false;
            }

            list.Add(new ContentPackEntrySpan(
                type,
                id,
                hash,
                payloadOffset,
                payloadLen,
                Convert.ToHexString(computedSha).ToLowerInvariant()));
        }

        if (offset != pack.Length)
        {
            error = ContentPackErrorKind.TrailingBytes;
            return false;
        }

        entries = list;
        error = ContentPackErrorKind.None;
        return true;
    }

    public static bool IsValidInput(ContentPackInput item, out string reason)
    {
        if (!ContentPackV4Paths.IsSupportedBodyType(item.ObjectType))
        {
            reason = "Unsupported object type; only 'entry' and 'template' are valid body objects.";
            return false;
        }

        if (!ContentPackV4Paths.IsCanonicalGuid(item.ObjectId))
        {
            reason = "ObjectId must be a non-empty lowercase UUID in 'D' format.";
            return false;
        }

        if (!ContentPackV4Paths.IsSemanticHash(item.SemanticHash))
        {
            reason = "SemanticHash must be a 43-character base64url string.";
            return false;
        }

        if (item.Payload.IsEmpty)
        {
            reason = "Encrypted payload must be non-empty.";
            return false;
        }

        if (item.Payload.Length > MaxStandaloneBytes)
        {
            reason = $"Encrypted payload exceeds standalone hard limit ({MaxStandaloneBytes} bytes).";
            return false;
        }

        reason = "";
        return true;
    }

    private static void WriteShortAscii(byte[] buffer, ref int offset, string value)
    {
        var byteCount = StrictUtf8.GetByteCount(value);
        if (byteCount is <= 0 or > byte.MaxValue)
        {
            throw new ContentPackException(
                ContentPackErrorKind.InvalidInput, "Short string length out of range.");
        }

        buffer[offset++] = (byte)byteCount;
        offset += StrictUtf8.GetBytes(value, buffer.AsSpan(offset, byteCount));
    }

    private static bool TryReadStrictShortString(
        ReadOnlySpan<byte> data,
        ref int offset,
        out string value,
        out ContentPackErrorKind error)
    {
        value = "";
        if (offset >= data.Length)
        {
            error = ContentPackErrorKind.Truncated;
            return false;
        }

        var len = data[offset++];
        if (len == 0 || data.Length - offset < len)
        {
            error = ContentPackErrorKind.Truncated;
            return false;
        }

        try
        {
            value = StrictUtf8.GetString(data.Slice(offset, len));
            offset += len;
            error = ContentPackErrorKind.None;
            return true;
        }
        catch (DecoderFallbackException)
        {
            error = ContentPackErrorKind.InvalidEncoding;
            return false;
        }
    }
}

public enum ContentPackErrorKind
{
    None,
    EmptyPack,
    InvalidMagic,
    InvalidCount,
    InvalidLength,
    InvalidEncoding,
    InvalidInput,
    InvalidLocation,
    DuplicateKey,
    Truncated,
    TrailingBytes,
    HashMismatch,
    WrongObject,
    SizeLimitExceeded,
    Missing,
    ReadBackMismatch,
    ConflictExistingMismatch,
}

public enum ContentPackConfirmationState
{
    PendingUpload,
    Confirmed,
}

public sealed class ContentPackException(ContentPackErrorKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public ContentPackErrorKind Kind { get; } = kind;
}

/// <summary>One validated encrypted body version input (raw ciphertext bytes verbatim).</summary>
public sealed record ContentPackInput(
    string ObjectType,
    string ObjectId,
    string SemanticHash,
    ReadOnlyMemory<byte> Payload);

public sealed record ContentPackBuildOutput(
    byte[] PackBytes,
    string PackSha256,
    IReadOnlyList<ContentPackEntrySpan> Entries);

/// <summary>One physical pack or standalone file prepared for upload/replay.</summary>
public sealed record ContentPackUploadArtifact(
    string RemotePath,
    string Sha256,
    byte[] Bytes,
    bool IsPack);

public sealed record ContentPackPreparedItem(
    string ObjectType,
    string ObjectId,
    string SemanticHash,
    ContentPackV4Loc Location,
    ContentPackConfirmationState State);

public sealed record ContentPackPreparedBatch(
    IReadOnlyList<ContentPackUploadArtifact> Artifacts,
    IReadOnlyList<ContentPackPreparedItem> Items);

public sealed record ContentPackReadRequest(
    string ObjectType,
    string ObjectId,
    string SemanticHash,
    ContentPackV4Loc Location);

public sealed record ContentPackReadResult(
    ContentPackReadRequest Request,
    bool Succeeded,
    byte[]? Payload,
    ContentPackErrorKind Error,
    string? DiagnosticDetail = null);

/// <summary>
/// Thread-safe per-binding cache of confirmed remote WebDAV collections.
/// Coalesces concurrent first-time MKCOL calls and supports targeted
/// invalidation when a server reports 404/409 (directory vanished) or on rebind.
/// </summary>
public sealed class WebDavCollectionCache
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _confirmed =
        new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _inflight =
        new(StringComparer.Ordinal);

    public string BindingKey { get; }

    public WebDavCollectionCache(string bindingKey = "")
    {
        BindingKey = bindingKey ?? "";
    }

    public bool IsConfirmed(string path) => _confirmed.ContainsKey(path);

    public async Task EnsureDirectoryAsync(
        IWebDavClient client,
        string directoryPath,
        CancellationToken cancellationToken)
    {
        var parts = directoryPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "";
        foreach (var part in parts)
        {
            current = current.Length == 0 ? part : $"{current}/{part}";
            if (_confirmed.ContainsKey(current))
            {
                continue;
            }

            var gate = _inflight.GetOrAdd(current, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_confirmed.ContainsKey(current))
                {
                    continue;
                }

                await client.CreateCollectionAsync(current, cancellationToken).ConfigureAwait(false);
                _confirmed[current] = 1;
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>Invalidates a directory and all its descendants (e.g. after 404/409 on PUT).</summary>
    public void InvalidatePrefix(string directoryPath)
    {
        var normalized = directoryPath.Trim('/');
        if (normalized.Length == 0)
        {
            _confirmed.Clear();
            return;
        }

        // Remove the directory itself and any nested paths or parents that could be gone.
        var parts = normalized.Split('/');
        var cur = "";
        foreach (var p in parts)
        {
            cur = cur.Length == 0 ? p : $"{cur}/{p}";
            _confirmed.TryRemove(cur, out _);
        }

        var prefix = normalized + "/";
        foreach (var key in _confirmed.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal))
            {
                _confirmed.TryRemove(key, out _);
            }
        }
    }

    public void Clear() => _confirmed.Clear();
}

/// <summary>
/// Shared V4 WebDAV helpers. Relies on <see cref="IWebDavClient.CreateCollectionAsync"/>
/// semantics (2xx and 405 already-exists succeed); never blindly swallows
/// 400, 401, 403, 404, 409, 412, 423, 429, 5xx, network or cancel errors.
/// </summary>
internal static class ContentV4DavHelpers
{
    public static Task EnsureCollectionChainAsync(
        IWebDavClient client,
        string directoryPath,
        WebDavCollectionCache cache,
        CancellationToken cancellationToken) =>
        cache.EnsureDirectoryAsync(client, directoryPath, cancellationToken);

    public static async Task EnsureCollectionChainAsync(
        IWebDavClient client,
        string directoryPath,
        HashSet<string> ensured,
        CancellationToken cancellationToken)
    {
        var parts = directoryPath.Split('/');
        var current = "";
        foreach (var part in parts)
        {
            current = current.Length == 0 ? part : $"{current}/{part}";
            if (!ensured.Add(current))
            {
                continue;
            }

            await client.CreateCollectionAsync(current, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Runs a PUT; if the server rejects with 404/409 indicating a missing
    /// parent collection, invalidates that prefix in the cache, re-ensures
    /// the collection chain once, and retries the PUT.
    /// </summary>
    public static async Task<WebDavPutResult> PutWithCollectionRecoveryAsync(
        IWebDavClient client,
        WebDavCollectionCache cache,
        string directoryPath,
        string remotePath,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string contentType,
        CancellationToken cancellationToken)
    {
        await cache.EnsureDirectoryAsync(client, directoryPath, cancellationToken).ConfigureAwait(false);
        try
        {
            return await client.PutAsync(remotePath, content, condition, contentType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.StatusCode is 404 or 409)
        {
            cache.InvalidatePrefix(directoryPath);
            await cache.EnsureDirectoryAsync(client, directoryPath, cancellationToken).ConfigureAwait(false);
            return await client.PutAsync(remotePath, content, condition, contentType, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Production V4 content pack store boundary (<c>IContentPackStore</c>).
/// Operates exclusively on already-encrypted raw payload bytes and
/// distinguishes pending upload artifacts from read-back-confirmed locations.
/// </summary>
public interface IContentPackStore
{
    /// <summary>
    /// Deterministically splits batch imports into <c>SGPACK01</c> packs
    /// (4 MiB target, 8 MiB hard cap, 2000 entries max) and standalone files
    /// (≤16 MiB) for entries whose framed size exceeds 8 MiB.
    /// </summary>
    ContentPackPreparedBatch PrepareBatch(
        IReadOnlyList<ContentPackInput> items,
        int targetPackBytes = ContentPackV4Format.TargetPackBytes,
        int maxPackBytes = ContentPackV4Format.MaxPackBytes,
        int maxEntriesPerPack = ContentPackV4Format.MaxEntriesPerPack);

    /// <summary>Prepares a single daily independent encrypted version file.</summary>
    ContentPackPreparedBatch PrepareStandalone(ContentPackInput item);

    /// <summary>
    /// Freezes and cross-validates every artifact, item, and slice location
    /// before issuing any remote request. Uploads all artifacts (or replays
    /// exact bytes on retry), read-back verifies length, SHA-256 and structure,
    /// and returns newly constructed confirmed records.
    /// <para>
    /// Note on standalone (<c>e-*.bin</c>) files: raw ciphertext bytes prove
    /// path, length and SHA-256 only; they cannot cryptographically prove
    /// <c>(ObjectType, ObjectId, SemanticHash)</c> without decryption. That
    /// semantic binding must come from <see cref="PrepareStandalone"/> /
    /// <see cref="PrepareBatch"/> or S4-C's verified staging intent record.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<ContentPackPreparedItem>> UploadAndConfirmAsync(
        ContentPackPreparedBatch batch,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Batch-reads objects using a bounded worker pool with per-pack
    /// deduplication (each pack fetched and parsed at most once) and bounded
    /// response memory budget. Throws <see cref="ContentPackException"/>
    /// with <see cref="ContentPackErrorKind.SizeLimitExceeded"/> if cumulative
    /// returned payload bytes exceed <paramref name="maxTotalResponseBytes"/>.
    /// </summary>
    Task<IReadOnlyList<ContentPackReadResult>> ReadObjectsAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        int maxConcurrency = 4,
        int maxCachedPacks = 2,
        CancellationToken cancellationToken = default) =>
        ReadObjectsWithBudgetAsync(
            requests, maxConcurrency, maxCachedPacks,
            ContentPackStoreV4.DefaultMaxTotalResponseBytes, cancellationToken);

    /// <summary>
    /// Bounded-memory streaming/callback batch read for large catch-up flows
    /// (S4-C). Each physical pack is fetched and parsed once, and each result
    /// is handed immediately to <paramref name="onResult"/> so callers never
    /// have to retain the entire library's ciphertext in memory.
    /// </summary>
    Task ReadObjectsStreamingAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        Func<ContentPackReadResult, CancellationToken, ValueTask> onResult,
        int maxConcurrency = 4,
        int maxCachedPacks = 2,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ContentPackReadResult>> ReadObjectsWithBudgetAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        int maxConcurrency,
        int maxCachedPacks,
        long maxTotalResponseBytes,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Production implementation of <see cref="IContentPackStore"/> over
/// <see cref="IWebDavClient"/>. Never depends on strong ETags, conditional
/// PUT or atomic MOVE; every upload is confirmed by content-addressed read-back.
/// </summary>
public sealed class ContentPackStoreV4 : IContentPackStore
{
    public const long DefaultMaxTotalResponseBytes = 128L * 1024 * 1024;

    private const string BinaryContentType = "application/octet-stream";
    private readonly IWebDavClient _client;
    private readonly WebDavCollectionCache _collectionCache;

    public ContentPackStoreV4(IWebDavClient client, WebDavCollectionCache? collectionCache = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _collectionCache = collectionCache ?? new WebDavCollectionCache(client.ServerBindingFingerprint);
    }

    /// <summary>
    /// Recovery fast path: (remotePath, sha256) pairs the engine
    /// already verified byte-for-byte on the server while
    /// reconciling a crashed commit intent. Uploading them again
    /// would waste the request budget (and on servers that ignore
    /// If-None-Match, re-send the bytes), so they are confirmed
    /// without a PUT or a second read-back. The verification
    /// itself happened in this process, this round.
    /// </summary>
    public Func<string, string, bool>? AlreadyVerifiedRemote { get; set; }

    public ContentPackPreparedBatch PrepareBatch(
        IReadOnlyList<ContentPackInput> items,
        int targetPackBytes = ContentPackV4Format.TargetPackBytes,
        int maxPackBytes = ContentPackV4Format.MaxPackBytes,
        int maxEntriesPerPack = ContentPackV4Format.MaxEntriesPerPack)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return new ContentPackPreparedBatch([], []);
        }

        if (targetPackBytes <= ContentPackV4Format.HeaderBytes
            || maxPackBytes > ContentPackV4Format.MaxPackBytes
            || targetPackBytes > maxPackBytes
            || maxEntriesPerPack is <= 0 or > ContentPackV4Format.MaxEntriesPerPack)
        {
            throw new ArgumentOutOfRangeException(nameof(targetPackBytes), "Invalid pack sizing limits.");
        }

        var sorted = new List<ContentPackInput>(items.Count);
        foreach (var item in items)
        {
            if (!ContentPackV4Format.IsValidInput(item, out var reason))
            {
                throw new ContentPackException(
                    item.Payload.Length > ContentPackV4Format.MaxStandaloneBytes
                        ? ContentPackErrorKind.SizeLimitExceeded
                        : ContentPackErrorKind.InvalidInput,
                    reason);
            }

            sorted.Add(item);
        }

        sorted.Sort(static (a, b) =>
        {
            var c = string.CompareOrdinal(a.ObjectType, b.ObjectType);
            return c != 0 ? c : string.CompareOrdinal(a.ObjectId, b.ObjectId);
        });

        for (var i = 1; i < sorted.Count; i++)
        {
            if (string.Equals(sorted[i - 1].ObjectType, sorted[i].ObjectType, StringComparison.Ordinal)
                && string.Equals(sorted[i - 1].ObjectId, sorted[i].ObjectId, StringComparison.Ordinal))
            {
                throw new ContentPackException(
                    ContentPackErrorKind.DuplicateKey,
                    $"Duplicate key ({sorted[i].ObjectType}, {sorted[i].ObjectId}) in batch import.");
            }
        }

        var artifacts = new List<ContentPackUploadArtifact>();
        var preparedItems = new List<ContentPackPreparedItem>(sorted.Count);
        var currentPack = new List<ContentPackInput>();
        long currentPackBytes = ContentPackV4Format.HeaderBytes;

        void FlushPack()
        {
            if (currentPack.Count == 0)
            {
                return;
            }

            var built = ContentPackV4Format.BuildPack(currentPack);
            artifacts.Add(new ContentPackUploadArtifact(
                ContentPackV4Paths.PackPath(built.PackSha256),
                built.PackSha256,
                built.PackBytes,
                IsPack: true));

            foreach (var span in built.Entries)
            {
                preparedItems.Add(new ContentPackPreparedItem(
                    span.ObjectType,
                    span.ObjectId,
                    span.SemanticHash,
                    ContentPackV4Loc.ForPackEntry(
                        built.PackSha256, span.PayloadOffset, span.PayloadLength, span.PayloadSha256),
                    ContentPackConfirmationState.PendingUpload));
            }

            currentPack.Clear();
            currentPackBytes = ContentPackV4Format.HeaderBytes;
        }

        foreach (var item in sorted)
        {
            var frameBytes = ContentPackV4Format.ComputeFrameBytes(
                item.ObjectType, item.ObjectId, item.SemanticHash, item.Payload.Length);

            // Framed size > 8 MiB MUST go to standalone (≤ 16 MiB), never silently dropped or split.
            if (ContentPackV4Format.HeaderBytes + frameBytes > maxPackBytes)
            {
                var standaloneBytes = item.Payload.ToArray();
                var sha = SyncKeyDerivation.Sha256Hex(standaloneBytes);
                artifacts.Add(new ContentPackUploadArtifact(
                    ContentPackV4Paths.EntryPath(sha),
                    sha,
                    standaloneBytes,
                    IsPack: false));
                preparedItems.Add(new ContentPackPreparedItem(
                    item.ObjectType,
                    item.ObjectId,
                    item.SemanticHash,
                    ContentPackV4Loc.ForStandalone(sha, standaloneBytes.Length),
                    ContentPackConfirmationState.PendingUpload));
                continue;
            }

            var wouldExceedTarget = currentPack.Count > 0 && currentPackBytes + frameBytes > targetPackBytes;
            var wouldExceedHard = currentPack.Count > 0 && currentPackBytes + frameBytes > maxPackBytes;
            var wouldExceedCount = currentPack.Count >= maxEntriesPerPack;
            if (wouldExceedTarget || wouldExceedHard || wouldExceedCount)
            {
                FlushPack();
            }

            currentPack.Add(item);
            currentPackBytes += frameBytes;
        }

        FlushPack();
        return new ContentPackPreparedBatch(artifacts, preparedItems);
    }

    public ContentPackPreparedBatch PrepareStandalone(ContentPackInput item)
    {
        if (!ContentPackV4Format.IsValidInput(item, out var reason))
        {
            throw new ContentPackException(
                item.Payload.Length > ContentPackV4Format.MaxStandaloneBytes
                    ? ContentPackErrorKind.SizeLimitExceeded
                    : ContentPackErrorKind.InvalidInput,
                reason);
        }

        var bytes = item.Payload.ToArray();
        var sha = SyncKeyDerivation.Sha256Hex(bytes);
        var artifact = new ContentPackUploadArtifact(
            ContentPackV4Paths.EntryPath(sha), sha, bytes, IsPack: false);
        var prepared = new ContentPackPreparedItem(
            item.ObjectType,
            item.ObjectId,
            item.SemanticHash,
            ContentPackV4Loc.ForStandalone(sha, bytes.Length),
            ContentPackConfirmationState.PendingUpload);
        return new ContentPackPreparedBatch([artifact], [prepared]);
    }

    public async Task<IReadOnlyList<ContentPackPreparedItem>> UploadAndConfirmAsync(
        ContentPackPreparedBatch batch,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Artifacts is null || batch.Items is null)
        {
            throw new ContentPackException(
                ContentPackErrorKind.InvalidInput, "Batch artifacts and items must be non-null.");
        }

        // Freeze every artifact (deep-copying byte[]) and item BEFORE any remote request
        // so caller mutations during async awaits cannot alter validated content or confirmation.
        var frozenArtifacts = new List<ContentPackUploadArtifact>(batch.Artifacts.Count);
        foreach (var artifact in batch.Artifacts)
        {
            if (artifact is null || artifact.Bytes is null)
            {
                throw new ContentPackException(
                    ContentPackErrorKind.InvalidInput, "Batch contains a null artifact or byte buffer.");
            }

            frozenArtifacts.Add(new ContentPackUploadArtifact(
                artifact.RemotePath,
                artifact.Sha256,
                (byte[])artifact.Bytes.Clone(),
                artifact.IsPack));
        }

        var frozenItems = new List<ContentPackPreparedItem>(batch.Items.Count);
        foreach (var item in batch.Items)
        {
            if (item is null || item.Location is null)
            {
                throw new ContentPackException(
                    ContentPackErrorKind.InvalidInput, "Batch contains a null item or location.");
            }

            frozenItems.Add(new ContentPackPreparedItem(
                item.ObjectType,
                item.ObjectId,
                item.SemanticHash,
                new ContentPackV4Loc
                {
                    Kind = item.Location.Kind,
                    PackSha256 = item.Location.PackSha256,
                    Offset = item.Location.Offset,
                    Length = item.Location.Length,
                    PayloadSha256 = item.Location.PayloadSha256,
                },
                ContentPackConfirmationState.PendingUpload));
        }

        if (frozenArtifacts.Count == 0 && frozenItems.Count == 0)
        {
            return [];
        }

        if (frozenArtifacts.Count == 0 || frozenItems.Count == 0)
        {
            throw new ContentPackException(
                ContentPackErrorKind.InvalidInput,
                "Batch must contain both artifacts and matching items (cannot have orphan artifacts or phantom items).");
        }

        // Parse every pack artifact ONCE and validate all artifact hashes/paths before any request.
        var packIndices = new Dictionary<string, Dictionary<(int Offset, int Length), ContentPackEntrySpan>>(StringComparer.Ordinal);
        var standaloneLengths = new Dictionary<string, int>(StringComparer.Ordinal);
        var uniqueArtifacts = new List<ContentPackUploadArtifact>(frozenArtifacts.Count);
        var seenArtifactKeys = new HashSet<(bool IsPack, string Sha256)>();
        var referencedArtifacts = new HashSet<(bool IsPack, string Sha256)>();

        foreach (var artifact in frozenArtifacts)
        {
            if (!ContentPackV4Paths.IsLowerHex64(artifact.Sha256)
                || !string.Equals(SyncKeyDerivation.Sha256Hex(artifact.Bytes), artifact.Sha256, StringComparison.Ordinal))
            {
                throw new ContentPackException(
                    ContentPackErrorKind.HashMismatch,
                    "Artifact bytes do not match declared SHA-256.");
            }

            if (artifact.IsPack)
            {
                if (!ContentPackV4Paths.IsValidPackPath(artifact.RemotePath, out var pathSha)
                    || !string.Equals(pathSha, artifact.Sha256, StringComparison.Ordinal)
                    || artifact.Bytes.Length > ContentPackV4Format.MaxPackBytes
                    || !ContentPackV4Format.TryParsePack(artifact.Bytes, out var parsedEntries, out _))
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.InvalidInput,
                        "Pack artifact failed pre-upload validation.");
                }

                if (seenArtifactKeys.Add((true, artifact.Sha256)))
                {
                    var index = new Dictionary<(int, int), ContentPackEntrySpan>(parsedEntries.Count);
                    foreach (var entry in parsedEntries)
                    {
                        index[(entry.PayloadOffset, entry.PayloadLength)] = entry;
                    }

                    packIndices[artifact.Sha256] = index;
                    uniqueArtifacts.Add(artifact);
                }
            }
            else
            {
                if (!ContentPackV4Paths.IsValidEntryPath(artifact.RemotePath, out var pathSha)
                    || !string.Equals(pathSha, artifact.Sha256, StringComparison.Ordinal)
                    || artifact.Bytes.Length == 0
                    || artifact.Bytes.Length > ContentPackV4Format.MaxStandaloneBytes)
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.InvalidInput,
                        "Standalone artifact failed pre-upload validation.");
                }

                if (seenArtifactKeys.Add((false, artifact.Sha256)))
                {
                    standaloneLengths[artifact.Sha256] = artifact.Bytes.Length;
                    uniqueArtifacts.Add(artifact);
                }
            }
        }

        // Cross-validate EVERY item against the parsed frozen artifacts before issuing any request.
        var seenItemKeys = new Dictionary<(string Type, string Id), ContentPackPreparedItem>();
        var validatedItems = new List<ContentPackPreparedItem>(frozenItems.Count);
        foreach (var item in frozenItems)
        {
            if (!ContentPackV4Paths.IsSupportedBodyType(item.ObjectType)
                || !ContentPackV4Paths.IsCanonicalGuid(item.ObjectId)
                || !ContentPackV4Paths.IsSemanticHash(item.SemanticHash)
                || !item.Location.IsWellFormed())
            {
                throw new ContentPackException(
                    ContentPackErrorKind.InvalidLocation,
                    "Item contains invalid metadata or malformed loc.");
            }

            if (item.Location.Kind == ContentPackV4Loc.KindPack)
            {
                var packSha = item.Location.PackSha256!;
                if (!packIndices.TryGetValue(packSha, out var entryIndex))
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.InvalidLocation,
                        "Item references a pack artifact not present in this batch.");
                }

                if (!entryIndex.TryGetValue((item.Location.Offset!.Value, item.Location.Length), out var span))
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.InvalidLocation,
                        "Item slice offset/length does not match any parsed record in the pack artifact.");
                }

                if (!string.Equals(span.ObjectType, item.ObjectType, StringComparison.Ordinal)
                    || !string.Equals(span.ObjectId, item.ObjectId, StringComparison.Ordinal)
                    || !string.Equals(span.SemanticHash, item.SemanticHash, StringComparison.Ordinal)
                    || !string.Equals(span.PayloadSha256, item.Location.PayloadSha256, StringComparison.Ordinal))
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.WrongObject,
                        "Item metadata does not match the parsed entry inside the referenced pack artifact.");
                }

                referencedArtifacts.Add((true, packSha));
            }
            else if (item.Location.Kind == ContentPackV4Loc.KindEntry)
            {
                if (!standaloneLengths.TryGetValue(item.Location.PayloadSha256, out var fileLen)
                    || fileLen != item.Location.Length)
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.InvalidLocation,
                        "Item references a standalone artifact not present in this batch or with mismatched length.");
                }

                referencedArtifacts.Add((false, item.Location.PayloadSha256));
            }
            else
            {
                throw new ContentPackException(
                    ContentPackErrorKind.InvalidLocation,
                    "Unsupported loc kind.");
            }

            var itemKey = (item.ObjectType, item.ObjectId);
            if (seenItemKeys.TryGetValue(itemKey, out var existing))
            {
                // Allow exact duplicate descriptor references; reject conflicting duplicates.
                if (!string.Equals(existing.SemanticHash, item.SemanticHash, StringComparison.Ordinal)
                    || existing.Location != item.Location)
                {
                    throw new ContentPackException(
                        ContentPackErrorKind.DuplicateKey,
                        $"Conflicting duplicate item ({item.ObjectType}, {item.ObjectId}) in batch.");
                }

                continue;
            }

            seenItemKeys[itemKey] = item;
            validatedItems.Add(item);
        }

        // Reject unexplained/unreferenced artifacts.
        foreach (var key in seenArtifactKeys)
        {
            if (!referencedArtifacts.Contains(key))
            {
                throw new ContentPackException(
                    ContentPackErrorKind.InvalidInput,
                    "Batch contains an unreferenced artifact with no matching item.");
            }
        }

        foreach (var artifact in uniqueArtifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = artifact.IsPack
                ? ContentPackV4Paths.BodyPacksDirectory
                : ContentPackV4Paths.BodyEntriesDirectory;
            await ContentV4DavHelpers.EnsureCollectionChainAsync(_client, dir, _collectionCache, cancellationToken)
                .ConfigureAwait(false);
            await UploadOneWithReadBackAsync(artifact, cancellationToken).ConfigureAwait(false);
        }

        return validatedItems
            .Select(i => new ContentPackPreparedItem(
                i.ObjectType,
                i.ObjectId,
                i.SemanticHash,
                new ContentPackV4Loc
                {
                    Kind = i.Location.Kind,
                    PackSha256 = i.Location.PackSha256,
                    Offset = i.Location.Offset,
                    Length = i.Location.Length,
                    PayloadSha256 = i.Location.PayloadSha256,
                },
                ContentPackConfirmationState.Confirmed))
            .ToList();
    }

    public Task<IReadOnlyList<ContentPackReadResult>> ReadObjectsAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        int maxConcurrency = 4,
        int maxCachedPacks = 2,
        CancellationToken cancellationToken = default) =>
        ReadObjectsWithBudgetAsync(
            requests, maxConcurrency, maxCachedPacks, DefaultMaxTotalResponseBytes, cancellationToken);

    public async Task<IReadOnlyList<ContentPackReadResult>> ReadObjectsWithBudgetAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        int maxConcurrency,
        int maxCachedPacks,
        long maxTotalResponseBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTotalResponseBytes);
        if (requests.Count == 0)
        {
            return [];
        }

        var results = new ContentPackReadResult[requests.Count];
        long totalPayloadBytes = 0;

        await ReadObjectsIndexedAsync(
            requests,
            (idx, result, _) =>
            {
                if (result.Succeeded && result.Payload is not null)
                {
                    var nextTotal = Interlocked.Add(ref totalPayloadBytes, result.Payload.Length);
                    if (nextTotal > maxTotalResponseBytes)
                    {
                        throw new ContentPackException(
                            ContentPackErrorKind.SizeLimitExceeded,
                            $"Cumulative read payload bytes exceeded budget ({maxTotalResponseBytes}).");
                    }
                }

                results[idx] = result;
                return ValueTask.CompletedTask;
            },
            maxConcurrency,
            maxCachedPacks,
            cancellationToken).ConfigureAwait(false);

        return results;
    }

    public Task ReadObjectsStreamingAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        Func<ContentPackReadResult, CancellationToken, ValueTask> onResult,
        int maxConcurrency = 4,
        int maxCachedPacks = 2,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        ArgumentNullException.ThrowIfNull(onResult);
        if (requests.Count == 0)
        {
            return Task.CompletedTask;
        }

        return ReadObjectsIndexedAsync(
            requests,
            (_, result, ct) => onResult(result, ct),
            maxConcurrency,
            maxCachedPacks,
            cancellationToken);
    }

    private async Task ReadObjectsIndexedAsync(
        IReadOnlyList<ContentPackReadRequest> requests,
        Func<int, ContentPackReadResult, CancellationToken, ValueTask> onResult,
        int maxConcurrency,
        int maxCachedPacks,
        CancellationToken cancellationToken)
    {
        var packGroups = new Dictionary<string, List<(int Index, ContentPackReadRequest Request)>>(StringComparer.Ordinal);
        var standaloneItems = new List<(int Index, ContentPackReadRequest Request)>();

        for (var i = 0; i < requests.Count; i++)
        {
            var req = requests[i];
            if (!ContentPackV4Paths.IsSupportedBodyType(req.ObjectType)
                || !ContentPackV4Paths.IsCanonicalGuid(req.ObjectId)
                || !ContentPackV4Paths.IsSemanticHash(req.SemanticHash)
                || req.Location is null
                || !req.Location.IsWellFormed())
            {
                await onResult(
                    i,
                    new ContentPackReadResult(
                        req, false, null, ContentPackErrorKind.InvalidLocation, "Invalid object read request or loc."),
                    cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (req.Location.Kind == ContentPackV4Loc.KindPack)
            {
                var packSha = req.Location.PackSha256!;
                if (!packGroups.TryGetValue(packSha, out var group))
                {
                    group = [];
                    packGroups[packSha] = group;
                }

                group.Add((i, req));
            }
            else
            {
                standaloneItems.Add((i, req));
            }
        }

        // Bounded work queue instead of spawning one Task.Run per pack/entry.
        var workQueue = new System.Collections.Concurrent.ConcurrentQueue<object>();
        foreach (var kv in packGroups)
        {
            workQueue.Enqueue(kv);
        }

        foreach (var standalone in standaloneItems)
        {
            workQueue.Enqueue(standalone);
        }

        if (workQueue.IsEmpty)
        {
            return;
        }

        var cacheLimit = Math.Max(0, maxCachedPacks);
        var packCacheLock = new object();
        var packCache = new Dictionary<string, (byte[] Bytes, Dictionary<(int Offset, int Length), ContentPackEntrySpan> Index)>(StringComparer.Ordinal);
        var packCacheOrder = new LinkedList<string>();

        (byte[] Bytes, Dictionary<(int Offset, int Length), ContentPackEntrySpan> Index)? TryGetCachedPack(string sha)
        {
            if (cacheLimit == 0) return null;
            lock (packCacheLock)
            {
                return packCache.TryGetValue(sha, out var cached) ? cached : null;
            }
        }

        void PutCachedPack(string sha, byte[] bytes, Dictionary<(int Offset, int Length), ContentPackEntrySpan> index)
        {
            if (cacheLimit == 0) return;
            lock (packCacheLock)
            {
                if (packCache.ContainsKey(sha)) return;
                while (packCacheOrder.Count >= cacheLimit && packCacheOrder.First is { } oldest)
                {
                    packCache.Remove(oldest.Value);
                    packCacheOrder.RemoveFirst();
                }

                packCache[sha] = (bytes, index);
                packCacheOrder.AddLast(sha);
            }
        }

        var workerCount = Math.Min(Math.Clamp(maxConcurrency, 1, 4), workQueue.Count);
        var workers = new Task[workerCount];
        for (var w = 0; w < workerCount; w++)
        {
            workers[w] = Task.Run(async () =>
            {
                while (workQueue.TryDequeue(out var workItem))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (workItem is KeyValuePair<string, List<(int Index, ContentPackReadRequest Request)>> packGroup)
                    {
                        await ProcessPackGroupAsync(packGroup.Key, packGroup.Value).ConfigureAwait(false);
                    }
                    else if (workItem is ValueTuple<int, ContentPackReadRequest> standalone)
                    {
                        await ProcessStandaloneAsync(standalone.Item1, standalone.Item2).ConfigureAwait(false);
                    }
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workers).ConfigureAwait(false);

        async Task ProcessPackGroupAsync(string packSha, List<(int Index, ContentPackReadRequest Request)> group)
        {
            var cached = TryGetCachedPack(packSha);
            byte[] packBytes;
            Dictionary<(int Offset, int Length), ContentPackEntrySpan> entryIndex;
            if (cached is { } hit)
            {
                packBytes = hit.Bytes;
                entryIndex = hit.Index;
            }
            else
            {
                var path = ContentPackV4Paths.PackPath(packSha);
                WebDavGetResult fetched;
                try
                {
                    fetched = await _client.GetBoundedAsync(
                        path, ContentPackV4Format.MaxPackBytes, cancellationToken).ConfigureAwait(false);
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    foreach (var (idx, req) in group)
                    {
                        await onResult(idx, new ContentPackReadResult(
                            req, false, null, ContentPackErrorKind.Missing, "Pack not found."), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }
                catch (WebDavSizeLimitException)
                {
                    foreach (var (idx, req) in group)
                    {
                        await onResult(idx, new ContentPackReadResult(
                            req, false, null, ContentPackErrorKind.SizeLimitExceeded, "Pack exceeds max bytes."), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                if (!string.Equals(SyncKeyDerivation.Sha256Hex(fetched.Content), packSha, StringComparison.Ordinal))
                {
                    foreach (var (idx, req) in group)
                    {
                        await onResult(idx, new ContentPackReadResult(
                            req, false, null, ContentPackErrorKind.HashMismatch, "Pack SHA-256 mismatch."), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                if (!ContentPackV4Format.TryParsePack(fetched.Content, out var parsedEntries, out var parseError))
                {
                    foreach (var (idx, req) in group)
                    {
                        await onResult(idx, new ContentPackReadResult(
                            req, false, null, parseError, $"Pack parse failed: {parseError}."), cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                packBytes = fetched.Content;
                entryIndex = new Dictionary<(int, int), ContentPackEntrySpan>(parsedEntries.Count);
                foreach (var e in parsedEntries)
                {
                    entryIndex[(e.PayloadOffset, e.PayloadLength)] = e;
                }

                PutCachedPack(packSha, packBytes, entryIndex);
            }

            foreach (var (idx, req) in group)
            {
                var offset = req.Location.Offset!.Value;
                var length = req.Location.Length;
                if (!entryIndex.TryGetValue((offset, length), out var entry))
                {
                    await onResult(idx, new ContentPackReadResult(
                        req, false, null, ContentPackErrorKind.InvalidLocation,
                        "Slice offset/length does not match any record in pack."), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (!string.Equals(entry.ObjectType, req.ObjectType, StringComparison.Ordinal)
                    || !string.Equals(entry.ObjectId, req.ObjectId, StringComparison.Ordinal)
                    || !string.Equals(entry.SemanticHash, req.SemanticHash, StringComparison.Ordinal)
                    || !string.Equals(entry.PayloadSha256, req.Location.PayloadSha256, StringComparison.Ordinal))
                {
                    await onResult(idx, new ContentPackReadResult(
                        req, false, null, ContentPackErrorKind.WrongObject,
                        "Slice metadata does not match requested object."), cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var payload = packBytes.AsSpan(entry.PayloadOffset, entry.PayloadLength).ToArray();
                await onResult(idx, new ContentPackReadResult(
                    req, true, payload, ContentPackErrorKind.None), cancellationToken).ConfigureAwait(false);
            }
        }

        async Task ProcessStandaloneAsync(int idx, ContentPackReadRequest req)
        {
            var path = ContentPackV4Paths.EntryPath(req.Location.PayloadSha256);
            WebDavGetResult fetched;
            try
            {
                fetched = await _client.GetBoundedAsync(
                    path, ContentPackV4Format.MaxStandaloneBytes, cancellationToken).ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                await onResult(idx, new ContentPackReadResult(
                    req, false, null, ContentPackErrorKind.Missing, "Standalone entry not found."), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (WebDavSizeLimitException)
            {
                await onResult(idx, new ContentPackReadResult(
                    req, false, null, ContentPackErrorKind.SizeLimitExceeded, "Standalone entry exceeds max bytes."), cancellationToken).ConfigureAwait(false);
                return;
            }

            if (fetched.Content.Length != req.Location.Length
                || !string.Equals(
                    SyncKeyDerivation.Sha256Hex(fetched.Content),
                    req.Location.PayloadSha256,
                    StringComparison.Ordinal))
            {
                await onResult(idx, new ContentPackReadResult(
                    req, false, null, ContentPackErrorKind.HashMismatch, "Standalone length or SHA-256 mismatch."), cancellationToken).ConfigureAwait(false);
                return;
            }

            await onResult(idx, new ContentPackReadResult(
                req, true, fetched.Content, ContentPackErrorKind.None), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task UploadOneWithReadBackAsync(
        ContentPackUploadArtifact artifact,
        CancellationToken cancellationToken)
    {
        if (AlreadyVerifiedRemote?.Invoke(artifact.RemotePath, artifact.Sha256) == true)
        {
            return;
        }

        var maxBytes = artifact.IsPack
            ? ContentPackV4Format.MaxPackBytes
            : ContentPackV4Format.MaxStandaloneBytes;
        try
        {
            await _client.PutAsync(
                artifact.RemotePath,
                artifact.Bytes,
                WebDavWriteCondition.CreateOnly,
                BinaryContentType,
                cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Already exists (immutable content-addressed path): reconcile via read-back below.
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NetworkError)
        {
            // Lost response: reconcile by content address before failing. Do not blind overwrite.
            var reconciled = await TryReadBackVerifyAsync(artifact, maxBytes, cancellationToken)
                .ConfigureAwait(false);
            if (reconciled is true)
            {
                return;
            }

            if (reconciled is false)
            {
                throw new ContentPackException(
                    ContentPackErrorKind.ConflictExistingMismatch,
                    "Existing object at content-addressed path does not match uploaded bytes.",
                    ex);
            }

            throw;
        }

        var ok = await TryReadBackVerifyAsync(artifact, maxBytes, cancellationToken)
            .ConfigureAwait(false);
        if (ok is not true)
        {
            throw new ContentPackException(
                ContentPackErrorKind.ReadBackMismatch,
                "Uploaded object failed read-back length, SHA-256 or structure verification.");
        }
    }

    private async Task<bool?> TryReadBackVerifyAsync(
        ContentPackUploadArtifact artifact,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        WebDavGetResult readBack;
        try
        {
            readBack = await _client.GetBoundedAsync(
                artifact.RemotePath, maxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
        catch (WebDavSizeLimitException)
        {
            return false;
        }

        if (readBack.Content.Length != artifact.Bytes.Length)
        {
            return false;
        }

        if (!string.Equals(
                SyncKeyDerivation.Sha256Hex(readBack.Content),
                artifact.Sha256,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (artifact.IsPack && !ContentPackV4Format.TryParsePack(readBack.Content, out _, out _))
        {
            return false;
        }

        return true;
    }


}
