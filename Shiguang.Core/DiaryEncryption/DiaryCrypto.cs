using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// One decrypted diary envelope: the parsed form of the byte layout
/// frozen by Phase 3 plan §三.2.
/// </summary>
public sealed record DiaryEnvelope(
    uint KeyVersion,
    byte[] Nonce,
    byte[] Ciphertext,
    byte[] Tag);

/// <summary>
/// Diary-content encryption (Phase 3 B1, plan §三.1/§三.2, M1/M2/M4).
///
/// Key hierarchy: diary password ──Argon2id──► KEK ──unwrap──► random
/// Diary Key ──HKDF (scheme A)──► single content key (shared by the
/// whole library) ──AES-256-GCM (fresh 12-byte nonce per entry)──►
/// ciphertext. Entry plaintext is encrypted by the byte, never parsed.
///
/// This is deliberately NOT <c>VaultCrypto</c>: that type's
/// <c>Encrypt/Decrypt</c> has no AAD parameter and no HKDF, and its
/// signature must not change (the vault's verified path stays untouched).
/// <see cref="Vault.VaultCrypto"/> is never called from here.
///
/// Envelope (base64 of):
/// <c>version(1B = 0x01) ‖ keyVersion(4B, uint32 LE) ‖ nonce(12B) ‖
/// ciphertext ‖ tag(16B)</c>, stored in the <c>Content</c> column.
/// AAD is the entry Id's Guid standard string as UTF-8 bytes (encoding
/// frozen); moving a ciphertext to another entry fails authentication.
/// </summary>
public static class DiaryCrypto
{
    /// <summary>Envelope format version (single byte 0x01).</summary>
    public const byte EnvelopeVersion = 0x01;

    /// <summary>
    /// Diary Key generation. Frozen at 1 for this batch: changing the
    /// diary password only re-wraps the same Diary Key, so this never
    /// moves (plan §七 / M6).
    /// </summary>
    public const uint KeyVersion = 1;

    /// <summary>HKDF domain for the content key (scheme A, frozen).</summary>
    public const string ContentKeyDomain = "shiguang/diary-entry/v1";

    /// <summary>
    /// Reserved HKDF namespace for the future sync layer. No consumer in
    /// this batch, no derivation is constructed from it — the sync plan
    /// must define its use first (plan §三.1 / M2).
    /// </summary>
    public const string ReservedSyncDomain = "shiguang/diary-sync/v1";

    /// <summary>Diary Keys and derived content keys are 256-bit.</summary>
    public const int KeySizeBytes = 32;

    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    /// <summary>Shortest possible envelope: version + keyVersion + nonce + tag.</summary>
    public const int MinimumEnvelopeLength = 1 + 4 + NonceSizeBytes + TagSizeBytes;

