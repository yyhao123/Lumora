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
using Shiguang.Core.Sync;

// Keystore / Keyguard calls sit behind explicit
// OperatingSystem.IsAndroidVersionAtLeast guards where the API
// level matters (28 StrongBox + unlocked-device-required, 31
// KeyInfo.getSecurityLevel); the rest is API 23+, the app's
// minimum. Same false-positive pattern as the diary custody.
#pragma warning disable CA1416

namespace Shiguang.Android;

/// <summary>
/// Android WebDAV-credential custody (plan M13): URL + username
/// + password wrapped as one blob under a non-exportable
/// Keystore AES-256-GCM key with an INDEPENDENT alias
/// (<see cref="KeyAlias"/>) and AAD domain
/// (<see cref="WebDavCredentialCustodyFormat.Domain"/>) from
/// remembered-unlock custody — clearing sync credentials never
/// touches remembered unlock, and a manual diary lock never
/// clears sync credentials. The wrapped blob lives in the
/// app-private no-backup directory, never in AppSettings, the
/// manifest, or a log.
///
/// Key parameters mirror the diary custody M5 bar: AES-256,
/// GCM/NoPadding, ENCRYPT|DECRYPT, user-authentication not
/// required (sync runs in the unlocked session, M14 — the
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
public sealed class AndroidWebDavCredentialCustodyService
    : WebDavCredentialCustodyServiceBase
{
    /// <summary>Independent Keystore alias (M13) — distinct from remembered-unlock's.</summary>
    public const string KeyAlias = "shiguang.webdav.credentials.v1";

    private const string StateFileName = "webdav-credentials.v1.bin";
    private const string KeyStoreName = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";

    public AndroidWebDavCredentialCustodyService()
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

    protected override Task<(WebDavCredentialWrapOutcome, byte[]?,
        WebDavCredentialSecurityLevel, string?)> WrapAsync(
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
            if (level == WebDavCredentialSecurityLevel.Software)
            {
                DeleteAlias();
                return Task.FromResult((
                    WebDavCredentialWrapOutcome.SoftwareKeyRefused, (byte[]?)null,
                    level, (string?)null));
            }

            var cipher = Cipher.GetInstance(Transformation)
                ?? throw new InvalidOperationException("AES/GCM/NoPadding unavailable.");
            cipher.Init(Javax.Crypto.CipherMode.EncryptMode, key);
            var iv = cipher.GetIV()
                ?? throw new InvalidOperationException("Cipher produced no IV.");
            if (iv.Length != WebDavCredentialCustodyFormat.IvSizeBytes)
            {
                DeleteAlias();
                return Task.FromResult((
                    WebDavCredentialWrapOutcome.TransientFailure, (byte[]?)null,
                    WebDavCredentialSecurityLevel.Unknown, (string?)"WrapShapeMismatch"));
            }

            cipher.UpdateAAD(WebDavCredentialCustodyFormat.BuildAad());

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
            wrapped[0] = WebDavCredentialCustodyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertextAndTag.CopyTo(wrapped, 1 + iv.Length);
            return Task.FromResult((
                WebDavCredentialWrapOutcome.Wrapped, (byte[]?)wrapped, level, (string?)null));
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception)
        {
            DeleteAlias();
            var outcome = !HasSecureLockScreen()
                ? WebDavCredentialWrapOutcome.NoSecureLockScreen
                : WebDavCredentialWrapOutcome.TransientFailure;
            return Task.FromResult((
                outcome, (byte[]?)null,
                WebDavCredentialSecurityLevel.Unknown, (string?)ex.GetType().FullName));
        }
    }

    protected override Task<(WebDavCredentialUnwrapOutcome, byte[]?, string?)> UnwrapAsync(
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
                    WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)marker));
            }

            var iv = wrapped.Slice(1, WebDavCredentialCustodyFormat.IvSizeBytes).ToArray();
            var ciphertextAndTag = wrapped
                .Slice(1 + WebDavCredentialCustodyFormat.IvSizeBytes).ToArray();
            var cipher = Cipher.GetInstance(Transformation)
                ?? throw new InvalidOperationException("AES/GCM/NoPadding unavailable.");
            cipher.Init(
                Javax.Crypto.CipherMode.DecryptMode,
                key,
                new GCMParameterSpec(WebDavCredentialCustodyFormat.TagSizeBytes * 8, iv));
            cipher.UpdateAAD(WebDavCredentialCustodyFormat.BuildAad());
            var plaintext = cipher.DoFinal(ciphertextAndTag);
            if (plaintext is null)
            {
                return Task.FromResult((
                    WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)"CipherNoOutput"));
            }

            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.Exception or IOException)
        {
            // H1: every platform failure is transient, nothing cleared.
            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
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

    private static WebDavCredentialSecurityLevel ReadSecurityLevel(ISecretKey key)
    {
        try
        {
            var factory = SecretKeyFactory.GetInstance(key.Algorithm, KeyStoreName);
            var spec = factory?.GetKeySpec(key, Java.Lang.Class.FromType(typeof(KeyInfo)));
            if (spec is not KeyInfo info)
            {
                return WebDavCredentialSecurityLevel.Unknown;
            }

            if (OperatingSystem.IsAndroidVersionAtLeast(31))
            {
                return (KeyStoreSecurityLevel)info.SecurityLevel switch
                {
                    KeyStoreSecurityLevel.Software => WebDavCredentialSecurityLevel.Software,
                    KeyStoreSecurityLevel.TrustedEnvironment =>
                        WebDavCredentialSecurityLevel.TrustedEnvironment,
                    KeyStoreSecurityLevel.Strongbox => WebDavCredentialSecurityLevel.StrongBox,
                    KeyStoreSecurityLevel.UnknownSecure =>
                        WebDavCredentialSecurityLevel.HardwareUnspecified,
                    _ => WebDavCredentialSecurityLevel.Unknown,
                };
            }

            return info.IsInsideSecureHardware
                ? WebDavCredentialSecurityLevel.HardwareUnspecified
                : WebDavCredentialSecurityLevel.Software;
        }
        catch
        {
            return WebDavCredentialSecurityLevel.Unknown;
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
