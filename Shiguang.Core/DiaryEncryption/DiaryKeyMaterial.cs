using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.Vault;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// The persisted cryptographic material of the diary key hierarchy
/// (Phase 3 B1, plan §三.1/§三.3, M1/M5/M6): everything the database is
/// allowed to hold. The Diary Key itself is only ever stored wrapped
/// (AES-256-GCM under the KEK derived from the diary password); the
/// verification blob is the Diary Key encrypting a known plaintext, so
/// unlock can tell "right password" from "wrong password" before any
/// entry is touched.
///
/// This mirrors the vault's three-level hierarchy but the material is
/// fully isolated: a separate table (<c>DiaryEncryptionMeta</c>), a
/// separate random salt, separate KDF parameters, and a different
/// verification plaintext — the vault key can never open the diary and
/// the diary key can never open the vault.
///
/// Changing the diary password only re-wraps the same Diary Key with a
/// fresh KEK (new salt); entry ciphertext is untouched and
/// <c>KeyVersion</c> (the Diary Key generation, frozen at 1) does not
/// move. The re-wrap itself is millisecond-scale — that excludes the
/// Argon2id derivation of the new KEK, which costs ~a second (plan
/// §三.1 / L6). The sync manifest's <c>WrappedKeyGeneration</c> is a
/// separate counter owned by the sync layer: it increments on every
/// re-wrap, while <c>KeyVersion</c> stays 1.
/// </summary>
public sealed record DiaryKeyMaterial(
    VaultKdfParameters KdfParameters,
    byte[] WrappedDiaryKey,
    byte[] VerificationBlob)
{
    /// <summary>Diary keys are 256-bit, generated once at setup.</summary>
    public const int DiaryKeySizeBytes = 32;

    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    /// <summary>
    /// Fixed verification plaintext. Deliberately different from the
    /// vault's <c>"Shiguang vault verification v1"</c> (plan §三.3 / M5).
    /// </summary>
    public static readonly byte[] VerificationPlaintext =
        Encoding.UTF8.GetBytes("Shiguang diary verification v1");

    /// <summary>
    /// Creates diary key material: fresh KDF parameters (new salt), a
    /// random Diary Key wrapped under the KEK derived from
    /// <paramref name="password"/>, and the verification blob.
    /// Returns the material to persist plus the Diary Key itself (memory
    /// only — the caller owns zeroing it when locking).
    /// </summary>
    public static (DiaryKeyMaterial Material, byte[] DiaryKey) Create(string password)
    {
        return Create(password, VaultKdfParameters.CreateDefault());
    }

    /// <summary>Overload with explicit KDF parameters (calibration and tests).</summary>
    public static (DiaryKeyMaterial Material, byte[] DiaryKey) Create(
        string password, VaultKdfParameters parameters)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrEmpty(password);

        var diaryKey = RandomNumberGenerator.GetBytes(DiaryKeySizeBytes);
        var material = WrapDiaryKey(password, parameters, diaryKey);
        return (material, diaryKey);
    }

    /// <summary>
    /// Derives the KEK from <paramref name="password"/> and unwraps the
    /// Diary Key. Returns null for a wrong password or corrupted
    /// material — GCM authentication failure is the verdict, and the
    /// verification blob double-checks it before the key is handed out.
    /// The optional <paramref name="timingSink"/> receives the Argon2id
    /// derivation time of this unlock (the KDF calibration signal, plan
    /// §三.1 / M16); it is invoked exactly once per derivation actually
    /// performed — the empty-password early return below never derives
    /// and therefore never invokes it, and a wrong password still
    /// invokes it exactly once.
    /// </summary>
    public static byte[]? Unlock(
        DiaryKeyMaterial material, string password, Action<TimeSpan>? timingSink = null)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(password);
        if (password.Length == 0)
        {
            // An empty password can never be right (creation rejects it),
            // and the KDF cannot derive from it — treat it as a wrong
            // password instead of an exceptional condition.
            return null;
        }

        var (kek, elapsed) = Argon2idKdf.DeriveKeyTimed(password, material.KdfParameters);
        timingSink?.Invoke(elapsed);
        try
        {
            byte[] diaryKey;
            try
            {
                diaryKey = Decrypt(kek, material.WrappedDiaryKey);
            }
            catch (CryptographicException)
            {
                return null;
            }

            try
            {
                var verification = Decrypt(diaryKey, material.VerificationBlob);
                var ok = CryptographicOperations.FixedTimeEquals(verification, VerificationPlaintext);
                CryptographicOperations.ZeroMemory(verification);
                if (!ok)
                {
                    CryptographicOperations.ZeroMemory(diaryKey);
                    return null;
                }
            }
            catch (CryptographicException)
            {
                CryptographicOperations.ZeroMemory(diaryKey);
                return null;
            }

            return diaryKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>
    /// Re-wraps <paramref name="diaryKey"/> under a KEK derived from the
    /// new password, with fresh KDF parameters (new salt). Entry blobs
    /// are unaffected. The caller owns the sync manifest's
    /// <c>WrappedKeyGeneration</c> increment; <c>KeyVersion</c> is not
    /// part of this material and never changes here.
    /// </summary>
    public static DiaryKeyMaterial ChangePassword(string newPassword, byte[] diaryKey)
    {
        ArgumentNullException.ThrowIfNull(newPassword);
        ArgumentNullException.ThrowIfNull(diaryKey);
        return WrapDiaryKey(newPassword, VaultKdfParameters.CreateDefault(), diaryKey);
    }

    /// <summary>Overload with explicit KDF parameters (KDF upgrade and tests).</summary>
    public static DiaryKeyMaterial ChangePassword(
        string newPassword, VaultKdfParameters parameters, byte[] diaryKey)
    {
        ArgumentNullException.ThrowIfNull(newPassword);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(diaryKey);
        return WrapDiaryKey(newPassword, parameters, diaryKey);
    }

    /// <summary>
    /// Verifies a verification blob against a Diary Key without
    /// unwrapping anything: true only when the blob decrypts to the
    /// diary verification plaintext.
    /// </summary>
    public static bool VerifyVerificationBlob(byte[] diaryKey, byte[] verificationBlob)
    {
        ArgumentNullException.ThrowIfNull(diaryKey);
        ArgumentNullException.ThrowIfNull(verificationBlob);
        try
        {
            var verification = Decrypt(diaryKey, verificationBlob);
            var ok = CryptographicOperations.FixedTimeEquals(verification, VerificationPlaintext);
            CryptographicOperations.ZeroMemory(verification);
            return ok;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static DiaryKeyMaterial WrapDiaryKey(
        string password, VaultKdfParameters parameters, byte[] diaryKey)
    {
        var kek = Argon2idKdf.DeriveKey(password, parameters);
        try
        {
            return new DiaryKeyMaterial(
                parameters,
                Encrypt(kek, diaryKey),
                Encrypt(diaryKey, VerificationPlaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    /// <summary>One AES-256-GCM blob: <c>nonce(12) ‖ ciphertext ‖ tag(16)</c>.</summary>
    private static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext)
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

    private static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> blob)
    {
        if (blob.Length < NonceSizeBytes + TagSizeBytes)
        {
            throw new CryptographicException("Diary key blob is truncated.");
        }

        var nonce = blob[..NonceSizeBytes];
        var ciphertext = blob[NonceSizeBytes..^TagSizeBytes];
        var tag = blob[^TagSizeBytes..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }
}
