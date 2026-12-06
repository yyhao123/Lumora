using Renci.SshNet;
using Shiguang.Core.Ssh;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B4, the B3-review-M2 evaluation landed as code:
/// <see cref="SshConnector.ClearAuthenticationMethods"/>. A live
/// server is out of this environment's reach by design, so what is
/// pinned here is the API-level fact the safety argument stands on —
/// after the call, the ConnectionInfo a live client would hold onto
/// for the session's whole lifetime references NO authentication
/// method, for either credential form. The rest of the argument
/// (the list's only consumer runs inside Connect; rekey never
/// re-authenticates) is recorded on the method itself.
/// </summary>
public sealed class SshConnectorTests
{
    [Fact]
    public void ClearAuthenticationMethods_DropsEverySlot_ForPasswordAndKeyMethods()
    {
        using var keyFile = SshPrivateKeyParser.Parse(SshKeyFixtures.RsaOpenSshPlain, null);
        var info = new ConnectionInfo(
            "example.invalid",
            22,
            "leon",
            new PasswordAuthenticationMethod("leon", "host-secret"),
            new PrivateKeyAuthenticationMethod("leon", keyFile));
        Assert.Equal(2, info.AuthenticationMethods.Count);
        Assert.All(info.AuthenticationMethods, method => Assert.NotNull(method));

        SshConnector.ClearAuthenticationMethods(info);

        // The collection is a fixed-size array (Clear() throws
        // NotSupportedException on it — probed against 2026.0.1), so
        // the count stays; what ends is the REFERENCE to each method
        // and, through it, to the credential material.
        Assert.Equal(2, info.AuthenticationMethods.Count);
        Assert.All(info.AuthenticationMethods, method => Assert.Null(method));
    }
}
