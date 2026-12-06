using System.Net.Sockets;
using Renci.SshNet.Common;
using Shiguang.Core.Ssh;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B3: the failure classification ported from the spike. The
/// load-bearing case is the first one — an OS access-denied socket
/// error (Android EACCES for a missing INTERNET permission) says
/// "Permission denied" exactly like an SSH auth refusal, and the
/// spike's three wasted device rounds came from conflating them.
/// </summary>
public sealed class SshFailureClassifierTests
{
    [Fact]
    public void OsAccessDenied_IsNetworkPermission_NeverAnAuthFailure()
    {
        var error = new SocketException((int)SocketError.AccessDenied);

        Assert.Equal("Permission denied", error.Message); // the trap, verbatim
        Assert.True(SshFailureClassifier.IsOsAccessDenied(error));
        Assert.False(SshFailureClassifier.IsAuthFailure(error));
        Assert.Equal(SshFailureKind.NetworkPermission, SshFailureClassifier.ClassifyKind(error));
    }

    [Fact]
    public void WrappedAccessDenied_StillCounts()
    {
        var error = new InvalidOperationException("connect failed",
            new SocketException((int)SocketError.AccessDenied));

        Assert.True(SshFailureClassifier.IsOsAccessDenied(error));
        Assert.Equal(SshFailureKind.NetworkPermission, SshFailureClassifier.ClassifyKind(error));
    }

    [Fact]
    public void TypedAuthException_IsAnAuthFailure_AndYieldsTheServersMethods()
    {
        var error = new SshAuthenticationException("Permission denied (password,publickey,keyboard-interactive).");

        Assert.True(SshFailureClassifier.IsAuthFailure(error));
        Assert.Equal(SshFailureKind.Authentication, SshFailureClassifier.ClassifyKind(error));
        Assert.Equal(
            ["password", "publickey", "keyboard-interactive"],
            SshFailureClassifier.ExtractServerMethods(error));
    }

    [Fact]
    public void PlainConnectionExceptionCarryingTheRefusal_IsAnAuthFailure()
    {
        // Some SSH.NET refusal paths surface as a plain connection
        // exception with the same text (the spike hit exactly this on
        // its second attempt).
        var error = new SshConnectionException("Permission denied");

        Assert.True(SshFailureClassifier.IsAuthFailure(error));
    }

    [Fact]
    public void OrdinarySocketFailures_AreNetwork()
    {
        Assert.Equal(
            SshFailureKind.Network,
            SshFailureClassifier.ClassifyKind(new SocketException((int)SocketError.ConnectionRefused)));
        Assert.Equal(
            SshFailureKind.Network,
            SshFailureClassifier.ClassifyKind(new SocketException((int)SocketError.TimedOut)));
        Assert.False(SshFailureClassifier.IsAuthFailure(
            new SocketException((int)SocketError.ConnectionRefused)));
    }

    [Fact]
    public void HostKeyConnectionFailure_IsHostKey()
    {
        var error = new SshConnectionException("Host key is not trusted.");

        Assert.Equal(SshFailureKind.HostKey, SshFailureClassifier.ClassifyKind(error));
    }

    [Fact]
    public void UserFacingDescribe_NeverContainsExceptionTypeNames()
    {
        var failure = new SshConnectException(
            SshFailureKind.Authentication,
            "Permission denied (password,publickey).",
            [new SshAttemptRecord("password", SshFailureKind.Authentication,
                "Renci.SshNet.Common.SshAuthenticationException", "Permission denied (password,publickey).")],
            ["password", "publickey"],
            "SSH-2.0-OpenSSH_9.6");

        var userText = failure.Describe();
        Assert.Contains("服务器拒绝了登录", userText);
        Assert.DoesNotContain("SshAuthenticationException", userText);
        Assert.DoesNotContain("Renci", userText);

        // …while the diagnostic face keeps the full trace for support.
        var diagnostic = failure.DescribeDiagnostic();
        Assert.Contains("SshAuthenticationException", diagnostic);
        Assert.Contains("password", diagnostic);
    }

    [Fact]
    public void UserFacingDescribe_TranslatesServerMethodTokensToChinese()
    {
        // B4 polish: the user-facing summary speaks Chinese; the raw
        // protocol tokens ("password", "publickey", …) belong to the
        // diagnostic face only.
        var failure = new SshConnectException(
            SshFailureKind.Authentication,
            "Permission denied (password,publickey).",
            [new SshAttemptRecord("password", SshFailureKind.Authentication,
                "Renci.SshNet.Common.SshAuthenticationException", "Permission denied (password,publickey).")],
            ["password", "publickey", "keyboard-interactive"],
            "SSH-2.0-OpenSSH_9.6");

        var userText = failure.Describe();
        Assert.Contains("密码", userText);
        Assert.Contains("公钥", userText);
        Assert.Contains("键盘交互", userText);
        Assert.DoesNotContain("password", userText);
        Assert.DoesNotContain("publickey", userText);
        Assert.DoesNotContain("keyboard-interactive", userText);
    }

    [Fact]
    public void AuthenticationHeadline_ForARefusedPrivateKey_NamesTheKey_NotAPassword()
    {
        // B4 polish: a key entry's refusal must not be reported as a
        // wrong password — the user would go hunting for a password
        // the entry does not even use.
        var failure = new SshConnectException(
            SshFailureKind.Authentication,
            "Permission denied (publickey).",
            [new SshAttemptRecord("publickey", SshFailureKind.Authentication,
                "Renci.SshNet.Common.SshAuthenticationException", "Permission denied (publickey).")],
            ["publickey"],
            "SSH-2.0-OpenSSH_9.6");

        Assert.Contains("服务器拒绝了这把私钥", failure.Headline);
        Assert.DoesNotContain("密码不正确", failure.Headline);
    }
}
