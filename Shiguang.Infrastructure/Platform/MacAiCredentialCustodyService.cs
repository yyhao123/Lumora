using System.Security.Cryptography;
using Shiguang.Core.Ai;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// macOS AI-channel credential custody: a random AES-256
/// wrapping key in the login keychain (independent account
/// <see cref="KeychainAccount"/>, so clearing the AI channel never
/// touches remembered unlock or sync), the base-URL+API-key+model JSON
/// AES-256-GCM-wrapped with the frozen domain AAD
/// (<see cref="AiCredentialCustodyFormat.BuildAad"/>) into the
/// state file as version ‖ IV ‖ ciphertext ‖ tag. Same honest tier
/// and H1 classification as <see cref="MacDiaryKeyCustodyService"/>;
/// no plaintext fallback exists.
/// </summary>
public sealed class MacAiCredentialCustodyService
    : AiCredentialCustodyServiceBase
{
    public const string StateFileName = "ai-credentials.v1.bin";
    public const string KeychainAccount = "ai-credentials.v1";

    private readonly bool _isMacOS;
    private readonly IMacKeychainStore _keychain;

    public MacAiCredentialCustodyService(string stateFilePath)
        : this(stateFilePath, OperatingSystem.IsMacOS(), new RealMacKeychainStore())
    {
    }

    internal MacAiCredentialCustodyService(
        string stateFilePath, bool isMacOS, IMacKeychainStore keychain)
        : base(stateFilePath)
    {
        _isMacOS = isMacOS;
        _keychain = keychain ?? throw new ArgumentNullException(nameof(keychain));
    }

    public override bool IsSupported => _isMacOS;

    protected override bool HasSecureLockScreen() => true;

    protected override Task<(AiCredentialWrapOutcome, byte[]?,
        AiCredentialSecurityLevel, string?)> WrapAsync(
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

            var iv = RandomNumberGenerator.GetBytes(AiCredentialCustodyFormat.IvSizeBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[AiCredentialCustodyFormat.TagSizeBytes];
            using (var aes = new AesGcm(wrapKey, AiCredentialCustodyFormat.TagSizeBytes))
            {
                aes.Encrypt(
                    iv, plaintext.Span, ciphertext, tag,
                    AiCredentialCustodyFormat.BuildAad());
            }

            var wrapped = new byte[1 + iv.Length + ciphertext.Length + tag.Length];
            wrapped[0] = AiCredentialCustodyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);
            if (!AiCredentialCustodyFormat.IsWellFormed(wrapped))
            {
                return Task.FromResult(Transient("WrapShapeMismatch"));
            }

            return Task.FromResult((
                AiCredentialWrapOutcome.Wrapped,
                (byte[]?)wrapped,
                AiCredentialSecurityLevel.MacKeychain,
                (string?)null));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }

        static (AiCredentialWrapOutcome, byte[]?,
            AiCredentialSecurityLevel, string?) Transient(string? exception) => (
                AiCredentialWrapOutcome.TransientFailure, null,
                AiCredentialSecurityLevel.Unknown, exception);
    }

    protected override Task<(AiCredentialUnwrapOutcome, byte[]?, string?)> UnwrapAsync(
        ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
    {
        // Shape: version ‖ IV ‖ ciphertext ‖ tag. Anything shorter is
        // a platform-shape failure, retained (H1) — re-entry overwrites.
        var minimum = 1 + AiCredentialCustodyFormat.IvSizeBytes
            + AiCredentialCustodyFormat.TagSizeBytes;
        if (wrapped.Length <= minimum)
        {
            return Task.FromResult((
                AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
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
                AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)ex.GetType().FullName));
        }

        if (status != 0 || wrapKey is null)
        {
            return Task.FromResult((
                AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)$"KeychainStatus{status}"));
        }

        try
        {
            if (wrapKey.Length != 32)
            {
                return Task.FromResult((
                    AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)"WrapKeyLengthInvalid"));
            }

            var iv = wrapped.Slice(1, AiCredentialCustodyFormat.IvSizeBytes);
            var ciphertext = wrapped.Slice(
                1 + AiCredentialCustodyFormat.IvSizeBytes,
                wrapped.Length - minimum);
            var tag = wrapped.Slice(wrapped.Length
                - AiCredentialCustodyFormat.TagSizeBytes);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(
                    wrapKey, AiCredentialCustodyFormat.TagSizeBytes);
                aes.Decrypt(
                    iv.Span, ciphertext.Span, tag.Span, plaintext,
                    AiCredentialCustodyFormat.BuildAad());
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return Task.FromResult((
                    AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                    (string?)ex.GetType().FullName));
            }

            return Task.FromResult((
                AiCredentialUnwrapOutcome.Unwrapped,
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
