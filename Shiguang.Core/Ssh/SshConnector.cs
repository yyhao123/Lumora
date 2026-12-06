using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Shiguang.Core.Ssh;

/// <summary>
/// The SSH.NET implementation of <see cref="ISshConnector"/>, ported
/// from the device-proven spike connector. Two deliberate changes from
/// the spike: host keys are NEVER auto-trusted (the caller's trust
/// callback decides, and a refusal aborts the handshake before any
/// credential is offered), and failure text goes through
/// <see cref="SshConnectException"/>'s final Chinese copy instead of
/// the spike's diagnostic-first wording.
///
/// Classification priority (earned in the spike): every attempt leaves
/// a trace record. If any attempt reached the authentication stage and
/// was refused, the final verdict is Authentication — a later attempt
/// dying of a dropped connection (servers commonly hang up after a
/// failed login, or when they dislike keyboard-interactive) is a
/// *consequence* of that refusal, not an independent network fault.
/// Only a failure that happens before authentication is ever reached
/// (host unreachable, socket refused, timeout, host-key problem) keeps
/// its own kind.
/// </summary>
public sealed class SshConnector : ISshConnector
{
    public Task<SshConnectOutcome> ConnectAsync(
        SshConnectionRequest request,
        Func<SshHostKeyInfo, bool> hostKeyTrust,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(hostKeyTrust);
        return Task.Run(
            () => ConnectCore(request, hostKeyTrust),
            cancellationToken);
    }

    private static SshConnectOutcome ConnectCore(
        SshConnectionRequest request, Func<SshHostKeyInfo, bool> hostKeyTrust)
    {
        // A key entry runs its own single-attempt path: the declared
        // method is the whole policy, so there is no chain to fall
        // back along and no password to try in its place.
        if (request.PrivateKey is not null)
        {
            return ConnectWithPrivateKey(request, hostKeyTrust);
        }

        var attempts = new List<SshAttemptRecord>();
        IReadOnlyList<string>? serverMethods = null;
        string? serverVersion = null;

        // --- Attempt 1: plain password auth. ---
        var attempt = Attempt(request,
            new PasswordAuthenticationMethod(request.Username, request.Password),
            "password", hostKeyTrust);
        if (attempt.Connected is not null)
        {
            return attempt.Connected;
        }

        if (attempt.RejectedKey is not null)
        {
            return attempt.RejectedKey;
        }

        var error = attempt.Error!;
        attempts.Add(SshFailureClassifier.RecordAttempt("password", error));
        serverMethods = SshFailureClassifier.ExtractServerMethods(error) ?? serverMethods;
        serverVersion = attempt.ServerVersion ?? serverVersion;
        if (!SshFailureClassifier.IsAuthFailure(error))
        {
            // Failed before authentication was ever reached (unreachable
            // host, refused socket, timeout, host-key problem): this
            // attempt's own classification is the final verdict, and
            // there is nothing for the fallback chain to fall back from.
            throw Classify(error, attempts, serverMethods, serverVersion);
        }

        var firstAuthError = error;

        // --- Attempt 2: keyboard-interactive (the PAM path). ---
        var interactive = new KeyboardInteractiveAuthenticationMethod(request.Username);
        interactive.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
            {
                // PAM's password prompt arrives with echo disabled. Answer
                // non-echoed prompts — and anything that explicitly asks
                // for a password — with the password. Echoed prompts are
                // usually informational or one-time-code fields we cannot
                // fill from a password-only form; leave those blank.
                var asksForPassword = prompt.Request.Contains(
                    "password", StringComparison.OrdinalIgnoreCase);
                prompt.Response = (!prompt.IsEchoed || asksForPassword)
                    ? request.Password
                    : string.Empty;
            }
        };
        attempt = Attempt(request, interactive, "keyboard-interactive", hostKeyTrust);
        if (attempt.Connected is not null)
        {
            return attempt.Connected;
        }

        if (attempt.RejectedKey is not null)
        {
            return attempt.RejectedKey;
        }

        error = attempt.Error!;
        attempts.Add(SshFailureClassifier.RecordAttempt("keyboard-interactive", error));
        serverMethods = SshFailureClassifier.ExtractServerMethods(error) ?? serverMethods;
        serverVersion = attempt.ServerVersion ?? serverVersion;

