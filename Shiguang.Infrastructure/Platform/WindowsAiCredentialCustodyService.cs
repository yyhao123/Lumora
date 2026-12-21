using System.Security.Cryptography;
using Shiguang.Core.Ai;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Windows AI-channel credential custody: DPAPI
/// <see cref="DataProtectionScope.CurrentUser"/> — hardcoded,
/// never LocalMachine — with the frozen AAD label
/// (<see cref="AiCredentialCustodyFormat.BuildAad"/>) as
/// <c>additionalEntropy</c>, so the blob is bound to the
/// ai-credentials domain and cannot be replayed as a
/// remembered-unlock or WebDAV blob. The whole
/// base-URL+API-key+model JSON is protected as one blob; the
/// state file beside the database (non-roaming
/// LocalApplicationData) carries <c>version ‖ DPAPI blob</c>.
///
/// Honest tier, disclosed in the UI (M8 pattern): any process
/// running as the same Windows user can unwrap; workstation
/// lock enforces nothing. Weaker than Android hardware custody.
/// macOS/Linux/iOS get
/// <see cref="UnsupportedAiCredentialCustodyService"/> and
/// AI is unavailable there — no plaintext fallback exists.
///
/// Failure classification mirrors diary custody (H1): no
/// platform unwrap failure clears anything; a DPAPI refusal
/// (wrong user/machine/entropy/tampering — DPAPI does not
/// distinguish) is transient and re-entry overwrites.
/// </summary>
public sealed class WindowsAiCredentialCustodyService
    : AiCredentialCustodyServiceBase
{
    public const string StateFileName = "ai-credentials.v1.bin";

    private readonly bool _isWindows;
    private readonly Func<byte[], byte[], byte[]> _protect;
    private readonly Func<byte[], byte[], byte[]> _unprotect;

    public WindowsAiCredentialCustodyService(string stateFilePath)
        : this(stateFilePath, OperatingSystem.IsWindows(), DpapiProtect, DpapiUnprotect)
    {
    }

    /// <summary>
    /// Test seam: fake protect/unprotect stand in for DPAPI
    /// (entropy-bound, throwing <see cref="CryptographicException"/>
    /// on mismatch) so classification runs on Linux CI.
    /// </summary>
    internal WindowsAiCredentialCustodyService(
        string stateFilePath,
        bool isWindows,
        Func<byte[], byte[], byte[]> protect,
        Func<byte[], byte[], byte[]> unprotect)
        : base(stateFilePath)
    {
        _isWindows = isWindows;
        _protect = protect ?? throw new ArgumentNullException(nameof(protect));
        _unprotect = unprotect ?? throw new ArgumentNullException(nameof(unprotect));
    }

    public override bool IsSupported => _isWindows;

    /// <summary>DPAPI has no lock-screen gate to check (M8 pattern); the weaker tier is disclosed instead.</summary>
    protected override bool HasSecureLockScreen() => true;

    protected override Task<(AiCredentialWrapOutcome, byte[]?,
        AiCredentialSecurityLevel, string?)> WrapAsync(
        ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        try
        {
            var protectedBlob = _protect(
                plaintext.ToArray(), AiCredentialCustodyFormat.BuildAad());
            if (protectedBlob.Length == 0
                || protectedBlob.Length + 1 > AiCredentialCustodyFormat.MaxWrappedBytes)
            {
                return Task.FromResult((
                    AiCredentialWrapOutcome.TransientFailure, (byte[]?)null,
                    AiCredentialSecurityLevel.Unknown, (string?)"WrapShapeMismatch"));
            }

            var wrapped = new byte[protectedBlob.Length + 1];
            wrapped[0] = AiCredentialCustodyFormat.FormatVersion;
            protectedBlob.CopyTo(wrapped, 1);
            return Task.FromResult((
                AiCredentialWrapOutcome.Wrapped, (byte[]?)wrapped,
                AiCredentialSecurityLevel.DpapiCurrentUser, (string?)null));
        }
        catch (Exception ex) when (ex is CryptographicException
                                   or PlatformNotSupportedException)
        {
            return Task.FromResult((
                AiCredentialWrapOutcome.TransientFailure, (byte[]?)null,
                AiCredentialSecurityLevel.Unknown, (string?)ex.GetType().FullName));
        }
    }

    protected override Task<(AiCredentialUnwrapOutcome, byte[]?, string?)> UnwrapAsync(
        ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
    {
        try
        {
            var plaintext = _unprotect(
                wrapped.Slice(1).ToArray(), AiCredentialCustodyFormat.BuildAad());
            return Task.FromResult((
                AiCredentialUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
        }
        catch (Exception ex)
        {
            // H1: DPAPI refusal included — retained, transient.
            return Task.FromResult((
                AiCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
                (string?)ex.GetType().FullName));
        }
    }

    protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken) =>
        // DPAPI has no deletable platform key; deleting the state
        // file (base class) destroys the only copy of the blob.
        Task.CompletedTask;

    private static byte[] DpapiProtect(byte[] plaintext, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "DPAPI AI-credential custody is Windows-only.");
        }

        return ProtectedData.Protect(plaintext, entropy, DataProtectionScope.CurrentUser);
    }

    private static byte[] DpapiUnprotect(byte[] protectedData, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "DPAPI AI-credential custody is Windows-only.");
        }

        return ProtectedData.Unprotect(protectedData, entropy, DataProtectionScope.CurrentUser);
    }
}

