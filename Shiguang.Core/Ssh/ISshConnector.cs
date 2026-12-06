using Renci.SshNet;

namespace Shiguang.Core.Ssh;

/// <summary>Everything one connection attempt needs. Exactly one
/// credential form is live per request, chosen by the entry: a
/// password (with <see cref="PrivateKey"/> null) or a parsed private
/// key (with the password empty). The password is a plain parameter
/// on purpose: the connector uses it to build the SSH.NET
/// authentication methods and to answer keyboard-interactive prompts,
/// and retains nothing after the call. The key file is the CALLER's
/// property — the caller parses it for this call and disposes it when
/// the call returns; the connector only hands it to the
/// authentication method.</summary>
public sealed record SshConnectionRequest(
    string Host,
    int Port,
    string Username,
    string Password,
    int Columns,
    int Rows,
    PrivateKeyFile? PrivateKey = null);

/// <summary>The host key a server presented during the handshake:
/// OpenSSH-style SHA256 fingerprint and the key algorithm name.</summary>
public sealed record SshHostKeyInfo(string FingerprintSha256, string KeyAlgorithm);

/// <summary>Result of <see cref="ISshConnector.ConnectAsync"/>: either
/// a live shell, or a host key the trust callback refused (the caller
/// runs the TOFU decision and retries). Classified failures throw
/// <see cref="SshConnectException"/> instead of returning.</summary>
public abstract record SshConnectOutcome;

/// <summary>The connection is up and the shell is open.</summary>
public sealed record SshConnected(
    ISshShellConnection Connection,
    string HostKeyFingerprintSha256,
    string HostKeyAlgorithm,
    string AuthMethodUsed,
    string ServerVersion) : SshConnectOutcome;

/// <summary>The trust callback refused the presented host key, so the
/// handshake was aborted before any authentication happened. No
/// credential was ever offered to this server.</summary>
public sealed record SshHostKeyRejected(
    string HostKeyFingerprintSha256,
    string HostKeyAlgorithm) : SshConnectOutcome;

/// <summary>
/// Connects to an SSH server and opens an interactive shell.
///
/// Authentication follows the entry's declared method. Password
/// entries run a fallback chain: plain "password" auth first, then
/// "keyboard-interactive" — PAM-backed servers (most stock OpenSSH
/// setups) refuse the raw password method and only accept
/// credentials through the keyboard-interactive challenge, which is
/// why OpenSSH clients (which silently do both) work where a
/// password-only client gets "Permission denied". Only when both are
/// refused do we give up. Private-key entries run exactly one
/// publickey attempt: the password chain is never tried with a key
/// entry's (empty) password, and a key is never offered to a password
/// entry — the declared method is the whole policy.
///
/// Host-key trust is the CALLER's decision, expressed through the
/// <c>hostKeyTrust</c> callback: it is consulted synchronously during
/// each handshake with the presented key, and returning false aborts
/// that connection before authentication — the outcome is then
/// <see cref="SshHostKeyRejected"/>, never an exception. This class
/// itself trusts nothing and stores nothing (TOFU policy lives in
/// <see cref="SshConnectionService"/>).
/// </summary>
public interface ISshConnector
{
    Task<SshConnectOutcome> ConnectAsync(
        SshConnectionRequest request,
        Func<SshHostKeyInfo, bool> hostKeyTrust,
        CancellationToken cancellationToken = default);
}
