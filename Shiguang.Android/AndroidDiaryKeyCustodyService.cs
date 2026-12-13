using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Shiguang.Core.Platform;

// Keystore / Keyguard calls below sit behind explicit
// OperatingSystem.IsAndroidVersionAtLeast guards where the API level
// matters (28 for StrongBox + unlocked-device-required, 31 for
// KeyInfo.getSecurityLevel); the rest is API 23+, the app's minimum.
// Same false-positive pattern as AndroidBiometricUnlockService.
#pragma warning disable CA1416

namespace Shiguang.Android;

/// <summary>
/// Android remembered-unlock custody (plan §2.2, reviews M1/M2/M5):
/// the Diary Key is wrapped under a non-exportable Android Keystore
/// AES-256-GCM key, and the wrapped blob + enabled/suspended state
/// live in one file in the app-private no-backup directory
/// (<see cref="Context.NoBackupFilesDir"/>) — never in the settings
/// database, never synced, never in cloud backup or device
/// migration. This class supplies only the platform hooks; state
/// file, failure classification and serialization live in
/// <see cref="DiaryKeyCustodyServiceBase"/>.
///
/// Frozen key parameters (review M5): AES-256, GCM, NoPadding,
/// purposes ENCRYPT|DECRYPT, <c>setUserAuthenticationRequired(false)</c>
/// (the definition of automatic entry — the lock screen is the
/// boundary), <c>setUnlockedDeviceRequired(true)</c> on API 28+ (the
/// key is usable only while the device is unlocked, which covers
/// the BFU window and every later lock), StrongBox preferred with
/// TEE fallback on API 28+, <c>setRandomizedEncryptionRequired(true)</c>
/// written explicitly with the IV taken from the Cipher (never
/// caller-supplied), 128-bit GCM tag, same-alias key deleted before
/// generation, and the generated key's <see cref="KeyInfo"/>
/// security level recorded — a software-level key is deleted and
/// enabling refused, never silently accepted. API 23–27 has neither
/// unlocked-device-required nor StrongBox; the residual exposure
/// (this process driven while the screen is locked; other apps are
/// UID-isolated from the key) is the documented plan §六 position.
///
/// Residual key copies (review M7): the managed copy handed in by
/// the session is zeroed by the session; the copy made here for the
/// Cipher call is zeroed after use. The Java-side byte array the
/// binding creates for <c>Cipher.doFinal</c> cannot be reliably
/// zeroed from managed code and may linger in the Java heap until
/// GC — recorded here honestly rather than claimed away.
/// </summary>
public sealed class AndroidDiaryKeyCustodyService : DiaryKeyCustodyServiceBase
{
    /// <summary>Keystore alias; multi-book will suffix the book id (plan §2.2).</summary>
    public const string KeyAlias = "shiguang.diary.remembered.v1";

    private const string StateFileName = "diary-remembered-unlock.v1.bin";
    private const string KeyStoreName = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";

    public AndroidDiaryKeyCustodyService()
        : base(Path.Combine(
            Application.Context.NoBackupFilesDir?.AbsolutePath
                ?? throw new InvalidOperationException("No no-backup directory on this device."),
            StateFileName))
    {
    }

    public override bool IsSupported => OperatingSystem.IsAndroidVersionAtLeast(23);

    protected override bool HasSecureLockScreen()
    {
        try
        {
            var keyguard = Application.Context.GetSystemService(Context.KeyguardService)
                as KeyguardManager;
            return keyguard?.IsDeviceSecure == true;
        }
        catch
        {
            // M2 fail-closed: an unreadable lock-screen state is
            // treated as no secure lock screen.
            return false;
        }
    }

