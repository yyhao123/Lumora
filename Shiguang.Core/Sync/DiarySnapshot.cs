using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiguang.Core.Sync;

/// <summary>
/// P2-C diary bootstrap snapshot: a disposable, rebuildable,
/// safely-ignorable cache that lets a newly joining device
/// fetch many entry/template version files in one pack GET
/// instead of one GET per object. It is NEVER authoritative:
/// the manifest/shard merge decides what is needed, and a
/// snapshot only supplies candidate bytes for objects whose
/// (type, id, semantic hash) exactly match the adjudicated
/// descriptor. Every supplied payload still passes the same
/// decryption + semantic-hash verification as a direct GET,
/// and any snapshot problem (missing, stale, corrupt, wrong
/// library/key, unknown format) degrades to ordinary
/// per-object downloads.
///
/// Layout (single-writer per device, no shared pointer):
///   shiguang-sync/bootstrap/{deviceId}/head.json
///   shiguang-sync/bootstrap/{deviceId}/pack-{sha256}.bin
/// The pack is immutable and content-addressed; the head is
/// published only after the pack upload is confirmed, so a
/// reader following a head always finds a complete pack.
/// Older clients never scan bootstrap/ (shard listing, entry
/// GC and blob GC are all path-scoped elsewhere), so they
/// sync exactly as before and simply ignore the cache.
///
/// The pack carries the original version-file bytes verbatim
/// (body ciphertext inside, same exposure as the version
/// files themselves) plus a minimal index: object type, id,
/// semantic hash, payload length and payload SHA-256. No
/// attachment entities, no plaintext beyond what the version
/// files already carry, no keys, no credentials, no local
/// identity state, no other module's data.
/// </summary>
public sealed record DiarySnapshotIndexEntry
{
    [JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonPropertyName("h")] public string SemanticHash { get; init; } = "";
    [JsonPropertyName("len")] public int Length { get; init; }
    [JsonPropertyName("sha")] public string PayloadSha256 { get; init; } = "";
}

/// <summary>Per-device snapshot head; HMACed with the diary sync key like the manifest.</summary>
public sealed record DiarySnapshotHead
{
    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = DiarySnapshot.FormatName;
    [JsonRequired, JsonPropertyName("version")] public int Version { get; init; } = DiarySnapshot.FormatVersion;
    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("packFile")] public string PackFile { get; init; } = "";
    [JsonPropertyName("packSha256")] public string PackSha256 { get; init; } = "";
    [JsonPropertyName("packBytes")] public long PackBytes { get; init; }
    [JsonPropertyName("createdAtUtc")] public string CreatedAtUtc { get; init; } = "";
    [JsonPropertyName("objects")] public List<DiarySnapshotIndexEntry> Objects { get; init; } = [];
    [JsonPropertyName("hmac")] public string Hmac { get; init; } = "";
}

public static class DiarySnapshot
{
    public const string FormatName = "shiguang-diary-snapshot";
    public const int FormatVersion = 1;

    /// <summary>Hard caps so a hostile/corrupt pack cannot exhaust memory.</summary>
    public const int MaxPackBytes = 64 * 1024 * 1024;
    public const int MaxObjects = 20_000;
    public const int MaxObjectBytes = 16 * 1024 * 1024;
    public const int MaxHeadBytes = 8 * 1024 * 1024;

    private static readonly byte[] Magic = "SGSNAP01"u8.ToArray();

    public static string PackFileName(string packSha256) => $"pack-{packSha256}.bin";

    public static bool IsPackFileName(string? name) =>
        name is { Length: 73 }
        && name.StartsWith("pack-", StringComparison.Ordinal)
        && name.EndsWith(".bin", StringComparison.Ordinal)
        && IsLowerHex(name.AsSpan(5, 64));

