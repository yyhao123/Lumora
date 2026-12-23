using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Shiguang.Core.Attachments;

/// <summary>
/// Raised when an encrypted attachment cannot be authenticated or
/// decrypted: tampered/truncated ciphertext, a wrapped DEK that does
/// not unwrap under the current Diary Key, or missing encryption
/// metadata. Callers must surface this as "attachment damaged /
/// cannot open" — never fall back to showing ciphertext bytes.
/// </summary>
public sealed class AttachmentDecryptionException : Exception
{
    public AttachmentDecryptionException(string message)
        : base(message)
    {
    }

    public AttachmentDecryptionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Attachment file encryption (stage 1, local storage).
///
/// Key hierarchy: Diary Key ──HKDF (info
/// <c>shiguang/diary-attachment/v1</c>)──► attachment wrapping key
/// ──AES-256-GCM──► per-attachment random DEK (wrapped form stored
/// in the DiaryAttachments row, AAD-bound to attachment id + entry
/// id so metadata cannot be transplanted between rows) ──► file
/// ciphertext. Changing the diary password only re-wraps the Diary
/// Key, so attachments are untouched by a password change.
///
/// File format (<c>.sgatt</c>), all integers little-endian:
/// <code>
/// header (62 bytes):
///   magic "SGATT" (5) ‖ version (1, = 1) ‖ chunkSize uint32 ‖
///   plaintextLength int64 ‖ plaintextSha256 (32) ‖ baseNonce (12)
/// then one record per chunk:
///   cipherLength uint32 ‖ ciphertext ‖ tag (16)
/// </code>
/// Chunk i uses nonce = baseNonce with its last 8 bytes XORed with
/// the chunk index, and AAD = header ‖ chunkIndex int64 ‖ isFinal
/// byte, so the header (including the plaintext hash/length), chunk
/// order and truncation are all authenticated. Decryption verifies
/// every chunk tag, the total plaintext length and the SHA-256 in
/// the header; any mismatch raises
/// <see cref="AttachmentDecryptionException"/> and no plaintext is
/// returned as if it were good.
/// </summary>
public static class AttachmentCrypto
{
    /// <summary>HKDF domain for the attachment DEK wrapping key (frozen).</summary>
    public const string WrappingKeyDomain = "shiguang/diary-attachment/v1";

    /// <summary>On-disk suffix of an encrypted attachment file.</summary>
    public const string EncryptedExtension = ".sgatt";

    /// <summary>Current file-format / metadata encryption version.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Plaintext bytes per chunk (256 KiB).</summary>
    public const int ChunkSizeBytes = 256 * 1024;

    public const int DekSizeBytes = 32;

    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int HeaderSizeBytes = 5 + 1 + 4 + 8 + 32 + NonceSizeBytes;
    private static ReadOnlySpan<byte> Magic => "SGATT"u8;

    /// <summary>True when <paramref name="path"/> names an encrypted attachment file.</summary>
    public static bool IsEncryptedPath(string? path) =>
        path is not null
        && path.EndsWith(EncryptedExtension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The logical (body-reference / display) name of a stored file:
    /// the <c>.sgatt</c> suffix stripped. Body references keep naming
    /// the logical file so existing Markdown and the sync payload
    /// shape do not change in stage 1.
    /// </summary>
    public static string LogicalName(string storedName) =>
        IsEncryptedPath(storedName) ? storedName[..^EncryptedExtension.Length] : storedName;

    /// <summary>True when the leading bytes carry the SGATT magic.</summary>
    public static bool HasEncryptedMagic(ReadOnlySpan<byte> leadingBytes) =>
        leadingBytes.Length >= Magic.Length
        && leadingBytes[..Magic.Length].SequenceEqual(Magic);

    // ---- DEK wrap / unwrap (Diary Key side) ----

    /// <summary>
    /// Wraps <paramref name="dek"/> under the HKDF-derived attachment
    /// wrapping key. Returns <c>nonce ‖ ciphertext ‖ tag</c> for the
    /// metadata column.
    /// </summary>
    public static byte[] WrapDek(byte[] diaryKey, Guid attachmentId, Guid entryId, ReadOnlySpan<byte> dek)
    {
        if (dek.Length != DekSizeBytes)
        {
            throw new ArgumentException($"DEK must be {DekSizeBytes} bytes.", nameof(dek));
        }

        var wrappingKey = DeriveWrappingKey(diaryKey);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var ciphertext = new byte[dek.Length];
            var tag = new byte[TagSizeBytes];
            using var aes = new AesGcm(wrappingKey, TagSizeBytes);
            aes.Encrypt(nonce, dek, ciphertext, tag, WrapAdditionalData(attachmentId, entryId));
            var blob = new byte[NonceSizeBytes + ciphertext.Length + TagSizeBytes];
            nonce.CopyTo(blob, 0);
            ciphertext.CopyTo(blob, NonceSizeBytes);
            tag.CopyTo(blob, NonceSizeBytes + ciphertext.Length);
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
        }
    }

