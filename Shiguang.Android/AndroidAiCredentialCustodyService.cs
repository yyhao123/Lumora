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
using Shiguang.Core.Ai;

// Keystore / Keyguard calls sit behind explicit
// OperatingSystem.IsAndroidVersionAtLeast guards where the API
// level matters (28 StrongBox + unlocked-device-required, 31
// KeyInfo.getSecurityLevel); the rest is API 23+, the app's
// minimum. Same false-positive pattern as the diary custody.
#pragma warning disable CA1416

namespace Shiguang.Android;

/// <summary>
/// Android AI-channel credential custody: base URL + API key
/// + model wrapped as one blob under a non-exportable
/// Keystore AES-256-GCM key with an INDEPENDENT alias
/// (<see cref="KeyAlias"/>) and AAD domain
/// (<see cref="AiCredentialCustodyFormat.Domain"/>) from
/// remembered-unlock custody — clearing the AI channel never
/// touches remembered unlock or sync credentials. The wrapped blob lives in the
/// app-private no-backup directory, never in AppSettings, the
/// manifest, or a log.
///
/// Key parameters mirror the diary custody M5 bar: AES-256,
/// GCM/NoPadding, ENCRYPT|DECRYPT, user-authentication not
/// required (AI runs in the unlocked session — the
/// session is the gate), unlocked-device-required on API 28+,
/// StrongBox preferred with TEE fallback, randomized encryption
/// required with the IV taken from the Cipher, 128-bit tag,
/// same-alias key deleted before generation, and a
/// software-level key deleted with enabling refused. No secure
/// lock screen also refuses (M2 pattern).
///
/// Residual copies (M7 pattern): managed plaintext copies are
/// zeroed after use; the Java-side byte array the binding
/// creates for Cipher.doFinal cannot be reliably zeroed and may
/// linger in the Java heap until GC — recorded honestly.
/// </summary>
public sealed class AndroidAiCredentialCustodyService
    : AiCredentialCustodyServiceBase
{
    /// <summary>Independent Keystore alias (M13) — distinct from remembered-unlock's.</summary>
    public const string KeyAlias = "shiguang.ai.credentials.v1";

    private const string StateFileName = "ai-credentials.v1.bin";
    private const string KeyStoreName = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";

    public AndroidAiCredentialCustodyService()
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
            return false;
        }
    }

    protected override Task<(AiCredentialWrapOutcome, byte[]?,
        AiCredentialSecurityLevel, string?)> WrapAsync(
        ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        try
        {
            DeleteAlias();

            ISecretKey key;
            if (OperatingSystem.IsAndroidVersionAtLeast(28))
            {
                try
                {
                    key = GenerateKey(strongBox: true);
                }
                catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception)
                {
                    DeleteAlias();
                    key = GenerateKey(strongBox: false);
                }
            }
            else
            {
                key = GenerateKey(strongBox: false);
            }

            var level = ReadSecurityLevel(key);
            if (level == AiCredentialSecurityLevel.Software)
            {
                DeleteAlias();
                return Task.FromResult((
                    AiCredentialWrapOutcome.SoftwareKeyRefused, (byte[]?)null,
                    level, (string?)null));
            }

            var cipher = Cipher.GetInstance(Transformation)
                ?? throw new InvalidOperationException("AES/GCM/NoPadding unavailable.");
            cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
            var iv = cipher.GetIV()
                ?? throw new InvalidOperationException("Cipher produced no IV.");
            if (iv.Length != AiCredentialCustodyFormat.IvSizeBytes)
            {
                DeleteAlias();
                return Task.FromResult((
                    AiCredentialWrapOutcome.TransientFailure, (byte[]?)null,
                    AiCredentialSecurityLevel.Unknown, (string?)"WrapShapeMismatch"));
            }

            cipher.UpdateAAD(AiCredentialCustodyFormat.BuildAad());

            var plaintextCopy = plaintext.ToArray();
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

            var wrapped = new byte[1 + iv.Length + ciphertextAndTag.Length];
            wrapped[0] = AiCredentialCustodyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertextAndTag.CopyTo(wrapped, 1 + iv.Length);
            return Task.FromResult((
                AiCredentialWrapOutcome.Wrapped, (byte[]?)wrapped, level, (string?)null));
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception)
        {
            DeleteAlias();
            var outcome = !HasSecureLockScreen()
                ? AiCredentialWrapOutcome.NoSecureLockScreen
                : AiCredentialWrapOutcome.TransientFailure;
            return Task.FromResult((
                outcome, (byte[]?)null,
                AiCredentialSecurityLevel.Unknown, (string?)ex.GetType().FullName));
        }
    }

    protected override Task<(AiCredentialUnwrapOutcome, byte[]?, string?)> UnwrapAsync(
        ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
    {
        try
        {
            var keyStore = KeyStore.GetInstance(KeyStoreName)
                ?? throw new InvalidOperationException("AndroidKeyStore unavailable.");
            keyStore.Load(null);
            // NEVER cast to ISecretKey: GetKey returns IKey and the
            // hidden runtime class has no managed ISecretKey peer —
            // that cast caused the 1.0.25/1.0.26 custody failures.
            // Cipher.Init takes IKey; no cast is needed.
            var key = keyStore.GetKey(KeyAlias, null);
            if (key is null)
            {
                var marker = keyStore.ContainsAlias(KeyAlias)
                    ? "KeyNullButAliasPresent"
                    : "KeyAliasMissing";
                return Task.FromResult((
                    AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)marker));
            }

            var iv = wrapped.Slice(1, AiCredentialCustodyFormat.IvSizeBytes).ToArray();
            var ciphertextAndTag = wrapped
                .Slice(1 + AiCredentialCustodyFormat.IvSizeBytes).ToArray();
            var cipher = Cipher.GetInstance(Transformation)
                ?? throw new InvalidOperationException("AES/GCM/NoPadding unavailable.");
            cipher.Init(
                Javax.Crypto.CipherMode.DecryptMode,
                key,
                new GCMParameterSpec(AiCredentialCustodyFormat.TagSizeBytes * 8, iv));
            cipher.UpdateAAD(AiCredentialCustodyFormat.BuildAad());
            var plaintext = cipher.DoFinal(ciphertextAndTag);
            if (plaintext is null)
            {
                return Task.FromResult((
                    AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)"CipherNoOutput"));
            }

            return Task.FromResult((
                AiCredentialUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception or IOException)
        {
            // H1: every platform failure is transient, nothing cleared.
            return Task.FromResult((
                AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)ex.GetType().FullName));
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

    private static AiCredentialSecurityLevel ReadSecurityLevel(ISecretKey key)
    {
        try
        {
            var factory = SecretKeyFactory.GetInstance(key.Algorithm, KeyStoreName);
            var spec = factory?.GetKeySpec(key, Java.Lang.Class.FromType(typeof(KeyInfo)));
            if (spec is not KeyInfo info)
            {
                return AiCredentialSecurityLevel.Unknown;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                return (KeyStoreSecurityLevel)info.SecurityLevel switch
                {
                    KeyStoreSecurityLevel.Software => AiCredentialSecurityLevel.Software,
                    KeyStoreSecurityLevel.TrustedEnvironment =>
                        AiCredentialSecurityLevel.TrustedEnvironment,
                    KeyStoreSecurityLevel.Strongbox => AiCredentialSecurityLevel.StrongBox,
                    KeyStoreSecurityLevel.UnknownSecure =>
                        AiCredentialSecurityLevel.HardwareUnspecified,
                    _ => AiCredentialSecurityLevel.Unknown,
                };
            }

            return info.IsInsideSecureHardware
                ? AiCredentialSecurityLevel.HardwareUnspecified
                : AiCredentialSecurityLevel.Software;
        }
        catch
        {
            return AiCredentialSecurityLevel.Unknown;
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
            // Best effort: a stuck alias is deleted before the
            // next generation anyway.
        }
    }
}
