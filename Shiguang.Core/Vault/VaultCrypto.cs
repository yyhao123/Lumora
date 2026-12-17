using System.Security.Cryptography;
using System.Text;

namespace Shiguang.Core.Vault;

/// <summary>
/// The persisted cryptographic material of one vault: everything the
/// database is allowed to hold. The vault key itself is only ever stored
/// wrapped (AES-256-GCM under the KEK derived from the master password);
/// the verification blob is the vault key encrypting a known plaintext,
/// so unlock can tell "right password" from "wrong password" before any
/// entry is touched (plan doc §3.1 / §3.3).
/// </summary>
public sealed record VaultKeyMaterial(
    VaultKdfParameters KdfParameters,
    byte[] WrappedVaultKey,
    byte[] VerificationBlob);

/// <summary>
/// AES-256-GCM primitives and the vault key hierarchy:
/// master password ──Argon2id──► KEK ──unwrap──► random Vault Key ──►
/// per-entry blobs. Changing the master password re-wraps the vault key
/// with a fresh KEK (new salt) and never touches entry data. Every blob
/// is <c>nonce(12) ‖ ciphertext ‖ tag(16)</c> with a fresh random nonce.
/// </summary>
public static class VaultCrypto
{
    /// <summary>Vault keys are 256-bit, generated once at vault creation.</summary>
    public const int VaultKeySizeBytes = 32;

    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private static readonly byte[] VerificationPlaintext =
        Encoding.UTF8.GetBytes("Shiguang vault verification v1");

    /// <summary>
    /// Creates a new vault: fresh KDF parameters (new salt), a random
    /// vault key wrapped under the KEK derived from
    /// <paramref name="masterPassword"/>, and the verification blob.
    /// Returns the material to persist plus the vault key itself (memory
    /// only — the caller owns zeroing it via the session's lock).
    /// </summary>
    public static (VaultKeyMaterial Material, byte[] VaultKey) CreateVault(string masterPassword)
    {
        return CreateVault(masterPassword, VaultKdfParameters.CreateDefault());
    }

    /// <summary>Overload with explicit KDF parameters (calibration and tests).</summary>
    public static (VaultKeyMaterial Material, byte[] VaultKey) CreateVault(
        string masterPassword,
        VaultKdfParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(masterPassword);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrEmpty(masterPassword);

        var vaultKey = RandomNumberGenerator.GetBytes(VaultKeySizeBytes);
        var material = WrapVaultKey(masterPassword, parameters, vaultKey);
        return (material, vaultKey);
    }

    /// <summary>
    /// Derives the KEK from <paramref name="masterPassword"/> and unwraps
    /// the vault key. Returns null for a wrong password or corrupted
    /// material — GCM authentication failure is the verdict, and the
    /// verification blob double-checks it before the key is handed out.
    /// </summary>
    public static byte[]? Unlock(VaultKeyMaterial material, string masterPassword)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(masterPassword);
        if (masterPassword.Length == 0)
        {
            // An empty password can never be right (creation rejects it),
            // and the KDF cannot derive from it — treat it as a wrong
            // password instead of an exceptional condition.
            return null;
        }

        var kek = Argon2idKdf.DeriveKey(masterPassword, material.KdfParameters);
        try
        {
            byte[] vaultKey;
            try
            {
                vaultKey = Decrypt(kek, material.WrappedVaultKey);
            }
            catch (CryptographicException)
            {
                return null;
            }

            try
            {
                var verification = Decrypt(vaultKey, material.VerificationBlob);
                var ok = CryptographicOperations.FixedTimeEquals(verification, VerificationPlaintext);
                CryptographicOperations.ZeroMemory(verification);
                if (!ok)
                {
                    CryptographicOperations.ZeroMemory(vaultKey);
                    return null;
                }
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(vaultKey);
                return null;
            }

            return vaultKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>
    /// Re-wraps <paramref name="vaultKey"/> under a KEK derived from the
    /// new master password, with fresh KDF parameters (new salt). Entry
    /// blobs are unaffected — this is the millisecond master-password
    /// change the key hierarchy exists for.
    /// </summary>
    public static VaultKeyMaterial ChangeMasterPassword(
        string newMasterPassword,
        byte[] vaultKey)
    {
        ArgumentNullException.ThrowIfNull(newMasterPassword);
        ArgumentNullException.ThrowIfNull(vaultKey);
        return WrapVaultKey(newMasterPassword, VaultKdfParameters.CreateDefault(), vaultKey);
    }

    /// <summary>
    /// True when <paramref name="verificationBlob"/> was produced
    /// under <paramref name="vaultKey"/> — i.e. the meta carrying
    /// it belongs to the same vault as the key in hand. Vault sync
    /// uses this to verify a server-supplied meta (adopted after a
    /// remote master-password change) really wraps THIS vault's
    /// key before replacing local meta.
    /// </summary>
    public static bool MatchesVaultKey(byte[] verificationBlob, byte[] vaultKey)
    {
        try
        {
            var verification = Decrypt(vaultKey, verificationBlob);
            try
            {
                return CryptographicOperations.FixedTimeEquals(
                    verification, VerificationPlaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(verification);
            }
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Encrypts one blob (an entry payload) under <paramref name="key"/>.</summary>
    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSizeBytes];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);

        var blob = new byte[NonceSizeBytes + ciphertext.Length + TagSizeBytes];
        nonce.CopyTo(blob, 0);
        ciphertext.CopyTo(blob, NonceSizeBytes);
        tag.CopyTo(blob, NonceSizeBytes + ciphertext.Length);
        return blob;
    }

    /// <summary>
    /// Decrypts a blob produced by <see cref="Encrypt"/>. Throws
    /// <see cref="CryptographicException"/> when the blob was tampered
    /// with or the key is wrong — GCM never returns unauthenticated
    /// plaintext.
    /// </summary>
    public static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> blob)
    {
        if (blob.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new CryptographicException("Vault blob is truncated.");
        }

        var nonce = blob[..NonceSizeBytes];
        var ciphertext = blob[NonceSizeBytes..^TagSizeBytes];
        var tag = blob[^TagSizeBytes..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    private static VaultKeyMaterial WrapVaultKey(
        string masterPassword,
        VaultKdfParameters parameters,
        byte[] vaultKey)
    {
        var kek = Argon2idKdf.DeriveKey(masterPassword, parameters);
        try
        {
            return new VaultKeyMaterial(
                parameters,
                Encrypt(kek, vaultKey),
                Encrypt(vaultKey, VerificationPlaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }
}