    /// <summary>
    /// Unwraps a DEK. Any failure (wrong Diary Key, tampered or
    /// transplanted metadata) raises
    /// <see cref="AttachmentDecryptionException"/>: metadata loss or
    /// corruption means the attachment cannot open, stated plainly.
    /// </summary>
    public static byte[] UnwrapDek(byte[] diaryKey, Guid attachmentId, Guid entryId, ReadOnlySpan<byte> wrappedDek)
    {
        if (wrappedDek.Length != NonceSizeBytes + DekSizeBytes + TagSizeBytes)
        {
            throw new AttachmentDecryptionException(
                "Attachment encryption metadata is missing or malformed; the attachment cannot be opened.");
        }

        var wrappingKey = DeriveWrappingKey(diaryKey);
        try
        {
            var dek = new byte[DekSizeBytes];
            using var aes = new AesGcm(wrappingKey, TagSizeBytes);
            aes.Decrypt(
                wrappedDek[..NonceSizeBytes],
                wrappedDek[NonceSizeBytes..^TagSizeBytes],
                wrappedDek[^TagSizeBytes..],
                dek,
                WrapAdditionalData(attachmentId, entryId));
            return dek;
        }
        catch (CryptographicException ex)
        {
            throw new AttachmentDecryptionException(
                "Attachment encryption metadata failed verification; the attachment cannot be opened.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
        }
    }

    private static byte[] DeriveWrappingKey(byte[] diaryKey)
    {
        ArgumentNullException.ThrowIfNull(diaryKey);
        if (diaryKey.Length != DekSizeBytes)
        {
            throw new ArgumentException(
                $"Diary key must be {DekSizeBytes} bytes.", nameof(diaryKey));
        }

        var output = new byte[DekSizeBytes];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            diaryKey,
            output,
            salt: ReadOnlySpan<byte>.Empty,
            info: Encoding.UTF8.GetBytes(WrappingKeyDomain));
        return output;
    }

    private static byte[] WrapAdditionalData(Guid attachmentId, Guid entryId) =>
        Encoding.UTF8.GetBytes(
            $"shiguang-attachment-dek-v1\n{attachmentId:D}\n{entryId:D}");

    // ---- Sync metadata envelope (stage 2) ----
    // The attachment reference inside a synced entry payload carries
    // only a random object id plus this envelope: file name, type,
    // size, plaintext hash, attachment id and the wrapped DEK all
    // live inside it, so the WebDAV server sees neither the name nor
    // a hash it could confirm a known file against. Key is HKDF-
    // derived from the Diary Key under its own domain; AAD binds the
    // entry id and the random object id, so an envelope cannot be
    // transplanted to another entry or object.

    /// <summary>HKDF domain for the sync attachment-metadata key (frozen).</summary>
    public const string MetadataKeyDomain = "shiguang/diary-attachment-meta/v1";

