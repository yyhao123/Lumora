using System.Security.Cryptography;
using Shiguang.Core.Sync;

namespace Shiguang.Infrastructure.Sync;

/// <summary>
/// Windows WebDAV-credential custody (plan M13): DPAPI
/// <see cref="DataProtectionScope.CurrentUser"/> — hardcoded,
/// never LocalMachine — with the frozen AAD label
/// (<see cref="WebDavCredentialCustodyFormat.BuildAad"/>) as
/// <c>additionalEntropy</c>, so the blob is bound to the
/// webdav-credentials domain and cannot be replayed as a
/// remembered-unlock blob or vice versa. The whole
/// URL+username+password JSON is protected as one blob; the
/// state file beside the database (non-roaming
/// LocalApplicationData) carries <c>version ‖ DPAPI blob</c>.
///
/// Honest tier, disclosed in the UI (M8 pattern): any process
/// running as the same Windows user can unwrap; workstation
/// lock enforces nothing. Weaker than Android hardware custody.
/// macOS/Linux/iOS get
/// <see cref="UnsupportedWebDavCredentialCustodyService"/> and
/// sync is unavailable there — no plaintext fallback exists.
///
/// Failure classification mirrors diary custody (H1): no
/// platform unwrap failure clears anything; a DPAPI refusal
/// (wrong user/machine/entropy/tampering — DPAPI does not
/// distinguish) is transient and re-entry overwrites.
/// </summary>
public sealed class WindowsWebDavCredentialCustodyService
    : WebDavCredentialCustodyServiceBase
{
    public const string StateFileName = "webdav-credentials.v1.bin";

    private readonly bool _isWindows;
    private readonly Func<byte[], byte[], byte[]> _protect;
    private readonly Func<byte[], byte[], byte[]> _unprotect;

    public WindowsWebDavCredentialCustodyService(string stateFilePath)
        : this(stateFilePath, OperatingSystem.IsWindows(), DpapiProtect, DpapiUnprotect)
    {
    }

    /// <summary>
    /// Test seam: fake protect/unprotect stand in for DPAPI
    /// (entropy-bound, throwing <see cref="CryptographicException"/>
    /// on mismatch) so classification runs on Linux CI.
    /// </summary>
    internal WindowsWebDavCredentialCustodyService(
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

    protected override Task<(WebDavCredentialWrapOutcome, byte[]?,
        WebDavCredentialSecurityLevel, string?)> WrapAsync(
        ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)
    {
        try
        {
            var protectedBlob = _protect(
                plaintext.ToArray(), WebDavCredentialCustodyFormat.BuildAad());
            if (protectedBlob.Length == 0
                || protectedBlob.Length + 1 > WebDavCredentialCustodyFormat.MaxWrappedBytes)
            {
                return Task.FromResult((
                    WebDavCredentialWrapOutcome.TransientFailure, (byte[]?)null,
                    WebDavCredentialSecurityLevel.Unknown, (string?)"WrapShapeMismatch"));
            }

            var wrapped = new byte[protectedBlob.Length + 1];
            wrapped[0] = WebDavCredentialCustodyFormat.FormatVersion;
            protectedBlob.CopyTo(wrapped, 1);
            return Task.FromResult((
                WebDavCredentialWrapOutcome.Wrapped, (byte[]?)wrapped,
                WebDavCredentialSecurityLevel.DpapiCurrentUser, (string?)null));
        }
        catch (Exception ex) when (ex is CryptographicException
                                   or PlatformNotSupportedException)
        {
            return Task.FromResult((
                WebDavCredentialWrapOutcome.TransientFailure, (byte[]?)null,
                WebDavCredentialSecurityLevel.Unknown, (string?)ex.GetType().FullName));
        }
    }

    protected override Task<(WebDavCredentialUnwrapOutcome, byte[]?, string?)> UnwrapAsync(
        ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
    {
        try
        {
            var plaintext = _unprotect(
                wrapped.Slice(1).ToArray(), WebDavCredentialCustodyFormat.BuildAad());
            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
        }
        catch (Exception ex)
        {
            // H1: DPAPI refusal included — retained, transient.
            return Task.FromResult((
                WebDavCredentialUnwrapOutcome.PlatformFailure, (byte[]?)null,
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
                "DPAPI WebDAV-credential custody is Windows-only.");
        }

        return ProtectedData.Protect(plaintext, entropy, DataProtectionScope.CurrentUser);
    }

    private static byte[] DpapiUnprotect(byte[] protectedData, byte[] entropy)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(
                "DPAPI WebDAV-credential custody is Windows-only.");
        }

        return ProtectedData.Unprotect(protectedData, entropy, DataProtectionScope.CurrentUser);
    }
}

/// <summary>
/// No-platform-secure-storage default (macOS/Linux/iOS, plan
/// M13): sync is unavailable and the UI states why. There is
/// deliberately no plaintext fallback — storing the password
/// unprotected would be worse than not offering sync.
/// </summary>
public sealed class UnsupportedWebDavCredentialCustodyService
    : IWebDavCredentialCustodyService
{
    public bool IsSupported => false;

    public Action<string>? DiagnosticSink { get; set; }

    public Task<WebDavCredentialStoreResult> StoreAsync(
        WebDavCredentials credentials, CancellationToken cancellationToken = default) =>
        Task.FromResult(WebDavCredentialStoreResult.Unsupported);

    public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult(WebDavCredentialRetrieveResult.Fail(
            WebDavCredentialRetrieveOutcome.Unsupported));

    public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(true);
}
