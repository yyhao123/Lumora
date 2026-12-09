using FuX.Core.Aot.Localization;

namespace Shiguang.Core.Ssh;

/// <summary>Coarse failure buckets so the UI can say *what kind* of
/// failure happened instead of one generic line. Ported from the spike,
/// where these four buckets were earned on a real device.</summary>
public enum SshFailureKind
{
    /// <summary>Host unreachable, connection refused, or timed out.</summary>
    Network,

    /// <summary>The OS itself refused the socket (EACCES): the app is
    /// missing the INTERNET permission, so no packet ever left the
    /// device and the server was never contacted. Deliberately *not*
    /// folded into <see cref="Authentication"/> or <see cref="Network"/>:
    /// Android words this failure "Permission denied", exactly like an
    /// SSH auth refusal, and that coincidence once sent three device
    /// test rounds chasing credentials that were never the problem.</summary>
    NetworkPermission,

    /// <summary>Host-key validation / negotiation problem.</summary>
    HostKey,

    /// <summary>The server was reached but refused our credentials.</summary>
    Authentication,

    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>Trace of a single connection attempt: which authentication
/// method was used, how that attempt ended, and the raw exception it
/// produced (full type name + message, verbatim). Kept for diagnostics
/// only — the per-attempt raw text is what lets a failure be diagnosed
/// after the fact, and it is deliberately NOT part of the user-facing
/// summary (see <see cref="SshConnectException.Describe"/>).</summary>
public sealed record SshAttemptRecord(
    string Method,
    SshFailureKind Outcome,
    string ExceptionTypeName,
    string Message);

/// <summary>
/// A classified SSH connection failure. Two faces:
/// <see cref="Describe"/> is the user-facing summary — a headline for
/// the failure kind plus, when the server disclosed them, its accepted
/// authentication methods and version banner. It never contains raw
/// exception type names. The wording follows
/// <see cref="LocalizationService.Instance"/>.
/// <see cref="DescribeDiagnostic"/> keeps the spike-era per-attempt
/// trace (method, exception type, raw message) for the details area
/// and support diagnostics. Neither face can contain the password:
/// SSH.NET exception text carries server banners and auth outcomes,
/// never the credential, and this class is never constructed with it.
/// </summary>
public sealed class SshConnectException : Exception
{
    public SshConnectException(
        SshFailureKind kind,
        string detail,
        IReadOnlyList<SshAttemptRecord> attempts,
        IReadOnlyList<string>? serverSupportedMethods,
        string? serverVersion = null,
        Exception? inner = null)
        : base(detail, inner)
    {
        Kind = kind;
        Attempts = attempts;
        ServerSupportedMethods = serverSupportedMethods;
        ServerVersion = serverVersion;
    }

    public SshFailureKind Kind { get; }

    /// <summary>One record per connection attempt, in order.</summary>
    public IReadOnlyList<SshAttemptRecord> Attempts { get; }

    /// <summary>Authentication methods we tried, in order.</summary>
    public IReadOnlyList<string> AttemptedMethods => Attempts.Select(a => a.Method).ToArray();

    /// <summary>Methods the server advertised as acceptable, parsed from
    /// its USERAUTH_FAILURE responses; null when it never told us.</summary>
    public IReadOnlyList<string>? ServerSupportedMethods { get; }

    /// <summary>The server's SSH version banner (e.g.
    /// "SSH-2.0-OpenSSH_9.6"), captured from whichever attempt got far
    /// enough through the handshake to read it; null when no attempt
    /// did (e.g. the host was unreachable).</summary>
    public string? ServerVersion { get; }

    /// <summary>The user-facing headline for this failure kind, in the current language.</summary>
    public string Headline => HeadlineFor(LocalizationService.Instance);

    /// <summary>The user-facing headline for <paramref name="localizer"/>'s language.</summary>
    public string HeadlineFor(IFuXLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return Kind switch
        {
            SshFailureKind.Network => localizer.GetString("Ssh.Failure.Network"),
            SshFailureKind.NetworkPermission => localizer.GetString("Ssh.Failure.Permission"),
            SshFailureKind.HostKey => localizer.GetString("Ssh.Failure.HostKey"),
            SshFailureKind.Authentication => AuthenticationHeadline(localizer),
            _ => localizer.GetString("Ssh.Failure.Other"),
        };
    }

    /// <summary>The authentication headline names the credential the
    /// user actually used: a refused private key must not be reported
    /// as a wrong password (the attempt records carry the methods
    /// that were tried, and the key path tries exactly one).</summary>
    private string AuthenticationHeadline(IFuXLocalizer localizer) =>
        Attempts.Any(attempt => attempt.Method == "publickey")
            ? localizer.GetString("Ssh.Failure.AuthKey")
            : localizer.GetString("Ssh.Failure.AuthPassword");

    /// <summary>User-facing label for a server-advertised authentication
    /// method token. Unknown tokens pass through verbatim: an exotic
    /// method the server advertises is a fact about the server.</summary>
    private static string MethodLabel(IFuXLocalizer localizer, string method) => method switch
    {
        "password" => localizer.GetString("Vault.Password"),
        "keyboard-interactive" => localizer.GetString("Ssh.Failure.Method.Keyboard"),
        "publickey" => localizer.GetString("Ssh.Failure.Method.PublicKey"),
        "none" => localizer.GetString("Mobile.Info.None"),
        _ => method,
    };

    /// <summary>
    /// User-facing multi-line description in the current language: the
    /// headline, then the server's advertised authentication methods and
    /// version banner when known. Safe to show as-is — no exception internals.
    /// </summary>
    public string Describe() => Describe(LocalizationService.Instance);

    /// <summary>Same as <see cref="Describe()"/> for a specific localizer.</summary>
    public string Describe(IFuXLocalizer localizer)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var lines = new List<string> { HeadlineFor(localizer) };
        if (ServerSupportedMethods is { Count: > 0 })
        {
            var joined = string.Join(
                localizer.GetString("Ssh.Failure.MethodSeparator"),
                ServerSupportedMethods.Select(method => MethodLabel(localizer, method)));
            lines.Add(localizer.GetFormatString("Ssh.Failure.Methods", joined));
        }

        if (!string.IsNullOrWhiteSpace(ServerVersion))
        {
            lines.Add(localizer.GetFormatString("Ssh.Failure.Version", ServerVersion));
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Diagnostic trace: headline kind, then one line per attempt with
    /// the raw exception type name and message, then server facts. This
    /// is the spike's screenshot-grade evidence, kept for the error
    /// details area — it exists so a failure can be diagnosed without
    /// a debugger attached, not as primary UI copy.
    /// </summary>
    public string DescribeDiagnostic()
    {
        var lines = new List<string> { $"kind={Kind}" };
        foreach (var attempt in Attempts)
        {
            lines.Add($"{attempt.Method}: {attempt.ExceptionTypeName} — {attempt.Message}");
        }

        if (!string.IsNullOrWhiteSpace(ServerVersion))
        {
            lines.Add("Server version: " + ServerVersion);
        }

        if (ServerSupportedMethods is { Count: > 0 })
        {
            lines.Add("Server supports: " + string.Join(", ", ServerSupportedMethods) + ".");
        }

        if (Attempts.Count == 0 && !string.IsNullOrWhiteSpace(Message))
        {
            lines.Add("Detail: " + Message);
        }

        return string.Join("\n", lines);
    }
}