        // We only reach this point when attempt 1 was refused at the
        // authentication stage. Whatever attempt 2 died of — a second
        // refusal, or the server simply dropping the connection, which
        // many servers do after a failed login or when they dislike
        // keyboard-interactive — is a consequence of that refusal, not
        // an independent network fault. Per the classification-priority
        // rule the verdict stays Authentication, with both attempts'
        // traces attached; the detail line quotes the *first* refusal,
        // the one that set the outcome.
        //
        // Diagnostics: if neither attempt disclosed the server's method
        // list, probe once with a "none" auth request — the refusal to
        // it carries the list of methods the server accepts
        // (RFC 4252 §5.2). The probe consults the same trust callback:
        // it runs only after a key was already trusted in this call.
        serverMethods ??= ProbeServerMethods(request, hostKeyTrust);

        throw new SshConnectException(
            SshFailureKind.Authentication,
            firstAuthError.Message,
            attempts,
            serverMethods,
            serverVersion,
            error);
    }

    /// <summary>The private-key path: one publickey attempt with the
    /// entry's parsed key. A refusal at the authentication stage is an
    /// Authentication verdict (the server did not accept this key —
    /// the key itself already parsed, so parse problems never reach
    /// this method); a failure before authentication keeps its own
    /// classification, exactly as on the password path.</summary>
    private static SshConnectOutcome ConnectWithPrivateKey(
        SshConnectionRequest request, Func<SshHostKeyInfo, bool> hostKeyTrust)
    {
        var attempts = new List<SshAttemptRecord>();
        var attempt = Attempt(request,
            new PrivateKeyAuthenticationMethod(request.Username, request.PrivateKey!),
            "publickey", hostKeyTrust);
        if (attempt.Connected is not null)
        {
            return attempt.Connected;
        }

        if (attempt.RejectedKey is not null)
        {
            return attempt.RejectedKey;
        }

        var error = attempt.Error!;
        attempts.Add(SshFailureClassifier.RecordAttempt("publickey", error));
        var serverMethods = SshFailureClassifier.ExtractServerMethods(error);
        if (!SshFailureClassifier.IsAuthFailure(error))
        {
            throw Classify(error, attempts, serverMethods, attempt.ServerVersion);
        }

        // Same diagnostic courtesy as the password path: if the
        // refusal did not disclose the server's method list, probe
        // for it once (the probe re-consults the trust callback and
        // runs only after a key was trusted in this call).
        serverMethods ??= ProbeServerMethods(request, hostKeyTrust);
        throw new SshConnectException(
            SshFailureKind.Authentication,
            error.Message,
            attempts,
            serverMethods,
            attempt.ServerVersion,
            error);
    }

    private sealed record AttemptResult(
        SshConnected? Connected,
        SshHostKeyRejected? RejectedKey,
        Exception? Error,
        string? ServerVersion);

    /// <summary>One connection attempt with one authentication method.
    /// Returns the live connection on success; on failure disposes the
    /// half-open client and returns the error instead of throwing.
    /// Either way it also returns the server's SSH version banner when
    /// the handshake got far enough for SSH.NET to record it on the
    /// <see cref="ConnectionInfo"/> (version exchange precedes
    /// authentication, so even an auth refusal normally leaves the
    /// banner behind — key evidence for spotting server quirks).</summary>
    private static AttemptResult Attempt(
        SshConnectionRequest request,
        AuthenticationMethod auth,
        string methodName,
        Func<SshHostKeyInfo, bool> hostKeyTrust)
    {
        string? fingerprint = null;
        string? algorithm = null;
        SshHostKeyInfo? rejected = null;

        var info = new ConnectionInfo(request.Host, request.Port, request.Username, auth)
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        var client = new SshClient(info);
        client.HostKeyReceived += (_, e) =>
        {
            // OpenSSH-style fingerprint: base64(SHA256(host key blob)).
            var hash = SHA256.HashData(e.HostKey);
            fingerprint = "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
            algorithm = e.HostKeyName;
            var presented = new SshHostKeyInfo(fingerprint, algorithm);
            e.CanTrust = hostKeyTrust(presented);
            if (!e.CanTrust)
            {
                rejected = presented;
            }
        };

        string? ServerVersionOrNull()
        {
            try
            {
                var v = info.ServerVersion;
                return string.IsNullOrWhiteSpace(v) ? null : v;
            }
            catch
            {
                return null; // diagnostics must never throw
            }
        }

        try
        {
            client.Connect();

            // Authentication is complete the moment Connect returns,
            // and nothing in SSH.NET reads the authentication methods
            // again after that (see ClearAuthenticationMethods), so
            // the live client's reference to the credential material
            // ends here instead of living as long as the session
            // (B3 review M2, evaluated and landed in B4).
            ClearAuthenticationMethods(info);

            var shell = client.CreateShellStream(
                "xterm-256color", (uint)request.Columns, (uint)request.Rows, 0, 0, 4096);
            var connection = new SshNetShellConnection(client, shell);
            return new AttemptResult(
                new SshConnected(
                    connection,
                    fingerprint ?? "(unknown)",
                    algorithm ?? "(unknown)",
                    methodName,
                    ServerVersionOrNull() ?? "(unknown)"),
                null,
                null,
                ServerVersionOrNull());
        }
        catch (Exception ex)
        {
            // Read the banner *before* disposing: SSH.NET records it on
            // the ConnectionInfo during version exchange, which happens
            // before the authentication step that just failed.
            var version = ServerVersionOrNull();
            try
            {
                client.Dispose();
            }
            catch
            {
                // Already broken.
            }

            return new AttemptResult(
                null,
                rejected is not null
                    ? new SshHostKeyRejected(rejected.FingerprintSha256, rejected.KeyAlgorithm)
                    : null,
                rejected is not null ? null : ex,
                version);
        }
    }

    /// <summary>Asks the server which authentication methods it accepts
    /// by attempting a "none" login and reading the refusal. Returns
    /// null when the probe yields nothing (including the pathological
    /// case of a server that accepts "none"). Diagnostics only — never
    /// throws. The probe consults the same trust callback, so it can
    /// never connect to a key the caller has not already trusted in
    /// this call.</summary>
    private static IReadOnlyList<string>? ProbeServerMethods(
        SshConnectionRequest request, Func<SshHostKeyInfo, bool> hostKeyTrust)
    {
        try
        {
            var info = new ConnectionInfo(request.Host, request.Port, request.Username,
                new NoneAuthenticationMethod(request.Username))
            {
                Timeout = TimeSpan.FromSeconds(10),
            };
            using var client = new SshClient(info);
            client.HostKeyReceived += (_, e) =>
            {
                var hash = SHA256.HashData(e.HostKey);
                var presented = new SshHostKeyInfo(
                    "SHA256:" + Convert.ToBase64String(hash).TrimEnd('='),
                    e.HostKeyName);
                e.CanTrust = hostKeyTrust(presented);
            };
            client.Connect();
            return null; // "none" accepted: no method list to report.
        }
        catch (Exception ex)
        {
            return SshFailureClassifier.ExtractServerMethods(ex);
        }
    }

    /// <summary>
    /// Drops the connection info's references to its authentication
    /// methods after a successful connect, so the credential material
    /// they carry (the password string, the key file) is not retained
    /// by the live client for the session's whole lifetime.
    ///
    /// Why this is safe, established for SSH.NET 2026.0.1 rather than
    /// assumed (B3 review M2 evaluation): the authentication-methods
    /// list has exactly ONE consumer in the entire library —
    /// ClientAuthentication.Authenticate, which runs once inside
    /// Connect() — verified by scanning the assembly's IL for callers
    /// of the list's getter. Rekey never re-runs userauth (RFC 4253:
    /// a key exchange only derives fresh session keys), and our
    /// clients are never re-connected: one client serves one attempt,
    /// and a reconnect builds a new one through the service. The one
    /// post-connect reader anywhere in the library is the Dispose of
    /// the convenience ConnectionInfo SUBCLASSES
    /// (PasswordConnectionInfo and friends), which this connector
    /// never instantiates — it builds the base ConnectionInfo.
    ///
    /// The list itself is a fixed-size AuthenticationMethod[]:
    /// Clear() throws NotSupportedException (probed), so the slots
    /// are nulled individually. The method objects are not disposed
    /// here: the password method owns nothing disposable, and the key
    /// file remains the caller's property to dispose.
    /// </summary>
    public static void ClearAuthenticationMethods(ConnectionInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var methods = info.AuthenticationMethods;
        for (var i = 0; i < methods.Count; i++)
        {
            methods[i] = null!;
        }
    }

    /// <summary>Wraps a failure that ended the chain before any
    /// authentication refusal (see the priority rule in the class
    /// remarks) in a classified exception.</summary>
    private static SshConnectException Classify(
        Exception error, IReadOnlyList<SshAttemptRecord> attempts,
        IReadOnlyList<string>? serverMethods, string? serverVersion) =>
        new(SshFailureClassifier.ClassifyKind(error), error.Message, attempts, serverMethods, serverVersion, error);
}
