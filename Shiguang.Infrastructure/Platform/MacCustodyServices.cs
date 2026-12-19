using System.Security.Cryptography;
using Shiguang.Core.Platform;
using Shiguang.Core.Sync;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// macOS remembered-unlock custody: the desktop counterpart of the
/// Android Keystore and Windows DPAPI implementations, built on
/// Keychain Services. A random AES-256 wrapping key lives in the
/// login keychain (account <see cref="KeychainAccount"/>); the Diary
/// Key is wrapped into the exact same version-1 envelope the shared
/// state file carries (version ‖ IV ‖ ciphertext ‖ tag, AAD =
/// <see cref="RememberedDiaryKeyFormat.BuildAad"/>), so the envelope
/// stays bound to the domain, book id and key version — a state file
/// copied to another Mac unwraps nothing without that Mac's keychain
/// item, and the keychain item alone unwraps nothing without the
/// state file.
///
/// Honest tier, disclosed in the UI: the login keychain unlocks with
/// the macOS account; any process running as the same user that the
/// item ACL admits (or that the user approves at the prompt) can read
/// the wrapping key. Weaker than Android hardware custody, comparable
/// to Windows DPAPI CurrentUser. Recorded level:
/// <see cref="DiaryKeyCustodySecurityLevel.MacKeychain"/>.
///
/// Failure classification mirrors the other platforms (M1/H1): no
/// platform failure clears custody — keychain item missing, ACL
/// refusal, wrong length and AES-GCM tag failure are all retained and
/// fall back to the password; a password entry self-heals by
/// re-storing. Clearing deletes the keychain item (best effort) with
/// the state file.
/// </summary>
public sealed class MacDiaryKeyCustodyService : DiaryKeyCustodyServiceBase
{
    public const string StateFileName = WindowsDiaryKeyCustodyService.StateFileName;
    public const string KeychainAccount = "diary-remembered-unlock.v1";

    private readonly bool _isMacOS;
    private readonly IMacKeychainStore _keychain;

    public MacDiaryKeyCustodyService(string stateFilePath)
        : this(stateFilePath, OperatingSystem.IsMacOS(), new RealMacKeychainStore())
    {
    }

    internal MacDiaryKeyCustodyService(
        string stateFilePath, bool isMacOS, IMacKeychainStore keychain)
        : base(stateFilePath)
    {
        _isMacOS = isMacOS;
        _keychain = keychain ?? throw new ArgumentNullException(nameof(keychain));
    }

    public override bool IsSupported => _isMacOS;

    /// <summary>Keychain has no lock-screen gate to check; the tier is disclosed instead (M8 pattern).</summary>
    protected override bool HasSecureLockScreen() => true;

