using System.Text;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B1, payload layer: the ssh-host entry shape round-trips
/// through its JSON serialization, validation enforces the form rules
/// B2 will surface (port range, required fields, per-method credential
/// requirements), the private-key header inspector classifies formats
/// per the B4 error contract, and pre-versioning login payloads still
/// deserialize (schema-version compatibility).
/// </summary>
public sealed class SshHostEntryPayloadTests
{
    private static SshHostEntryPayload ValidPasswordHost()
    {
        return new SshHostEntryPayload
        {
            Name = "Orange Pi",
            Host = "192.0.2.77",
            Port = 2222,
            Username = "leon",
            AuthMethod = SshAuthMethod.Password,
            Password = "correct horse battery staple",
            Notes = "LAN box",
            Tags = ["home", "armbian"],
        };
    }

    [Fact]
    public void Payload_RoundTrips_WithAllFieldsIntact()
    {
        var payload = ValidPasswordHost();
        payload.AuthMethod = SshAuthMethod.PrivateKey;
        payload.PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nfake\n-----END OPENSSH PRIVATE KEY-----";
        payload.PrivateKeyPassphrase = "key pass";

        var restored = SshHostEntryPayload.Deserialize(payload.Serialize());

        Assert.Equal(payload.SchemaVersion, restored.SchemaVersion);
        Assert.Equal(SshHostEntryPayload.CurrentSchemaVersion, restored.SchemaVersion);
        Assert.Equal(payload.Name, restored.Name);
        Assert.Equal(payload.Host, restored.Host);
        Assert.Equal(payload.Port, restored.Port);
        Assert.Equal(payload.Username, restored.Username);
        Assert.Equal(payload.AuthMethod, restored.AuthMethod);
        Assert.Equal(payload.Password, restored.Password);
        Assert.Equal(payload.PrivateKey, restored.PrivateKey);
        Assert.Equal(payload.PrivateKeyPassphrase, restored.PrivateKeyPassphrase);
        Assert.Equal(payload.Notes, restored.Notes);
        Assert.Equal(payload.Tags, restored.Tags);
    }

    [Fact]
    public void ScrubSecrets_ClearsAllThreeSecretFields_AndLeavesTheRest()
    {
        // B3 review M1: the connect path's finally scrubs through
        // this one method, so the method itself must cover EVERY
        // secret field — password, private key AND key passphrase —
        // not just the password the B3 flow happens to use today.
        var payload = ValidPasswordHost();
        payload.PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nfake\n-----END OPENSSH PRIVATE KEY-----";
        payload.PrivateKeyPassphrase = "key pass";

        payload.ScrubSecrets();

        Assert.Equal(string.Empty, payload.Password);
        Assert.Equal(string.Empty, payload.PrivateKey);
        Assert.Equal(string.Empty, payload.PrivateKeyPassphrase);

        // Non-secret fields are not the scrub's business.
        Assert.Equal("Orange Pi", payload.Name);
        Assert.Equal("192.0.2.77", payload.Host);
        Assert.Equal("leon", payload.Username);
    }