    /// <summary>
    /// Derives the single content key shared by the whole library from
    /// the Diary Key. Frozen scheme A (plan §三.1 / M2): HKDF-SHA-256,
    /// empty salt, info = the domain string as UTF-8, 32-byte output.
    /// Per-entry uniqueness comes only from the per-entry random nonce.
    /// </summary>
    public static byte[] DeriveContentKey(byte[] diaryKey)
    {
        ArgumentNullException.ThrowIfNull(diaryKey);
        if (diaryKey.Length != KeySizeBytes)
        {
            throw new ArgumentException(
                $"Diary key must be {KeySizeBytes} bytes.", nameof(diaryKey));
        }

        var output = new byte[KeySizeBytes];
        // Empty salt is the frozen construction: per RFC 5869 §2.2 an
        // absent salt is a string of HashLen zeros, which is what BCL
        // HKDF applies for an empty salt span.
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            diaryKey,
            output,
            salt: ReadOnlySpan<byte>.Empty,
            info: Encoding.UTF8.GetBytes(ContentKeyDomain));
        return output;
    }

    /// <summary>
    /// Encrypts one entry's plaintext under the Diary Key (content key
    /// derived internally) with the entry Id as AAD. Returns the
    /// base64 envelope that is stored in the <c>Content</c> column.
    /// </summary>
    public static string Encrypt(byte[] diaryKey, Guid entryId, ReadOnlySpan<byte> plaintext)
    {
        var contentKey = DeriveContentKey(diaryKey);
        try
        {
            return EncryptWithContentKey(contentKey, entryId, plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    /// <summary>
    /// Decrypts a base64 envelope produced by <see cref="Encrypt"/>.
    /// Throws <see cref="CryptographicException"/> on a wrong password
    /// (wrong Diary Key), any tampering, an AAD mismatch (ciphertext
    /// moved to another entry), or an unknown envelope/key version.
    /// GCM never returns unauthenticated plaintext.
    /// </summary>
    public static byte[] Decrypt(byte[] diaryKey, Guid entryId, string envelopeBase64)
    {
        ArgumentNullException.ThrowIfNull(envelopeBase64);
        var contentKey = DeriveContentKey(diaryKey);
        try
        {
            return DecryptWithContentKey(contentKey, entryId, envelopeBase64);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    /// <summary>Encodes the envelope byte layout (no base64).</summary>
    public static byte[] EncodeEnvelope(
        uint keyVersion,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> tag)
    {
        if (nonce.Length != NonceSizeBytes)
        {
            throw new ArgumentException(
                $"Nonce must be {NonceSizeBytes} bytes.", nameof(nonce));
        }

        if (tag.Length != TagSizeBytes)
        {
            throw new ArgumentException(
                $"Tag must be {TagSizeBytes} bytes.", nameof(tag));
        }

        var envelope = new byte[MinimumEnvelopeLength + ciphertext.Length];
        envelope[0] = EnvelopeVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(envelope.AsSpan(1, 4), keyVersion);
        nonce.CopyTo(envelope.AsSpan(5, NonceSizeBytes));
        ciphertext.CopyTo(envelope.AsSpan(5 + NonceSizeBytes, ciphertext.Length));
        tag.CopyTo(envelope.AsSpan(5 + NonceSizeBytes + ciphertext.Length, TagSizeBytes));
        return envelope;
    }

    /// <summary>
    /// Decodes the envelope byte layout, validating the version byte
    /// and minimum length. Unknown key versions are returned (not
    /// rejected) here so the caller can report "unknown key version";
    /// <see cref="Decrypt"/> rejects them.
    /// </summary>
    public static DiaryEnvelope DecodeEnvelope(ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length < MinimumEnvelopeLength)
        {
            throw new CryptographicException("Diary envelope is truncated.");
        }

        if (envelope[0] != EnvelopeVersion)
        {
            throw new CryptographicException(
                $"Unsupported diary envelope version 0x{envelope[0]:X2}.");
        }

        var keyVersion = BinaryPrimitives.ReadUInt32LittleEndian(envelope.Slice(1, 4));
        var nonce = envelope.Slice(5, NonceSizeBytes).ToArray();
        var ciphertext = envelope.Slice(5 + NonceSizeBytes, envelope.Length - MinimumEnvelopeLength).ToArray();
        var tag = envelope.Slice(envelope.Length - TagSizeBytes, TagSizeBytes).ToArray();
        return new DiaryEnvelope(keyVersion, nonce, ciphertext, tag);
    }

    /// <summary>
    /// The AAD for an entry: the entry Id's Guid standard string as
    /// UTF-8 bytes. The encoding is frozen (plan §三.2 / M4).
    /// </summary>
    public static byte[] AdditionalDataForEntry(Guid entryId)
    {
        return Encoding.UTF8.GetBytes(entryId.ToString());
    }

    private static string EncryptWithContentKey(
        byte[] contentKey, Guid entryId, ReadOnlySpan<byte> plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSizeBytes];
        using var aes = new AesGcm(contentKey, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, AdditionalDataForEntry(entryId));
        return Convert.ToBase64String(EncodeEnvelope(KeyVersion, nonce, ciphertext, tag));
    }

    private static byte[] DecryptWithContentKey(
        byte[] contentKey, Guid entryId, string envelopeBase64)
    {
        byte[] envelopeBytes;
        try
        {
            envelopeBytes = Convert.FromBase64String(envelopeBase64);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Diary envelope is not valid base64.", ex);
        }

        var envelope = DecodeEnvelope(envelopeBytes);
        if (envelope.KeyVersion != KeyVersion)
        {
            throw new CryptographicException(
                $"Unknown diary key version {envelope.KeyVersion}; key material sync is required.");
        }

        var plaintext = new byte[envelope.Ciphertext.Length];
        using var aes = new AesGcm(contentKey, TagSizeBytes);
        aes.Decrypt(
            envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext,
            AdditionalDataForEntry(entryId));
        return plaintext;
    }
}