    protected override Task<(DiaryKeyWrapOutcome Outcome, byte[]? Wrapped, DiaryKeyCustodySecurityLevel Level, string? ExceptionTypeName)>
        WrapKeyAsync(Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey, bool allowStrongBox, CancellationToken cancellationToken)
    {
        // Keystore work is synchronous binder IPC; the base class
        // serializes custody operations, so running inline is safe.
        try
        {
            DeleteAlias();

            ISecretKey key;
            if (allowStrongBox && OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                try
                {
                    key = GenerateKey(strongBox: true);
                }
                catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception)
                {
                    // E5: StrongBox preferred, TEE fallback on any
                    // StrongBox generation failure (unavailable SE,
                    // provider refusal). Delete any partial alias
                    // before regenerating; a genuine failure (e.g.
                    // no secure lock screen) fails again below and
                    // is classified by the outer handler.
                    DeleteAlias();
                    key = GenerateKey(strongBox: false);
                }
            }
            else
            {
                key = GenerateKey(strongBox: false);
            }

            var level = ReadSecurityLevel(key);
            if (level == DiaryKeyCustodySecurityLevel.Software)
            {
                // M5: never silently accept a software-level key —
                // the plan's "root cannot extract the key bytes"
                // only holds for hardware-backed keys.
                DeleteAlias();
                return Task.FromResult((
                    DiaryKeyWrapOutcome.SoftwareKeyRefused,
                    (byte[]?)null,
                    level,
                    (string?)null));
            }

            var cipher = Cipher.GetInstance(Transformation)
                ?? throw new InvalidOperationException("AES/GCM/NoPadding unavailable.");
            cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
            // M5: the IV comes from the Cipher (randomized encryption
            // is required); a caller-supplied IV would be rejected
            // by Keystore and must never be worked around.
            var iv = cipher.GetIV()
                ?? throw new InvalidOperationException("Cipher produced no IV.");
            if (iv.Length != RememberedDiaryKeyFormat.IvSizeBytes)
            {
                DeleteAlias();
                return Task.FromResult((
                    DiaryKeyWrapOutcome.TransientFailure,
                    (byte[]?)null,
                    DiaryKeyCustodySecurityLevel.Unknown,
                    (string?)"WrapShapeMismatch"));
            }

            cipher.UpdateAAD(RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));

