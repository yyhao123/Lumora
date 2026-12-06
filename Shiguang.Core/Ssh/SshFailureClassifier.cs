using System.Net.Sockets;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Shiguang.Core.Ssh;

/// <summary>
/// Buckets raw SSH.NET / socket exceptions into <see cref="SshFailureKind"/>.
/// Ported verbatim from the device-proven spike logic; the rules that
/// matter, in order:
///
/// 1. An OS access-denied socket error (Android EACCES — a missing
///    INTERNET permission) is checked FIRST and gets its own bucket.
///    Its message reads "Permission denied", exactly like an SSH auth
///    refusal, but no packet ever left the device; misreading it as an
///    authentication failure once cost three device test rounds.
/// 2. An authentication refusal is either SSH.NET's typed
///    <see cref="SshAuthenticationException"/> or any exception whose
///    message is the server's "Permission denied" refusal — some
///    refusal paths surface as a plain <see cref="SshConnectionException"/>
///    carrying exactly that text.
/// 3. Cross-attempt priority (a later attempt dying of a dropped
///    connection after an auth refusal is a *consequence* of the
///    refusal, not a network fault) lives in <see cref="SshConnector"/>;
///    this class only classifies single exceptions.
/// </summary>
public static class SshFailureClassifier
{
    /// <summary>True when an attempt reached the authentication stage
    /// and the server refused the credentials. The EACCES impostor is
    /// excluded first (see class remarks).</summary>
    public static bool IsAuthFailure(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (IsOsAccessDenied(error))
        {
            return false;
        }

        return error is SshAuthenticationException
            || error.Message.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the failure is the operating system refusing
    /// the socket itself — SocketError.AccessDenied (EACCES on
    /// Android), which is what a missing INTERNET permission produces.
    /// The whole inner-exception chain is walked so a wrapped socket
    /// error still counts.</summary>
    public static bool IsOsAccessDenied(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.AccessDenied })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Buckets a single failure by exception shape alone (no
    /// cross-attempt priority). The OS access-denied check runs before
    /// the switch: an EACCES <see cref="SocketException"/> would
    /// otherwise land in the generic network bucket (or, via its
    /// "Permission denied" message, be misread as an auth refusal).</summary>
    public static SshFailureKind ClassifyKind(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (IsOsAccessDenied(error))
        {
            return SshFailureKind.NetworkPermission;
        }

        return error switch
        {
            SshAuthenticationException => SshFailureKind.Authentication,
            SshOperationTimeoutException => SshFailureKind.Network,
            SocketException => SshFailureKind.Network,
            SshConnectionException ex when ex.Message.Contains(
                "host key", StringComparison.OrdinalIgnoreCase) => SshFailureKind.HostKey,
            SshConnectionException => SshFailureKind.Network,
            TimeoutException => SshFailureKind.Network,
            IOException => SshFailureKind.Network,
            _ => SshFailureKind.Other,
        };
    }

    /// <summary>Builds the trace record for one failed attempt: method,
    /// that attempt's own outcome bucket, and the exception's full type
    /// name and raw message, verbatim (diagnostics only).</summary>
    public static SshAttemptRecord RecordAttempt(string method, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new SshAttemptRecord(
            method,
            IsAuthFailure(error) ? SshFailureKind.Authentication : ClassifyKind(error),
            error.GetType().FullName ?? error.GetType().Name,
            error.Message);
    }

    /// <summary>Pulls the server's advertised method list out of an
    /// authentication failure. SSH.NET formats it as
    /// "Permission denied (password,keyboard-interactive)." — the
    /// parenthesised part is the server's own list from its
    /// USERAUTH_FAILURE packet. The refusal does not always surface as
    /// the typed <see cref="SshAuthenticationException"/> (some paths
    /// throw a plain connection exception carrying the same text), so
    /// any exception whose message is the "Permission denied" refusal
    /// is eligible; the token validation below rejects look-alike text.</summary>
    public static IReadOnlyList<string>? ExtractServerMethods(Exception? error)
    {
        if (error is null)
        {
            return null;
        }

        if (error is not SshAuthenticationException && !IsAuthFailure(error))
        {
            return null;
        }

        var match = Regex.Match(error.Message, @"\(([^()]*)\)");
        if (!match.Success)
        {
            return null;
        }

        var methods = match.Groups[1].Value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(m => m.All(c => char.IsLetterOrDigit(c) || c is '-' or '@' or '.'))
            .Distinct()
            .ToArray();
        return methods.Length > 0 ? methods : null;
    }
}