    public static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return value.Length > 0;
    }

    private static bool IsSemanticHash(string? value) =>
        value is { Length: 22 or 43 }
        && value.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
            or (>= '0' and <= '9') or '-' or '_');

    /// <summary>
    /// Builds the immutable pack for the given objects, sorted
    /// by (type, id) so identical sets produce identical bytes
    /// (and therefore the same content-addressed file name,
    /// which is how "no change, no re-upload" is detected).
    /// </summary>
    public static (byte[] PackBytes, List<DiarySnapshotIndexEntry> Index) BuildPack(
        IReadOnlyList<(string ObjectType, string ObjectId, string SemanticHash, byte[] Payload)> objects)
    {
        var sorted = objects
            .OrderBy(o => o.ObjectType, StringComparer.Ordinal)
            .ThenBy(o => o.ObjectId, StringComparer.Ordinal)
            .ToList();
        using var stream = new MemoryStream();
        stream.Write(Magic);
        WriteInt32(stream, sorted.Count);
        var index = new List<DiarySnapshotIndexEntry>(sorted.Count);
        foreach (var obj in sorted)
        {
            WriteShortString(stream, obj.ObjectType);
            WriteShortString(stream, obj.ObjectId);
            WriteShortString(stream, obj.SemanticHash);
            WriteInt32(stream, obj.Payload.Length);
            stream.Write(obj.Payload);
            stream.Write(SHA256.HashData(obj.Payload));
            index.Add(new DiarySnapshotIndexEntry
            {
                ObjectType = obj.ObjectType,
                ObjectId = obj.ObjectId,
                SemanticHash = obj.SemanticHash,
                Length = obj.Payload.Length,
                PayloadSha256 = SyncKeyDerivation.Sha256Hex(obj.Payload),
            });
        }

        return (stream.ToArray(), index);
    }

    /// <summary>
    /// Parses and fully validates a pack against the head
    /// index. Returns payloads keyed by (type, id) only when
    /// every structural check passes; any deviation returns
    /// null and the caller falls back to per-object GETs.
    /// Offsets/lengths are bounds-checked before every read,
    /// duplicate keys and trailing bytes are rejected, and
    /// each payload's SHA-256 must match both the in-pack
    /// trailer and the head index.
    /// </summary>
    public static Dictionary<(string, string), (string SemanticHash, byte[] Payload)>? TryParsePack(
        ReadOnlySpan<byte> pack, IReadOnlyList<DiarySnapshotIndexEntry> index)
    {
        if (pack.Length < Magic.Length + 4 || pack.Length > MaxPackBytes
            || index is null || index.Count > MaxObjects
            || !pack[..Magic.Length].SequenceEqual(Magic))
        {
            return null;
        }

        var offset = Magic.Length;
        if (!TryReadInt32(pack, ref offset, out var count) || count != index.Count)
        {
            return null;
        }

        var expected = new Dictionary<(string, string), DiarySnapshotIndexEntry>();
        foreach (var entry in index)
        {
            if (entry is null || !expected.TryAdd((entry.ObjectType, entry.ObjectId), entry))
            {
                return null;
            }
        }

        var result = new Dictionary<(string, string), (string, byte[])>();
        for (var i = 0; i < count; i++)
        {
            if (!TryReadShortString(pack, ref offset, out var type)
                || !TryReadShortString(pack, ref offset, out var id)
                || !TryReadShortString(pack, ref offset, out var hash)
                || !TryReadInt32(pack, ref offset, out var length)
                || length <= 0 || length > MaxObjectBytes
                || offset > pack.Length - length - 32)
            {
                return null;
            }

            var payload = pack.Slice(offset, length);
            offset += length;
            var trailer = pack.Slice(offset, 32);
            offset += 32;
            if (!expected.TryGetValue((type, id), out var entry)
                || !string.Equals(entry.SemanticHash, hash, StringComparison.Ordinal)
                || entry.Length != length
                || !CryptographicOperations.FixedTimeEquals(
                    SHA256.HashData(payload), trailer)
                || !string.Equals(
                    SyncKeyDerivation.Sha256Hex(payload), entry.PayloadSha256,
                    StringComparison.Ordinal)
                || !result.TryAdd((type, id), (hash, payload.ToArray())))
            {
                return null;
            }
        }

        return offset == pack.Length ? result : null;
    }

    /// <summary>
    /// Structural validation of a head before it is trusted
    /// even as a cache hint: format/version, library and key
    /// binding, owner-directory identity, pack naming, index
    /// sanity (types, Guid ids, hash shapes, lengths, no
    /// duplicate keys). HMAC is verified by the caller, which
    /// owns the session.
    /// </summary>
    public static bool IsHeadWellFormed(
        DiarySnapshotHead head, string expectedLibraryId,
        string expectedKeyFingerprint, string directoryDeviceId)
    {
        if (head is null || head.Objects is null
            || !Guid.TryParse(head.LibraryId, out var library) || library == Guid.Empty
            || !Guid.TryParse(head.DeviceId, out var device) || device == Guid.Empty
            || head.KeyFingerprint is not { Length: 22 } || !IsSemanticHash(head.KeyFingerprint)
            || head.Hmac is not { Length: 43 } || !IsSemanticHash(head.Hmac)
            || !DateTimeOffset.TryParseExact(head.CreatedAtUtc, "O",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)
            || !string.Equals(head.Format, FormatName, StringComparison.Ordinal)
            || head.Version != FormatVersion
            || !string.Equals(head.LibraryId, expectedLibraryId, StringComparison.Ordinal)
            || !string.Equals(head.KeyFingerprint, expectedKeyFingerprint, StringComparison.Ordinal)
            || !string.Equals(head.DeviceId, directoryDeviceId, StringComparison.Ordinal)
            || !IsPackFileName(head.PackFile)
            || !string.Equals(head.PackFile, PackFileName(head.PackSha256), StringComparison.Ordinal)
            || head.PackBytes <= 0 || head.PackBytes > MaxPackBytes
            || head.Objects.Count == 0 || head.Objects.Count > MaxObjects)
        {
            return false;
        }

        var seen = new HashSet<(string, Guid)>();
        long total = Magic.Length + 4;
        foreach (var entry in head.Objects)
        {
            if (entry is null || entry.ObjectType is not (SyncObjectType.Entry or SyncObjectType.Template)
                || !Guid.TryParse(entry.ObjectId, out var id) || id == Guid.Empty
                || entry.SemanticHash is not { Length: 43 } || !IsSemanticHash(entry.SemanticHash)
                || entry.Length <= 0 || entry.Length > MaxObjectBytes
                || entry.PayloadSha256 is not { Length: 64 }
                || !IsLowerHex(entry.PayloadSha256)
                || !seen.Add((entry.ObjectType, id)))
            {
                return false;
            }

            // Three one-byte string lengths, a 32-bit payload length and SHA-256.
            total += entry.Length + 39L + entry.ObjectType.Length + entry.ObjectId.Length + entry.SemanticHash.Length;
            if (total > MaxPackBytes)
            {
                return false;
            }
        }

        return total == head.PackBytes;
    }

    /// <summary>Canonical head bytes for HMAC: sorted index, hmac blanked.</summary>
    public static byte[] CanonicalHeadBytes(DiarySnapshotHead head)
    {
        var canonical = head with
        {
            Hmac = "",
            Objects = head.Objects
                .OrderBy(o => o.ObjectType, StringComparer.Ordinal)
                .ThenBy(o => o.ObjectId, StringComparer.Ordinal)
                .ToList(),
        };
        return JsonSerializer.SerializeToUtf8Bytes(
            canonical, SyncJsonContext.Default.DiarySnapshotHead);
    }

    public static byte[] SerializeHead(DiarySnapshotHead head) =>
        JsonSerializer.SerializeToUtf8Bytes(
            head, SyncJsonContext.Default.DiarySnapshotHead);

    public static DiarySnapshotHead? TryDeserializeHead(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxHeadBytes)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(
                bytes, SyncJsonContext.Default.DiarySnapshotHead);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Stable fingerprint of an object-version set, used to
    /// detect "nothing changed since the last snapshot" and
    /// skip re-uploading an identical pack.
    /// </summary>
    public static string IndexFingerprint(
        IEnumerable<(string ObjectType, string ObjectId, string SemanticHash)> objects)
    {
        var builder = new StringBuilder();
        foreach (var obj in objects
                     .OrderBy(o => o.ObjectType, StringComparer.Ordinal)
                     .ThenBy(o => o.ObjectId, StringComparer.Ordinal))
        {
            builder.Append(obj.ObjectType).Append('|')
                .Append(obj.ObjectId).Append('|')
                .Append(obj.SemanticHash).Append('\n');
        }

        return SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(builder.ToString()));
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteShortString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        stream.WriteByte((byte)bytes.Length);
        stream.Write(bytes);
    }

    private static bool TryReadInt32(ReadOnlySpan<byte> data, ref int offset, out int value)
    {
        value = 0;
        if (offset > data.Length - 4)
        {
            return false;
        }

        value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));
        offset += 4;
        return true;
    }

    private static bool TryReadShortString(
        ReadOnlySpan<byte> data, ref int offset, out string value)
    {
        value = "";
        if (offset >= data.Length)
        {
            return false;
        }

        var length = data[offset++];
        if (length == 0 || offset > data.Length - length)
        {
            return false;
        }

        value = Encoding.UTF8.GetString(data.Slice(offset, length));
        offset += length;
        return true;
    }
}