    [Fact]
    public void Validation_AcceptsValidPasswordAndKeyHosts()
    {
        Assert.Empty(ValidPasswordHost().Validate());

        var keyHost = ValidPasswordHost();
        keyHost.AuthMethod = SshAuthMethod.PrivateKey;
        keyHost.Password = string.Empty;
        keyHost.PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nfake\n-----END OPENSSH PRIVATE KEY-----";
        Assert.Empty(keyHost.Validate());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void Validation_RejectsOutOfRangePorts(int port)
    {
        var payload = ValidPasswordHost();
        payload.Port = port;
        Assert.Contains(payload.Validate(), error => error.Contains("Port"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(22)]
    [InlineData(65535)]
    public void Validation_AcceptsBoundaryPorts(int port)
    {
        var payload = ValidPasswordHost();
        payload.Port = port;
        Assert.Empty(payload.Validate());
    }

    [Fact]
    public void Validation_RequiresNameHostAndUsername()
    {
        var payload = ValidPasswordHost();
        payload.Name = "  ";
        payload.Host = string.Empty;
        payload.Username = string.Empty;

        var errors = payload.Validate();
        Assert.Contains(errors, error => error.Contains("Name"));
        Assert.Contains(errors, error => error.Contains("Host"));
        Assert.Contains(errors, error => error.Contains("Username"));
    }

    [Fact]
    public void Validation_RejectsHostWithWhitespace()
    {
        var payload = ValidPasswordHost();
        payload.Host = "192.0.2. 77";
        Assert.Contains(payload.Validate(), error => error.Contains("whitespace"));
    }

    [Fact]
    public void Validation_RequiresTheCredentialOfTheChosenMethod()
    {
        var passwordHost = ValidPasswordHost();
        passwordHost.Password = string.Empty;
        Assert.Contains(passwordHost.Validate(), error => error.Contains("Password"));

        var keyHost = ValidPasswordHost();
        keyHost.AuthMethod = SshAuthMethod.PrivateKey;
        keyHost.PrivateKey = string.Empty;
        Assert.Contains(keyHost.Validate(), error => error.Contains("Private key"));
    }

    [Fact]
    public void PrivateKeyInspector_ClassifiesFormatsAndEncryption()
    {
        var openSsh = SshPrivateKeyInspector.Inspect("-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----");
        Assert.Equal(SshPrivateKeyFormat.OpenSsh, openSsh.Format);
        Assert.Equal(SshPrivateKeyError.None, openSsh.Error);
        Assert.Null(openSsh.IsEncrypted); // not knowable from the header

        var pkcs8Encrypted = SshPrivateKeyInspector.Inspect("-----BEGIN ENCRYPTED PRIVATE KEY-----\nabc");
        Assert.Equal(SshPrivateKeyFormat.Pkcs8, pkcs8Encrypted.Format);
        Assert.Equal(true, pkcs8Encrypted.IsEncrypted);

        var pkcs8Plain = SshPrivateKeyInspector.Inspect("-----BEGIN PRIVATE KEY-----\nabc");
        Assert.Equal(SshPrivateKeyFormat.Pkcs8, pkcs8Plain.Format);
        Assert.Equal(false, pkcs8Plain.IsEncrypted);

        var pemEncrypted = SshPrivateKeyInspector.Inspect(
            "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-256-CBC,00\n\nabc");
        Assert.Equal(SshPrivateKeyFormat.PemTraditional, pemEncrypted.Format);
        Assert.Equal(true, pemEncrypted.IsEncrypted);

        var pemPlain = SshPrivateKeyInspector.Inspect("-----BEGIN EC PRIVATE KEY-----\nabc");
        Assert.Equal(SshPrivateKeyFormat.PemTraditional, pemPlain.Format);
        Assert.Equal(false, pemPlain.IsEncrypted);
    }

    [Fact]
    public void PrivateKeyInspector_FlagsUnusableMaterial()
    {
        Assert.Equal(SshPrivateKeyError.Empty, SshPrivateKeyInspector.Inspect(null).Error);
        Assert.Equal(SshPrivateKeyError.Empty, SshPrivateKeyInspector.Inspect("   ").Error);

        var putty = SshPrivateKeyInspector.Inspect("PuTTY-User-Key-File-2: ssh-rsa\nEncryption: none\nComment: x");
        Assert.Equal(SshPrivateKeyFormat.PuTTY, putty.Format);
        Assert.Equal(SshPrivateKeyError.UnsupportedFormat, putty.Error);
        Assert.Equal(false, putty.IsEncrypted);

        var garbage = SshPrivateKeyInspector.Inspect("this is not a key");
        Assert.Equal(SshPrivateKeyFormat.Unknown, garbage.Format);
        Assert.Equal(SshPrivateKeyError.UnsupportedFormat, garbage.Error);
    }

    [Fact]
    public void LoginPayload_WithoutSchemaVersion_DeserializesAsVersion1()
    {
        // Every vault entry written before payload versioning existed
        // has JSON with no SchemaVersion member at all.
        const string legacyJson = """{"Title":"Old entry","Username":"leon","Password":"pw","Url":"","Notes":"","IsFavorite":false,"Category":"","Tags":[],"LastUsedAt":null}""";

        var payload = PasswordEntryPayload.Deserialize(Encoding.UTF8.GetBytes(legacyJson));

        Assert.Equal(1, payload.SchemaVersion);
        Assert.Equal(PasswordEntryPayload.CurrentSchemaVersion, payload.SchemaVersion);
        Assert.Equal("Old entry", payload.Title);
    }

    [Fact]
    public void SshHostPayload_WithoutSchemaVersion_DeserializesAsVersion1()
    {
        const string legacyJson = """{"Name":"h","Host":"example.com","Port":22,"Username":"leon","AuthMethod":0,"Password":"pw","PrivateKey":"","PrivateKeyPassphrase":"","Notes":"","Tags":[]}""";

        var payload = SshHostEntryPayload.Deserialize(Encoding.UTF8.GetBytes(legacyJson));

        Assert.Equal(1, payload.SchemaVersion);
        Assert.Equal("example.com", payload.Host);
    }
}
