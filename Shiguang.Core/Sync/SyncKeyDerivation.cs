using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Shiguang.Core.Sync;

/// <summary>
/// Sync-domain key derivation and hash encodings (plan freeze 1,
/// sign-off S1). The Diary Key itself is never used directly by
/// the sync layer:
///
/// <c>syncKey = HKDF-SHA256(ikm=DiaryKey, salt=empty,
/// info="shiguang/diary-sync/v1", 32B)</c> — same construction as
/// <see cref="DiaryEncryption.DiaryCrypto.DeriveContentKey"/>,
/// different info string, so the domains cannot cross. The sync
/// key is an HMAC key only, never an encryption key; it lives in
/// memory for the unlocked session (derived on the spot, zeroed
/// after use), never persisted, never in custody, never sent to
/// the server. Diary-content encryption code is untouched by B1.
///
/// Hash encodings frozen by S1: semantic/parent hashes are
/// 32-byte HMACs encoded base64url without padding (43 chars) in
/// file names and the manifest, compared ordinally as encoded
/// strings; the key fingerprint is the same encoding of a
/// 16-byte truncation; attachment blob names are SHA-256
/// lowercase hex; <c>prevManifestHash</c> is SHA-256 lowercase
/// hex of the previous manifest file's raw bytes (S2).
/// </summary>
public static class SyncKeyDerivation
{
    /// <summary>HKDF info / HMAC label namespace (freeze 1).</summary>
    public const string SyncDomain = "shiguang/diary-sync/v1";

    public const string EntryLabel = SyncDomain + "/entry";
    public const string TemplateLabel = SyncDomain + "/template";
    public const string CategoryLabel = SyncDomain + "/category";
    public const string DirectoryLabel = SyncDomain + "/directory";
    public const string BookLabel = SyncDomain + "/book";
    public const string SettingLabel = SyncDomain + "/setting";
    public const string ManifestLabel = SyncDomain + "/manifest";
    public const string KeyFingerprintLabel = SyncDomain + "/key-fingerprint";

    public const int SyncKeySizeBytes = 32;
    public const int SemanticHashSizeBytes = 32;
    public const int KeyFingerprintSizeBytes = 16;

    /// <summary>Derives the sync key from the Diary Key. Caller owns (and zeroes) the result.</summary>
    public static byte[] DeriveSyncKey(ReadOnlySpan<byte> diaryKey)
    {
        if (diaryKey.Length != DiaryEncryption.DiaryCrypto.KeySizeBytes)
        {
            throw new ArgumentException(
                $"Diary key must be {DiaryEncryption.DiaryCrypto.KeySizeBytes} bytes.",
                nameof(diaryKey));
        }

        var output = new byte[SyncKeySizeBytes];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            diaryKey,
            output,
            salt: ReadOnlySpan<byte>.Empty,
            info: Encoding.UTF8.GetBytes(SyncDomain));
        return output;
    }

    /// <summary>
    /// <c>HMAC-SHA256(syncKey, label ‖ 0x00 ‖ payload)</c> — the
    /// one construction behind semantic hashes and the manifest
    /// HMAC, label-separated per object type (freeze 1).
    /// </summary>
    public static byte[] ComputeHmac(
        ReadOnlySpan<byte> syncKey, string label, ReadOnlySpan<byte> payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var labelBytes = Encoding.UTF8.GetBytes(label);
        var input = new byte[labelBytes.Length + 1 + payload.Length];
        labelBytes.CopyTo(input, 0);
        input[labelBytes.Length] = 0x00;
        payload.CopyTo(input.AsSpan(labelBytes.Length + 1));
        return HMACSHA256.HashData(syncKey, input);
    }

    /// <summary>Semantic hash of a canonical payload, base64url-no-padding (S1).</summary>
    public static string ComputeSemanticHash(
        ReadOnlySpan<byte> syncKey, string label, ReadOnlySpan<byte> canonicalPayload) =>
        Base64UrlEncode(ComputeHmac(syncKey, label, canonicalPayload));

    /// <summary>
    /// Same-key判定 for the join flow (freeze 3): HMAC over the
    /// fingerprint label alone, truncated to 16 bytes, base64url.
    /// Reveals nothing about the Diary Key and does not change
    /// when the diary password changes.
    /// </summary>
    public static string ComputeKeyFingerprint(ReadOnlySpan<byte> syncKey)
    {
        var mac = HMACSHA256.HashData(
            syncKey, Encoding.UTF8.GetBytes(KeyFingerprintLabel));
        return Base64UrlEncode(mac.AsSpan(0, KeyFingerprintSizeBytes));
    }

    /// <summary>Manifest HMAC (S2): label ‖ 0x00 ‖ canonical bytes, base64url.</summary>
    public static string ComputeManifestHmac(
        ReadOnlySpan<byte> syncKey, ReadOnlySpan<byte> canonicalManifestBytes) =>
        Base64UrlEncode(ComputeHmac(syncKey, ManifestLabel, canonicalManifestBytes));

    /// <summary>SHA-256 lowercase hex — attachment blob names and manifest file hashes (S1/S2).</summary>
    public static string Sha256Hex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Base64UrlEncode(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] Base64UrlDecode(string encoded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encoded);
        var padded = encoded.Replace('-', '+').Replace('_', '/');
        padded = (padded.Length % 4) switch
        {
            2 => padded + "==",
            3 => padded + "=",
            _ => padded,
        };
        return Convert.FromBase64String(padded);
    }
}

