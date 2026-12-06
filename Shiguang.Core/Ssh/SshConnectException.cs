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
/// <see cref="Describe"/> is the user-facing summary — a Chinese
/// headline for the failure kind plus, when the server disclosed them,
/// its accepted authentication methods and version banner. It never
/// contains raw exception type names.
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

    /// <summary>The user-facing headline for this failure kind (final copy, B3).</summary>
    public string Headline => Kind switch
    {
        SshFailureKind.Network => "网络不可达或连接超时，请检查网络连接与服务器地址。",
        SshFailureKind.NetworkPermission => "系统拒绝了网络访问：应用缺少联网权限，连接未能发出。",
        SshFailureKind.HostKey => "主机密钥协商失败，无法确认服务器身份。",
        SshFailureKind.Authentication => AuthenticationHeadline,
        _ => "连接失败，请稍后重试。",
    };

    /// <summary>The authentication headline names the credential the
    /// user actually used: a refused private key must not be reported
    /// as a wrong password (the attempt records carry the methods
    /// that were tried, and the key path tries exactly one).</summary>
    private string AuthenticationHeadline =>
        Attempts.Any(attempt => attempt.Method == "publickey")
            ? "服务器拒绝了这把私钥：该账号没有授权对应的公钥，或服务器不允许公钥登录。"
            : "服务器拒绝了登录：用户名或密码不正确，或服务器不允许这种登录方式。";

    /// <summary>User-facing Chinese label for a server-advertised
    /// authentication method token. Unknown tokens pass through
    /// verbatim: an exotic method the server advertises is a fact
    /// about the server, and inventing a translation for it would
    /// hide that fact.</summary>
    private static string MethodLabel(string method) => method switch
    {
        "password" => "密码",
        "keyboard-interactive" => "键盘交互（问答式）",
        "publickey" => "公钥",
        "none" => "无",
        _ => method,
    };

    /// <summary>
    /// User-facing multi-line description: the headline, then the
    /// server's advertised authentication methods and version banner
    /// when known. Safe to show as-is — no exception internals.
    /// </summary>
    public string Describe()
    {
        var lines = new List<string> { Headline };
        if (ServerSupportedMethods is { Count: > 0 })
        {
            lines.Add("服务器支持的登录方式："
                + string.Join("、", ServerSupportedMethods.Select(MethodLabel)) + "。");
        }

        if (!string.IsNullOrWhiteSpace(ServerVersion))
        {
            lines.Add("服务器版本：" + ServerVersion);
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