            var plaintextCopy = diaryKey.ToArray();
            byte[] ciphertextAndTag;
            try
            {
                ciphertextAndTag = cipher.DoFinal(plaintextCopy)
                    ?? throw new InvalidOperationException("Cipher produced no output.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintextCopy);
            }

            if (ciphertextAndTag.Length
                != RememberedDiaryKeyFormat.DiaryKeySizeBytes + RememberedDiaryKeyFormat.TagSizeBytes)
            {
                DeleteAlias();
                return Task.FromResult((
                    DiaryKeyWrapOutcome.TransientFailure,
                    (byte[]?)null,
                    DiaryKeyCustodySecurityLevel.Unknown,
                    (string?)"WrapShapeMismatch"));
            }

            var wrapped = new byte[RememberedDiaryKeyFormat.WrappedSizeBytes];
            wrapped[0] = RememberedDiaryKeyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertextAndTag.CopyTo(wrapped, 1 + RememberedDiaryKeyFormat.IvSizeBytes);
            return Task.FromResult((DiaryKeyWrapOutcome.Wrapped, (byte[]?)wrapped, level, (string?)null));
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception)
        {
            DeleteAlias();
            // Android 12–14 removes/refuses unlocked-device-required
            // keys without a secure lock screen (review M2): report
            // that refusal distinctly when the lock screen is gone.
            var outcome = !HasSecureLockScreen()
                ? DiaryKeyWrapOutcome.NoSecureLockScreen
                : DiaryKeyWrapOutcome.TransientFailure;
            return Task.FromResult((outcome, (byte[]?)null, DiaryKeyCustodySecurityLevel.Unknown, (string?)ex.GetType().FullName));
        }
    }

    protected override Task<(DiaryKeyUnwrapOutcome Outcome, byte[]? DiaryKey, string? ExceptionTypeName)>
        UnwrapKeyAsync(Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
    {
        try
        {
            var keyStore = KeyStore.GetInstance(KeyStoreName)
                ?? throw new InvalidOperationException("AndroidKeyStore unavailable.");
            keyStore.Load(null);
            // NEVER cast to ISecretKey here: KeyStore.GetKey is
            // declared to return IKey, and the runtime class
            // (hidden AndroidKeyStoreSecretKey) has no managed peer
            // type implementing ISecretKey, so the .NET Android
            // wrapper's `as ISecretKey` yields null even though the
            // alias exists and the key is healthy. That cast was
            // the root cause of the 1.0.25 self-clear and the
            // 1.0.26 deterministic self-test failure
            // (exception=KeyAliasMissing on both StrongBox and TEE,
            // every attempt — device log 2026-12-12 23:06). The
            // wrap path worked only because KeyGenerator.GenerateKey
            // is declared to return ISecretKey. Cipher.Init takes
            // IKey, so no cast is needed anywhere on this path.
            var key = keyStore.GetKey(KeyAlias, null);
            if (key is null)
            {
                // H1: alias missing is NOT locally provable
                // permanence — OEMs differ in what a locked device
                // returns. Retain everything; H2 self-heal after a
                // password entry rebuilds custody if the alias is
                // truly gone. The marker distinguishes a genuinely
                // absent alias from an alias that exists but whose
                // key came back null, so the next device log can
                // tell the two apart.
                var marker = keyStore.ContainsAlias(KeyAlias)
                    ? "KeyNullButAliasPresent"
                    : "KeyAliasMissing";
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null, (string?)marker));
            }

            var iv = wrapped.Slice(1, RememberedDiaryKeyFormat.IvSizeBytes).ToArray();
            var ciphertextAndTag = wrapped.Slice(1 + RememberedDiaryKeyFormat.IvSizeBytes).ToArray();
            var cipher = Cipher.GetInstance(Transformation)
                ?? throw new InvalidOperationException("AES/GCM/NoPadding unavailable.");
            cipher.Init(
                Javax.Crypto.CipherMode.DecryptMode,
                key,
                new GCMParameterSpec(RememberedDiaryKeyFormat.TagSizeBytes * 8, iv));
            cipher.UpdateAAD(RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
            var plaintext = cipher.DoFinal(ciphertextAndTag);
            if (plaintext is null)
            {
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null, (string?)"CipherNoOutput"));
            }

            return Task.FromResult((DiaryKeyUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception or IOException)
        {
            // H1 invariant: EVERY platform unwrap failure retains
            // custody — AEADBadTagException and
            // KeyPermanentlyInvalidatedException included. On the
            // user's S23 Ultra one of these (locked-device
            // semantics of an unlocked-device-required key, or a
            // StrongBox tag failure) fired environmentally and the
            // old M1 classification self-cleared a healthy wrapped
            // key. Only the exception type's full name is reported
            // for the diagnostic log (H5/H6), never its message.
            return Task.FromResult((
                DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null, (string?)ex.GetType().FullName));
        }
    }

    protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
    {
        DeleteAlias();
        return Task.CompletedTask;
    }

    private static ISecretKey GenerateKey(bool strongBox)
    {
        var builder = new KeyGenParameterSpec.Builder(
                KeyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .SetUserAuthenticationRequired(false)
            .SetRandomizedEncryptionRequired(true);
        if (OperatingSystem.IsAndroidVersionAtLeast(28))
        {
            builder.SetUnlockedDeviceRequired(true);
            if (strongBox)
            {
                builder.SetIsStrongBoxBacked(true);
            }
        }

        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreName)
            ?? throw new InvalidOperationException("AES KeyGenerator unavailable.");
        generator.Init(builder.Build());
        return generator.GenerateKey()
            ?? throw new InvalidOperationException("Keystore generated no key.");
    }

    private static DiaryKeyCustodySecurityLevel ReadSecurityLevel(ISecretKey key)
    {
        try
        {
            var factory = SecretKeyFactory.GetInstance(key.Algorithm, KeyStoreName);
            var spec = factory?.GetKeySpec(key, Java.Lang.Class.FromType(typeof(KeyInfo)));
            if (spec is not KeyInfo info)
            {
                return DiaryKeyCustodySecurityLevel.Unknown;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                return (KeyStoreSecurityLevel)info.SecurityLevel switch
                {
                    KeyStoreSecurityLevel.Software => DiaryKeyCustodySecurityLevel.Software,
                    KeyStoreSecurityLevel.TrustedEnvironment =>
                        DiaryKeyCustodySecurityLevel.TrustedEnvironment,
                    KeyStoreSecurityLevel.Strongbox => DiaryKeyCustodySecurityLevel.StrongBox,
                    KeyStoreSecurityLevel.UnknownSecure =>
                        DiaryKeyCustodySecurityLevel.HardwareUnspecified,
                    _ => DiaryKeyCustodySecurityLevel.Unknown,
                };
            }

            return info.IsInsideSecureHardware
                ? DiaryKeyCustodySecurityLevel.HardwareUnspecified
                : DiaryKeyCustodySecurityLevel.Software;
        }
        catch
        {
            // An unreadable level is not proof of software custody;
            // Unknown is recorded as-is (M5 records, software
            // refuses — only a positive software reading refuses).
            return DiaryKeyCustodySecurityLevel.Unknown;
        }
    }

    private static void DeleteAlias()
    {
        try
        {
            var keyStore = KeyStore.GetInstance(KeyStoreName);
            keyStore?.Load(null);
            if (keyStore?.ContainsAlias(KeyAlias) == true)
            {
                keyStore.DeleteEntry(KeyAlias);
            }
        }
        catch
        {
            // Best effort: a stuck alias is deleted before the next
            // generation anyway, and an orphan key without its
            // wrapped blob unwraps nothing.
        }
    }
}