/// <summary>
/// Canonical-payload field encoder (sign-off S1 byte format).
/// A payload is a sequence of fields; each field is
/// <c>fieldName ASCII ‖ 0x00 ‖ int32 big-endian length
/// (null = -1) ‖ raw bytes</c> — bare concatenation is forbidden
/// because it makes field boundaries ambiguous. Strings are
/// UTF-8 verbatim (no Unicode normalization), Guids lowercase
/// standard strings, dates <c>yyyy-MM-dd</c>, timestamps UTC
/// <c>O</c> format, bools one byte 0/1, integers int64
/// big-endian, enums by name. The per-object field lists are
/// frozen in S1 and built by B2's DTO layer; B1 fixes the byte
/// format and its test vectors so B2 cannot fork it.
/// </summary>
public sealed class CanonicalPayloadWriter
{
    private readonly MemoryStream _stream = new();

    public CanonicalPayloadWriter Field(string name, ReadOnlySpan<byte> value)
    {
        WriteHeader(name, value.Length);
        _stream.Write(value);
        return this;
    }

    public CanonicalPayloadWriter NullField(string name)
    {
        WriteHeader(name, -1);
        return this;
    }

    public CanonicalPayloadWriter StringField(string name, string? value) =>
        value is null ? NullField(name) : Field(name, Encoding.UTF8.GetBytes(value));

    public CanonicalPayloadWriter GuidField(string name, Guid? value) =>
        value is { } guid
            ? StringField(name, guid.ToString("D").ToLowerInvariant())
            : NullField(name);

    public CanonicalPayloadWriter DateField(string name, DateOnly? value) =>
        value is { } date
            ? StringField(name, date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
            : NullField(name);

    public CanonicalPayloadWriter TimestampField(string name, DateTimeOffset? value) =>
        value is { } timestamp
            ? StringField(name, timestamp.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture))
            : NullField(name);

    public CanonicalPayloadWriter BoolField(string name, bool value) =>
        Field(name, [(byte)(value ? 1 : 0)]);

    public CanonicalPayloadWriter Int64Field(string name, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return Field(name, bytes);
    }

    public byte[] ToArray() => _stream.ToArray();

    private void WriteHeader(string name, int length)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _stream.Write(Encoding.ASCII.GetBytes(name));
        _stream.WriteByte(0x00);
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(lengthBytes, length);
        _stream.Write(lengthBytes);
    }
}
