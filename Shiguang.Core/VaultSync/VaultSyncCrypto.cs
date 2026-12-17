using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;

namespace Shiguang.Core.VaultSync;

/// <summary>
/// Vault-sync key derivation and snapshot cryptography. Every key
/// is HKDF-derived from the Vault Key under the
/// <c>shiguang/vault-sync/v1/*</c> subdomain — zero sharing with
/// diary-sync keys, so a diary-sync compromise cannot cross into
/// the vault and vice versa. The Vault Key itself is never used
/// directly here and never leaves the unlocked session except as
/// the copy the engine zeroes after each round.
/// </summary>
public static class VaultSyncCrypto
{
    public const string Domain = "shiguang/vault-sync/v1";
    public const string SnapshotLabel = Domain + "/snapshot";
    public const string FingerprintLabel = Domain + "/fingerprint";
    public const string EntryVersionLabel = Domain + "/entry-version";
    public const string ConflictLabel = Domain + "/conflict";

    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int FingerprintSizeBytes = 16;

    /// <summary>HKDF key for snapshot payload encryption. Caller zeroes.</summary>
    public static byte[] DeriveSnapshotKey(ReadOnlySpan<byte> vaultKey) =>
        Derive(vaultKey, SnapshotLabel);

    /// <summary>HKDF key for entry-version / conflict HMACs. Caller zeroes.</summary>
    public static byte[] DeriveEntryHashKey(ReadOnlySpan<byte> vaultKey) =>
        Derive(vaultKey, EntryVersionLabel);

