using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Shiguang.Core.Sync;

/// <summary>
/// The user's WebDAV credentials as one custody blob (plan M13):
/// server URL, username and password/app-password are wrapped
/// together because the URL path itself may embed the account name
/// or a token and is treated as secret. Instances exist only in
/// memory between custody retrieval and client construction;
/// <see cref="ToString"/> is redacted so an accidental log line or
/// exception dump cannot leak the password.
/// </summary>
public sealed record WebDavCredentials(string ServerUrl, string Username, string Password)
{
    public override string ToString() => "WebDavCredentials(redacted)";
}

/// <summary>
/// Outcome of assessing a user-entered server URL against the
/// transport-security rules (plan §五 B1): https by default; plain
/// http only to a loopback/LAN host and only behind an explicit
/// risk acknowledgement the UI must collect first.
/// </summary>
public sealed record WebDavEndpointAssessment(
    Uri Endpoint,
    bool IsHttps,
    bool IsLocalNetwork,
    bool RequiresInsecureRiskAcknowledgement,
    string ServerBindingFingerprint);

/// <summary>
/// Transport-security gate + server-binding identity (plan §五 B1,
/// M13). Pure functions, no I/O: the wizard (B3) calls
/// <see cref="Assess"/> to decide which warnings to show, and the
/// client factory calls it again before constructing a transport,
/// so no code path can reach the network with an unassessed URL.
///
/// Server binding: credentials, probe results, the library marker
/// identity and the manifest watermark are all bound to
/// (normalized URL + username) via
/// <see cref="WebDavEndpointAssessment.ServerBindingFingerprint"/>.
/// Pointing the same install at a different URL or account is a
/// different binding and must go through the join flow (plan M6)
/// again — never a silent push into another directory. The
/// fingerprint is a SHA-256 hex digest so SyncMeta never stores
/// the raw URL/username pair as a lookup key.
/// </summary>
public static class WebDavEndpointPolicy
{
    /// <summary>
    /// Validates and normalizes <paramref name="serverUrl"/>.
    /// Throws <see cref="ArgumentException"/> for a malformed URL
    /// (not absolute, embedded userinfo/query/fragment, non-http(s)
    /// scheme) and <see cref="WebDavSyncException"/> with
    /// <see cref="WebDavErrorKind.InsecureTransportRefused"/> for
    /// plain http that the rules do not allow.
    /// </summary>
    /// <param name="allowInsecureLocalNetwork">
    /// The user's explicit risk acknowledgement for plain http on
    /// the local network (the B3 wizard collects it with the
    /// app-password guidance). Without it, http is refused even
    /// for LAN hosts; with it, http to a public host is still
    /// refused — the acknowledgement cannot widen the rule.
    /// </param>
    public static WebDavEndpointAssessment Assess(
        string serverUrl,
        string username,
        bool allowInsecureLocalNetwork)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        if (!Uri.TryCreate(serverUrl.Trim(), UriKind.Absolute, out var uri))
        {
            throw new ArgumentException("Server URL must be an absolute URL.", nameof(serverUrl));
        }

        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
        {
            throw new ArgumentException("Server URL must use https (or http on the local network).", nameof(serverUrl));
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            // Credentials in the URL would leak into logs, history
            // and the binding fingerprint input; the wizard has
            // dedicated fields for them.
            throw new ArgumentException("Server URL must not embed credentials.", nameof(serverUrl));
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("Server URL must not carry a query string or fragment.", nameof(serverUrl));
        }

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;
        var isLocal = IsLocalNetworkHost(uri.Host);
        if (!isHttps && (!isLocal || !allowInsecureLocalNetwork))
        {
            throw new WebDavSyncException(
                WebDavErrorKind.InsecureTransportRefused, "CONNECT");
        }

        // Normalize: collection URLs end in '/' (the transport
        // resolves layout paths against this base); scheme/host
        // are already lower-cased by Uri, default ports folded.
        var builder = new UriBuilder(uri);
        if (!builder.Path.EndsWith('/'))
        {
            builder.Path += "/";
        }

        var endpoint = builder.Uri;
        return new WebDavEndpointAssessment(
            endpoint,
            isHttps,
            isLocal,
            RequiresInsecureRiskAcknowledgement: !isHttps,
            ServerBindingFingerprint: ComputeBindingFingerprint(endpoint, username));
    }

    /// <summary>SHA-256 hex of normalized endpoint + username — the binding key for SyncMeta (B2).</summary>
    public static string ComputeBindingFingerprint(Uri normalizedEndpoint, string username)
    {
        ArgumentNullException.ThrowIfNull(normalizedEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        var material = Encoding.UTF8.GetBytes(
            normalizedEndpoint.AbsoluteUri + "\n" + username);
        return Convert.ToHexString(SHA256.HashData(material)).ToLowerInvariant();
    }

    /// <summary>
    /// Loopback, RFC1918 private, link-local and mDNS
    /// <c>.local</c> hosts count as local network for the http
    /// exception. A public hostname that merely resolves to a LAN
    /// address does not — the check is on the name as entered, so
    /// DNS rebinding cannot smuggle a public name into the
    /// exception.
    /// </summary>
    public static bool IsLocalNetworkHost(string host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            return false;
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return bytes[0] switch
            {
                10 => true,                                        // 10.0.0.0/8
                172 => bytes[1] is >= 16 and <= 31,                // 172.16.0.0/12
                192 => bytes[1] == 168,                            // 192.168.0.0/16
                169 => bytes[1] == 254,                            // link-local
                _ => false,
            };
        }

        // IPv6: link-local fe80::/10 and unique-local fc00::/7.
        return (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
            || (bytes[0] & 0xFE) == 0xFC;
    }
}

/// <summary>
/// What the local install believes about its server binding
/// (persisted in SyncMeta by B2; the shape is fixed in B1 so the
/// probe-result and watermark stores key off the same identity).
/// Changing URL or account changes
/// <see cref="ServerBindingFingerprint"/> and therefore reads as
/// <see cref="SyncBindingCheck.ServerChanged"/> — the join flow
/// (plan M6) re-decides instead of silently pushing elsewhere.
/// </summary>
public sealed record SyncServerBinding(
    string ServerBindingFingerprint,
    string? LibraryId,
    string? KeyFingerprint,
    string? Mode);

public enum SyncBindingCheck
{
    /// <summary>No binding recorded yet — first configuration.</summary>
    Unbound,

    /// <summary>Same URL + account as recorded.</summary>
    Match,

    /// <summary>URL or account differs — treat as a different library, run the join flow.</summary>
    ServerChanged,
}

public static class SyncServerBindingExtensions
{
    public static SyncBindingCheck Check(
        this SyncServerBinding? binding, string currentFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currentFingerprint);
        if (binding is null)
        {
            return SyncBindingCheck.Unbound;
        }

        return string.Equals(
            binding.ServerBindingFingerprint, currentFingerprint, StringComparison.Ordinal)
            ? SyncBindingCheck.Match
            : SyncBindingCheck.ServerChanged;
    }
}