    protected override Task<(DiaryKeyWrapOutcome, byte[]?,
        DiaryKeyCustodySecurityLevel, string?)> WrapKeyAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> diaryKey,
        bool allowStrongBox,
        CancellationToken cancellationToken)
    {
        var aad = RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion);
        var wrapKey = RandomNumberGenerator.GetBytes(
            RememberedDiaryKeyFormat.DiaryKeySizeBytes);
        try
        {
            int status;
            try
            {
                status = _keychain.Set(KeychainAccount, wrapKey);
            }
            catch (Exception ex)
            {
                return Task.FromResult(TransientWrap(ex.GetType().FullName));
            }

            if (status != 0)
            {
                return Task.FromResult(TransientWrap($"KeychainStatus{status}"));
            }

            var iv = RandomNumberGenerator.GetBytes(RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = new byte[diaryKey.Length];
            var tag = new byte[RememberedDiaryKeyFormat.TagSizeBytes];
            using (var aes = new AesGcm(wrapKey, RememberedDiaryKeyFormat.TagSizeBytes))
            {
                aes.Encrypt(iv, diaryKey.Span, ciphertext, tag, aad);
            }

            var wrapped = new byte[RememberedDiaryKeyFormat.WrappedSizeBytes];
            wrapped[0] = RememberedDiaryKeyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);
            return Task.FromResult((
                DiaryKeyWrapOutcome.Wrapped,
                (byte[]?)wrapped,
                DiaryKeyCustodySecurityLevel.MacKeychain,
                (string?)null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }

        static (DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)
            TransientWrap(string? exception) => (
                DiaryKeyWrapOutcome.TransientFailure, null,
                DiaryKeyCustodySecurityLevel.Unknown, exception);
    }

    protected override Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> wrapped,
        CancellationToken cancellationToken)
    {
        int status;
        byte[]? wrapKey;
        try
        {
            (status, wrapKey) = _keychain.Get(KeychainAccount);
        }
        catch (Exception ex)
        {
            return Task.FromResult((
                DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)ex.GetType().FullName));
        }

        if (status != 0 || wrapKey is null)
        {
            // H1: item missing / ACL refusal — retained, not cleared.
            return Task.FromResult((
                DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)$"KeychainStatus{status}"));
        }

        try
        {
            if (wrapKey.Length != RememberedDiaryKeyFormat.DiaryKeySizeBytes)
            {
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)"WrapKeyLengthInvalid"));
            }

            var aad = RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion);
            var iv = wrapped.Slice(1, RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = wrapped.Slice(
                1 + RememberedDiaryKeyFormat.IvSizeBytes,
                RememberedDiaryKeyFormat.DiaryKeySizeBytes);
            var tag = wrapped.Slice(1 + RememberedDiaryKeyFormat.IvSizeBytes
                + RememberedDiaryKeyFormat.DiaryKeySizeBytes);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
                aes.Decrypt(iv.Span, ciphertext.Span, tag.Span, plaintext, aad);
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return Task.FromResult((
                    DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)ex.GetType().FullName));
            }

            return Task.FromResult((
                DiaryKeyUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            _keychain.Delete(KeychainAccount);
        }
        catch (Exception)
        {
            // Best effort per the base contract; a leftover wrapping
            // key without a state file unwraps nothing on its own and
            // is overwritten by the next enable.
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// macOS WebDAV-credential custody (plan M13): a random AES-256
/// wrapping key in the login keychain (independent account
/// <see cref="KeychainAccount"/>, so clearing sync credentials never
/// touches remembered unlock), the URL+username+password JSON
/// AES-256-GCM-wrapped with the frozen domain AAD
/// (<see cref="WebDavCredentialCustodyFormat.BuildAad"/>) into the
/// state file as version ‖ IV ‖ ciphertext ‖ tag. Same honest tier
/// and H1 classification as <see cref="MacDiaryKeyCustodyService"/>;
/// no plaintext fallback exists.
/// </summary>
public sealed class MacWebDavCredentialCustodyService
    : WebDavCredentialCustodyServiceBase
{
    public const string StateFileName = "webdav-credentials.v1.bin";
    public const string KeychainAccount = "webdav-credentials.v1";

    private readonly bool _isMacOS;
    private readonly IMacKeychainStore _keychain;

    public MacWebDavCredentialCustodyService(string stateFilePath)
        : this(stateFilePath, OperatingSystem.IsMacOS(), new RealMacKeychainStore())
    {
    }

    internal MacWebDavCredentialCustodyService(
        string stateFilePath, bool isMacOS, IMacKeychainStore keychain)
        : base(stateFilePath)
    {
        _isMacOS = isMacOS;
        _keychain = keychain ?? throw new ArgumentNullException(nameof(keychain));
    }

    public override bool IsSupported => _isMacOS;

    protected override bool HasSecureLockScreen() => true;

    protected override Task<(WebDavCredentialWrapOutcome, byte[]?,
        WebDavCredentialSecurityLevel, string?)> WrapAsync(
        ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        var wrapKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            int status;
            try
            {
                status = _keychain.Set(KeychainAccount, wrapKey);
            }
            catch (Exception ex)
            {
                return Task.FromResult(Transient(ex.GetType().FullName));
            }

            if (status != 0)
            {
                return Task.FromResult(Transient($"KeychainStatus{status}"));
            }

            var iv = RandomNumberGenerator.GetBytes(WebDavCredentialCustodyFormat.IvSizeBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[WebDavCredentialCustodyFormat.TagSizeBytes];
            using (var aes = new AesGcm(wrapKey, WebDavCredentialCustodyFormat.TagSizeBytes))
            {
                aes.Encrypt(
                    iv, plaintext.Span, ciphertext, tag,
                    WebDavCredentialCustodyFormat.BuildAad());
            }

            var wrapped = new byte[1 + iv.Length + ciphertext.Length + tag.Length];
            wrapped[0] = WebDavCredentialCustodyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);
            if (!WebDavCredentialCustodyFormat.IsWellFormed(wrapped))
            {
                return Task.FromResult(Transient("WrapShapeMismatch"));
            }

            return Task.FromResult((
                WebDavCredentialWrapOutcome.Wrapped,
                (byte[]?)wrapped,
                WebDavCredentialSecurityLevel.MacKeychain,
                (string?)null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }

        static (WebDavCredentialWrapOutcome, byte[]?,
            WebDavCredentialSecurityLevel, string?) Transient(string? exception) => (
                WebDavCredentialWrapOutcome.TransientFailure, null,
                WebDavCredentialSecurityLevel.Unknown, exception);
    }

    protected override Task<(WebDavCredentialUnwrapOutcome, byte[]?, string?)> UnwrapAsync(
        ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
    {
        // Shape: version ‖ IV ‖ ciphertext ‖ tag. Anything shorter is
        // a platform-shape failure, retained (H1) — re-entry overwrites.
        var minimum = 1 + WebDavCredentialCustodyFormat.IvSizeBytes
            + WebDavCredentialCustodyFormat.TagSizeBytes;
        if (wrapped.Length <= minimum)
        {
            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)"WrapShapeMismatch"));
        }

        int status;
        byte[]? wrapKey;
        try
        {
            (status, wrapKey) = _keychain.Get(KeychainAccount);
        }
        catch (Exception ex)
        {
            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)ex.GetType().FullName));
        }

        if (status != 0 || wrapKey is null)
        {
            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)$"KeychainStatus{status}"));
        }

        try
        {
            if (wrapKey.Length != 32)
            {
                return Task.FromResult((
                    WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)"WrapKeyLengthInvalid"));
            }

            var iv = wrapped.Slice(1, WebDavCredentialCustodyFormat.IvSizeBytes);
            var ciphertext = wrapped.Slice(
                1 + WebDavCredentialCustodyFormat.IvSizeBytes,
                wrapped.Length - minimum);
            var tag = wrapped.Slice(wrapped.Length
                - WebDavCredentialCustodyFormat.TagSizeBytes);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(
                    wrapKey, WebDavCredentialCustodyFormat.TagSizeBytes);
                aes.Decrypt(
                    iv.Span, ciphertext.Span, tag.Span, plaintext,
                    WebDavCredentialCustodyFormat.BuildAad());
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return Task.FromResult((
                    WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)ex.GetType().FullName));
            }

            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.Unwrapped,
                (byte[]?)plaintext, (string?)null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }
    }

    protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
    {
        try
        {
            _keychain.Delete(KeychainAccount);
        }
        catch (Exception)
        {
            // Best effort; see MacDiaryKeyCustodyService.
        }

        return Task.CompletedTask;
    }
}