    private static byte[] Derive(ReadOnlySpan<byte> vaultKey, string label)
    {
        if (vaultKey.Length != VaultCrypto.VaultKeySizeBytes)
        {
            throw new ArgumentException(
                $"Vault key must be {VaultCrypto.VaultKeySizeBytes} bytes.", nameof(vaultKey));
        }

        var output = new byte[32];
        HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            vaultKey,
            output,
            salt: ReadOnlySpan<byte>.Empty,
            info: Encoding.UTF8.GetBytes(label));
        return output;
    }

    /// <summary>
    /// Stable vault identity: HMAC of the fingerprint label under a
    /// dedicated HKDF subkey, truncated to 16 bytes, base64url.
    /// Same vault key ⇒ same fingerprint on every device; changing
    /// the master password does not change it; a different vault
    /// (different random vault key) never collides in practice.
    /// Reveals nothing about the vault key.
    /// </summary>
    public static string ComputeFingerprint(ReadOnlySpan<byte> vaultKey)
    {
        var key = Derive(vaultKey, FingerprintLabel);
        try
        {
            var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(FingerprintLabel));
            return SyncKeyDerivation.Base64UrlEncode(mac.AsSpan(0, FingerprintSizeBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// Content-addressed version id: HMAC over the canonical field
    /// encoding of everything that defines the version. Recomputing
    /// it on download is tamper layer three for entry data — a
    /// server that edits a blob inside a re-encrypted payload it
    /// cannot produce still fails here if it ever obtained a
    /// snapshot key, and accidental corruption is caught even
    /// before merge.
    /// </summary>
    public static string ComputeVersionId(
        ReadOnlySpan<byte> entryHashKey, VaultEntryVersionDto version)
    {
        var writer = new CanonicalPayloadWriter()
            .GuidField("entryId", version.EntryId)
            .StringField("entryType", version.EntryType)
            .Field("cipherBlob", version.CipherBlob)
            .TimestampField("createdAt", version.CreatedAt)
            .TimestampField("updatedAt", version.UpdatedAt)
            .BoolField("deleted", version.Deleted)
            .StringField("parentVersionId", version.ParentVersionId)
            .Int64Field("logicalClock", version.LogicalClock)
            .StringField("deviceId", version.DeviceId);
        foreach (var ancestor in version.Ancestors)
        {
            writer.StringField("ancestor", ancestor);
        }

        return SyncKeyDerivation.Base64UrlEncode(
            SyncKeyDerivation.ComputeHmac(entryHashKey, EntryVersionLabel, writer.ToArray()));
    }

    /// <summary>Deterministic conflict identity, identical on every device that sees the pair.</summary>
    public static string ComputeConflictId(
        ReadOnlySpan<byte> entryHashKey,
        Guid entryId,
        string winnerVersionId,
        string loserVersionId,
        VaultConflictKind kind)
    {
        var writer = new CanonicalPayloadWriter()
            .GuidField("entryId", entryId)
            .StringField("winner", winnerVersionId)
            .StringField("loser", loserVersionId)
            .StringField("kind", kind.ToString());
        return SyncKeyDerivation.Base64UrlEncode(
            SyncKeyDerivation.ComputeHmac(entryHashKey, ConflictLabel, writer.ToArray()));
    }

    /// <summary>Hash of a meta record, for change detection (not a secret).</summary>
    public static string ComputeMetaHash(VaultMetaDto meta)
    {
        var writer = new CanonicalPayloadWriter()
            .Int64Field("formatVersion", meta.FormatVersion)
            .StringField("kdfParameters", meta.KdfParameters)
            .Field("wrappedVaultKey", meta.WrappedVaultKey)
            .Field("verificationBlob", meta.VerificationBlob)
            .TimestampField("createdAt", meta.CreatedAt)
            .TimestampField("updatedAt", meta.UpdatedAt);
        return SyncKeyDerivation.Sha256Hex(writer.ToArray());
    }

    /// <summary>
    /// AAD binding a shard payload to its plaintext header: any
    /// edit to format / fingerprint / device / generations / meta
    /// makes payload decryption fail (tamper layer two).
    /// </summary>
    public static byte[] BuildHeaderAad(VaultShardDto shard)
    {
        var writer = new CanonicalPayloadWriter()
            .StringField("format", shard.Format)
            .StringField("vaultFingerprint", shard.VaultFingerprint)
            .StringField("deviceId", shard.DeviceId)
            .Int64Field("generation", shard.Generation)
            .Int64Field("metaGeneration", shard.MetaGeneration)
            .StringField("metaHash", ComputeMetaHash(shard.Meta));
        return writer.ToArray();
    }

    /// <summary>AES-256-GCM encrypt with AAD; blob = nonce ‖ ciphertext ‖ tag.</summary>
    public static byte[] EncryptWithAad(
        byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSizeBytes];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        var blob = new byte[NonceSizeBytes + ciphertext.Length + TagSizeBytes];
        nonce.CopyTo(blob, 0);
        ciphertext.CopyTo(blob, NonceSizeBytes);
        tag.CopyTo(blob, NonceSizeBytes + ciphertext.Length);
        return blob;
    }

    /// <summary>
    /// Decrypts <see cref="EncryptWithAad"/> output. Throws
    /// <see cref="CryptographicException"/> on any tampering —
    /// callers must fail closed, never fall back to local-clearing.
    /// </summary>
    public static byte[] DecryptWithAad(
        byte[] key, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> aad)
    {
        if (blob.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new CryptographicException("Vault snapshot payload is truncated.");
        }

        var nonce = blob[..NonceSizeBytes];
        var ciphertext = blob[NonceSizeBytes..^TagSizeBytes];
        var tag = blob[^TagSizeBytes..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return plaintext;
    }

    // ---- KDF parameter bounds (server-supplied meta is untrusted) ----

    // A hostile or corrupted server meta must not be able to make
    // join/unlock allocate unbounded Argon2 memory or burn CPU.
    // Bounds bracket the shipped defaults (64 MiB / 3 / 4) with
    // generous headroom for future cost raises, and reject
    // anything weaker than a sane floor as well — a downgraded
    // KDF in server meta is a tamper signal, not a convenience.
    public const int MinKdfMemoryKiB = 16 * 1024;

    // 256 MiB ceiling (P1 review should-fix): shipped default is
    // 64 MiB; 4x headroom for future cost raises without letting a
    // hostile server meta force a 1 GiB Argon2 allocation on join.
    public const int MaxKdfMemoryKiB = 256 * 1024;
    public const int MinKdfIterations = 2;
    public const int MaxKdfIterations = 10;
    public const int MinKdfParallelism = 1;
    public const int MaxKdfParallelism = 16;
    public const int MinKdfSaltBytes = 16;
    public const int MaxKdfSaltBytes = 64;

    /// <summary>
    /// Validates meta received from the server BEFORE any Argon2
    /// derivation runs on it. Returns null when acceptable, else a
    /// short machine-readable reason.
    /// </summary>
    public static string? ValidateServerMeta(VaultMetaDto meta)
    {
        ArgumentNullException.ThrowIfNull(meta);
        if (meta.FormatVersion != 1)
        {
            return "format-version";
        }

        if (!VaultKdfParameters.TryParse(meta.KdfParameters, out var parameters)
            || parameters is null)
        {
            return "kdf-parse";
        }

        if (parameters.MemorySizeKiB < MinKdfMemoryKiB
            || parameters.MemorySizeKiB > MaxKdfMemoryKiB)
        {
            return "kdf-memory";
        }

        if (parameters.Iterations < MinKdfIterations
            || parameters.Iterations > MaxKdfIterations)
        {
            return "kdf-iterations";
        }

        if (parameters.DegreeOfParallelism < MinKdfParallelism
            || parameters.DegreeOfParallelism > MaxKdfParallelism)
        {
            return "kdf-parallelism";
        }

        if (parameters.Salt.Length < MinKdfSaltBytes
            || parameters.Salt.Length > MaxKdfSaltBytes)
        {
            return "kdf-salt";
        }

        // Wrapped key = nonce(12) + 32-byte key + tag(16); verification
        // blob = nonce + known plaintext + tag. Exact-ish lengths only.
        if (meta.WrappedVaultKey.Length != 12 + VaultCrypto.VaultKeySizeBytes + 16)
        {
            return "wrapped-key-length";
        }

        if (meta.VerificationBlob.Length is < 28 or > 128)
        {
            return "verification-length";
        }

        return null;
    }

    /// <summary>
    /// Weak-master-password verdict for the enable flow: strong
    /// warning, never a hard refusal (decision pack Q4).
    /// </summary>
    public static bool IsWeakMasterPassword(string password)
    {
        var strength = PasswordStrength.Evaluate(password);
        return strength.Score <= 1 || strength.EntropyBits < 50;
    }
}