/// <summary>
/// Snapshot generation throttle (P2-C): first generation once
/// enough small objects exist; afterwards only when enough
/// objects changed AND the minimum interval passed, or when
/// any change is older than the staleness cap. Defaults:
/// ≥8 objects to bother (below that a pack saves &lt;8 GETs
/// and is not worth ~6 generation requests), ≥4 changed
/// objects, ≥1 h between generations, 24 h staleness cap.
/// A joining device therefore sees at most a day-old cache,
/// and the miss path (per-object GET for changed versions)
/// keeps correctness regardless.
/// </summary>
public static class DiarySnapshotPolicy
{
    public static bool ShouldGenerate(
        int objectCount,
        int minObjects,
        DateTimeOffset? lastGeneratedAt,
        int changesSinceGeneration,
        int minChangedObjects,
        DateTimeOffset now,
        TimeSpan minInterval,
        TimeSpan maxStaleness)
    {
        if (objectCount < minObjects)
        {
            return false;
        }

        if (lastGeneratedAt is null)
        {
            return true;
        }

        var age = now - lastGeneratedAt.Value;
        if (changesSinceGeneration <= 0)
        {
            return false;
        }

        return (changesSinceGeneration >= minChangedObjects && age >= minInterval)
               || age >= maxStaleness;
    }
}