    /// <summary>Encrypts sync attachment metadata JSON; returns base64(nonce ‖ ciphertext ‖ tag).</summary>
    public static string EncryptMetadata(
        byte[] diaryKey, Guid entryId, string objectId, ReadOnlySpan<byte> plaintext)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectId);
        var key = DeriveMetadataKey(diaryKey);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagSizeBytes];
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag,
                MetadataAdditionalData(entryId, objectId));
            var blob = new byte[NonceSizeBytes + ciphertext.Length + TagSizeBytes];
            nonce.CopyTo(blob, 0);
            ciphertext.CopyTo(blob, NonceSizeBytes);
            tag.CopyTo(blob, NonceSizeBytes + ciphertext.Length);
            return Convert.ToBase64String(blob);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Decrypts a sync attachment-metadata envelope. Missing,
    /// malformed or tampered metadata raises
    /// <see cref="AttachmentDecryptionException"/> — the attachment
    /// cannot be identified or opened, stated plainly.
    /// </summary>
    public static byte[] DecryptMetadata(
        byte[] diaryKey, Guid entryId, string objectId, string? envelopeBase64)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectId);
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(envelopeBase64 ?? "");
        }
        catch (FormatException ex)
        {
            throw new AttachmentDecryptionException(
                "Attachment sync metadata is missing or malformed; the attachment cannot be opened.", ex);
        }

        if (blob.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new AttachmentDecryptionException(
                "Attachment sync metadata is missing or malformed; the attachment cannot be opened.");
        }

        var key = DeriveMetadataKey(diaryKey);
        try
        {
            var plaintext = new byte[blob.Length - NonceSizeBytes - TagSizeBytes];
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(
                blob.AsSpan(0, NonceSizeBytes),
                blob.AsSpan(NonceSizeBytes, plaintext.Length),
                blob.AsSpan(blob.Length - TagSizeBytes, TagSizeBytes),
                plaintext,
                MetadataAdditionalData(entryId, objectId));
            return plaintext;
        }
        catch (CryptographicException ex)
        {
            throw new AttachmentDecryptionException(
                "Attachment sync metadata failed verification; the attachment cannot be opened.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DeriveMetadataKey(byte[] diaryKey)
    {
        ArgumentNullException.ThrowIfNull(diaryKey);
        if (diaryKey.Length != DekSizeBytes)
        {
            throw new ArgumentException(
                $"Diary key must be {DekSizeBytes} bytes.", nameof(diaryKey));
        }

        var output = new byte[DekSizeBytes];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            diaryKey,
            output,
            salt: ReadOnlySpan<byte>.Empty,
            info: Encoding.UTF8.GetBytes(MetadataKeyDomain));
        return output;
    }

    private static byte[] MetadataAdditionalData(Guid entryId, string objectId) =>
        Encoding.UTF8.GetBytes(
            $"shiguang-attachment-meta-v1\n{entryId:D}\n{objectId}");

    // ---- File encrypt / decrypt (DEK side) ----

    /// <summary>Result of one file encryption: plaintext size + SHA-256 (lowercase hex).</summary>
    public sealed record EncryptResult(long PlaintextLength, string PlaintextSha256Hex);

    /// <summary>
    /// Encrypts <paramref name="plaintext"/> chunk by chunk into
    /// <paramref name="destination"/>. The header carries the
    /// plaintext length and SHA-256, so a seekable source is hashed
    /// in a first pass; an unseekable source is buffered in memory
    /// first (attachments are capped at 25 MB on the file path, and
    /// the image pick path already hands over in-memory bytes).
    /// <paramref name="limitBytes"/>, when set, aborts with
    /// <see cref="AttachmentTooLargeException"/> before the running
    /// total passes it; the caller deletes any partial output.
    /// </summary>
    public static async Task<EncryptResult> EncryptAsync(
        Stream plaintext,
        Stream destination,
        byte[] dek,
        long? limitBytes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(destination);
        ValidateDek(dek);

        Stream source = plaintext;
        MemoryStream? buffered = null;
        try
        {
            if (!plaintext.CanSeek)
            {
                buffered = new MemoryStream();
                await CopyCountingAsync(plaintext, buffered, limitBytes, cancellationToken)
                    .ConfigureAwait(false);
                buffered.Position = 0;
                source = buffered;
            }

            if (limitBytes is { } limit && source.Length - source.Position > limit)
            {
                throw new AttachmentTooLargeException(limit);
            }

            var startPosition = source.Position;
            long plaintextLength;
            byte[] plaintextHash;
            using (var sha = SHA256.Create())
            {
                plaintextLength = await HashCountingAsync(
                    source, sha, limitBytes, cancellationToken).ConfigureAwait(false);
                plaintextHash = sha.Hash!;
            }

            source.Position = startPosition;

            var baseNonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
            var header = BuildHeader(plaintextLength, plaintextHash, baseNonce);
            await destination.WriteAsync(header, cancellationToken).ConfigureAwait(false);

            using var aes = new AesGcm(dek, TagSizeBytes);
            var chunkCount = plaintextLength == 0
                ? 1
                : (plaintextLength + ChunkSizeBytes - 1) / ChunkSizeBytes;
            var plainBuffer = new byte[ChunkSizeBytes];
            var cipherBuffer = new byte[ChunkSizeBytes];
            var lengthBuffer = new byte[4];
            for (long index = 0; index < chunkCount; index++)
            {
                var expected = (int)Math.Min(
                    ChunkSizeBytes, plaintextLength - index * ChunkSizeBytes);
                if (expected < 0)
                {
                    expected = 0;
                }

                var read = await ReadExactlyAsync(
                    source, plainBuffer.AsMemory(0, expected), cancellationToken)
                    .ConfigureAwait(false);
                if (read != expected)
                {
                    throw new IOException("Attachment source ended while encrypting.");
                }

                var tag = new byte[TagSizeBytes];
                aes.Encrypt(
                    ChunkNonce(baseNonce, index),
                    plainBuffer.AsSpan(0, expected),
                    cipherBuffer.AsSpan(0, expected),
                    tag,
                    ChunkAdditionalData(header, index, index == chunkCount - 1));
                BinaryPrimitives.WriteUInt32LittleEndian(lengthBuffer, (uint)expected);
                await destination.WriteAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);
                await destination.WriteAsync(
                    cipherBuffer.AsMemory(0, expected), cancellationToken).ConfigureAwait(false);
                await destination.WriteAsync(tag, cancellationToken).ConfigureAwait(false);
            }

            return new EncryptResult(
                plaintextLength,
                Convert.ToHexString(plaintextHash).ToLowerInvariant());
        }
        finally
        {
            if (buffered is not null)
            {
                await buffered.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Decrypts an SGATT stream into <paramref name="destination"/>,
    /// verifying every chunk tag plus the header length/SHA-256.
    /// Any corruption raises
    /// <see cref="AttachmentDecryptionException"/>; bytes already
    /// written to <paramref name="destination"/> must then be
    /// discarded by the caller (the in-memory readers do).
    /// </summary>
    public static async Task DecryptAsync(
        Stream ciphertext,
        Stream destination,
        byte[] dek,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        ArgumentNullException.ThrowIfNull(destination);
        ValidateDek(dek);

        var header = new byte[HeaderSizeBytes];
        if (await ReadExactlyAsync(ciphertext, header, cancellationToken).ConfigureAwait(false)
            != HeaderSizeBytes
            || !HasEncryptedMagic(header))
        {
            throw new AttachmentDecryptionException(
                "Attachment file is not a valid encrypted attachment (bad header).");
        }

        var version = header[Magic.Length];
        if (version != CurrentVersion)
        {
            throw new AttachmentDecryptionException(
                $"Unsupported encrypted attachment format version {version}.");
        }

        var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(6, 4));
        var plaintextLength = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(10, 8));
        var expectedHash = header.AsSpan(18, 32).ToArray();
        var baseNonce = header.AsSpan(50, NonceSizeBytes).ToArray();
        if (chunkSize == 0 || chunkSize > 16 * 1024 * 1024 || plaintextLength < 0)
        {
            throw new AttachmentDecryptionException(
                "Encrypted attachment header is corrupt (chunk size / length).");
        }

        using var aes = new AesGcm(dek, TagSizeBytes);
        using var sha = SHA256.Create();
        var cipherBuffer = new byte[chunkSize];
        var plainBuffer = new byte[chunkSize];
        var lengthBuffer = new byte[4];
        long total = 0;
        long index = 0;
        while (true)
        {
            var lengthRead = await ReadExactlyAsync(
                ciphertext, lengthBuffer, cancellationToken).ConfigureAwait(false);
            if (lengthRead == 0)
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment is truncated (missing chunk).");
            }

            if (lengthRead != 4)
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment is truncated (chunk header).");
            }

            var cipherLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthBuffer);
            if (cipherLength > chunkSize)
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment is corrupt (chunk length).");
            }

            var remaining = plaintextLength - total;
            var isFinal = cipherLength == remaining;
            if (cipherLength > remaining
                || (!isFinal && cipherLength != chunkSize)
                || (remaining == 0 && cipherLength != 0))
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment is corrupt (chunk sequence).");
            }

            if (await ReadExactlyAsync(
                    ciphertext, cipherBuffer.AsMemory(0, (int)cipherLength), cancellationToken)
                    .ConfigureAwait(false) != (int)cipherLength)
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment is truncated (chunk body).");
            }

            var tag = new byte[TagSizeBytes];
            if (await ReadExactlyAsync(ciphertext, tag, cancellationToken).ConfigureAwait(false)
                != TagSizeBytes)
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment is truncated (chunk tag).");
            }

            try
            {
                aes.Decrypt(
                    ChunkNonce(baseNonce, index),
                    cipherBuffer.AsSpan(0, (int)cipherLength),
                    tag,
                    plainBuffer.AsSpan(0, (int)cipherLength),
                    ChunkAdditionalData(header, index, isFinal));
            }
            catch (CryptographicException ex)
            {
                throw new AttachmentDecryptionException(
                    "Encrypted attachment failed verification (damaged or tampered).", ex);
            }

            sha.TransformBlock(plainBuffer, 0, (int)cipherLength, null, 0);
            await destination.WriteAsync(
                plainBuffer.AsMemory(0, (int)cipherLength), cancellationToken)
                .ConfigureAwait(false);
            total += cipherLength;
            index++;
            if (isFinal)
            {
                break;
            }
        }

        // No trailing bytes may follow the final chunk.
        var extra = new byte[1];
        if (await ciphertext.ReadAsync(extra, cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new AttachmentDecryptionException(
                "Encrypted attachment has trailing data after the final chunk.");
        }

        sha.TransformFinalBlock([], 0, 0);
        if (total != plaintextLength
            || !CryptographicOperations.FixedTimeEquals(sha.Hash!, expectedHash))
        {
            throw new AttachmentDecryptionException(
                "Encrypted attachment plaintext checksum mismatch (damaged).");
        }
    }

    /// <summary>Decrypts a whole SGATT file into memory (no plaintext temp file).</summary>
    public static async Task<byte[]> DecryptToBytesAsync(
        Stream ciphertext, byte[] dek, CancellationToken cancellationToken = default)
    {
        using var output = new MemoryStream();
        await DecryptAsync(ciphertext, output, dek, cancellationToken).ConfigureAwait(false);
        return output.ToArray();
    }

    private static void ValidateDek(byte[] dek)
    {
        ArgumentNullException.ThrowIfNull(dek);
        if (dek.Length != DekSizeBytes)
        {
            throw new ArgumentException($"DEK must be {DekSizeBytes} bytes.", nameof(dek));
        }
    }

    private static byte[] BuildHeader(long plaintextLength, byte[] plaintextHash, byte[] baseNonce)
    {
        var header = new byte[HeaderSizeBytes];
        Magic.CopyTo(header);
        header[Magic.Length] = CurrentVersion;
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(6, 4), ChunkSizeBytes);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(10, 8), plaintextLength);
        plaintextHash.CopyTo(header, 18);
        baseNonce.CopyTo(header, 50);
        return header;
    }

    private static byte[] ChunkNonce(byte[] baseNonce, long index)
    {
        var nonce = (byte[])baseNonce.Clone();
        var counter = BinaryPrimitives.ReadUInt64LittleEndian(nonce.AsSpan(4, 8))
            ^ (ulong)index;
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.AsSpan(4, 8), counter);
        return nonce;
    }

    private static byte[] ChunkAdditionalData(byte[] header, long index, bool isFinal)
    {
        var aad = new byte[header.Length + 8 + 1];
        header.CopyTo(aad, 0);
        BinaryPrimitives.WriteInt64LittleEndian(aad.AsSpan(header.Length, 8), index);
        aad[^1] = isFinal ? (byte)1 : (byte)0;
        return aad;
    }

    private static async Task<long> CopyCountingAsync(
        Stream source, Stream destination, long? limitBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (limitBytes is { } limit && total > limit)
            {
                throw new AttachmentTooLargeException(limit);
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
        }

        return total;
    }

    private static async Task<long> HashCountingAsync(
        Stream source, SHA256 sha, long? limitBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (limitBytes is { } limit && total > limit)
            {
                throw new AttachmentTooLargeException(limit);
            }

            sha.TransformBlock(buffer, 0, read, null, 0);
        }

        sha.TransformFinalBlock([], 0, 0);
        return total;
    }

    private static async Task<int> ReadExactlyAsync(
        Stream source, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await source.ReadAsync(buffer[total..], cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
