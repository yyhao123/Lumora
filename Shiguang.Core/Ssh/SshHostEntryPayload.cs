using System.Text.Json;
using Shiguang.Core.Vault;

namespace Shiguang.Core.Ssh;

/// <summary>How an <see cref="SshHostEntryPayload"/> authenticates to its server.</summary>
public enum SshAuthMethod
{
    /// <summary>Password login (the user's norm; keyboard-interactive is the connect-time fallback, not a stored method).</summary>
    Password = 0,

    /// <summary>Private-key login; the key material itself lives in the payload, encrypted like everything else.</summary>
    PrivateKey = 1,
}

/// <summary>
/// The plaintext shape of one SSH host entry — the payload of a vault
/// record whose <see cref="VaultEntryTypes"/> discriminator is
/// <c>ssh-host</c>. Like <see cref="PasswordEntryPayload"/>, an instance
/// is serialized to JSON and encrypted as ONE blob under the vault key:
/// host address, port, username and credentials get exactly the same
/// protection as a login entry's password, and nothing about the host
/// exists in plaintext outside the memory of an unlocked session
/// (plan D3: the locked vault reveals nothing, not even host names).
///
/// Private-key material is stored ONLY here, inside the cipher blob;
/// it is parsed in memory at connect time (B4) and never written to a
/// file or a plaintext column.
/// </summary>
public sealed class SshHostEntryPayload
{
    /// <summary>Payload schema version. Bump when fields change meaning; readers must tolerate older versions.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Schema version this payload was written with. Payloads written
    /// before versioning existed deserialize with the default below.
    /// </summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    /// <summary>Display name for the host (e.g. "Orange Pi 家里"). Required.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Hostname or IP address. Required.</summary>
    public string Host { get; set; } = string.Empty;

    /// <summary>TCP port, 1–65535. Defaults to the standard SSH port.</summary>
    public int Port { get; set; } = 22;

    /// <summary>Login user name. Required.</summary>
    public string Username { get; set; } = string.Empty;

    public SshAuthMethod AuthMethod { get; set; } = SshAuthMethod.Password;

    /// <summary>Login password. Used when <see cref="AuthMethod"/> is Password; kept (unused) otherwise so switching methods loses nothing.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Private key material (PEM / OpenSSH text) — a credential, stored
    /// only inside the encrypted blob. Used when <see cref="AuthMethod"/>
    /// is PrivateKey. B1 stores it verbatim; parsing happens in memory
    /// at connect time under the contract in SshPrivateKeyContract.
    /// </summary>
    public string PrivateKey { get; set; } = string.Empty;

    /// <summary>Passphrase for an encrypted private key; empty for an unencrypted key.</summary>
    public string PrivateKeyPassphrase { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Validates the payload for saving. Returns human-readable problems
    /// (empty when valid) instead of throwing, mirroring form validation:
    /// the B2 editor shows these next to their fields.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add("Name is required.");
        }

        if (string.IsNullOrWhiteSpace(Host))
        {
            errors.Add("Host is required.");
        }
        else if (Host.Any(char.IsWhiteSpace))
        {
            errors.Add("Host must not contain whitespace.");
        }

        if (Port is < 1 or > 65535)
        {
            errors.Add("Port must be between 1 and 65535.");
        }

        if (string.IsNullOrWhiteSpace(Username))
        {
            errors.Add("Username is required.");
        }

        switch (AuthMethod)
        {
            case SshAuthMethod.Password:
                if (string.IsNullOrEmpty(Password))
                {
                    errors.Add("Password is required for password authentication.");
                }

                break;

            case SshAuthMethod.PrivateKey:
                if (string.IsNullOrWhiteSpace(PrivateKey))
                {
                    errors.Add("Private key is required for private-key authentication.");
                }

                break;

            default:
                errors.Add("Unknown authentication method.");
                break;
        }

        return errors;
    }

    public bool IsValid => Validate().Count == 0;

    /// <summary>
    /// Drops this instance's references to ALL secret fields
    /// (password, private key, key passphrase). Strings are immutable,
    /// so this cannot erase the string objects themselves — it is
    /// defense in depth ensuring no reachable object keeps pointing at
    /// the secrets once a connect call is done with the payload. The
    /// reliably erasable copy is the decrypted byte array, which the
    /// connection service zeroes with
    /// <see cref="System.Security.Cryptography.CryptographicOperations.ZeroMemory"/>
    /// right after deserialization; this method is the matching
    /// discipline for the object form, and it must cover every secret
    /// field — a field added later belongs here too.
    /// </summary>
    public void ScrubSecrets()
    {
        Password = string.Empty;
        PrivateKey = string.Empty;
        PrivateKeyPassphrase = string.Empty;
    }

    public byte[] Serialize()
    {
        // Source-generated metadata (trimming phase 2): byte-identical
        // to the reflection call this replaces — see SshJsonContext.
        return JsonSerializer.SerializeToUtf8Bytes(this, SshJsonContext.Default.SshHostEntryPayload);
    }

    public static SshHostEntryPayload Deserialize(byte[] plaintext)
    {
        return JsonSerializer.Deserialize(plaintext, SshJsonContext.Default.SshHostEntryPayload)
            ?? throw new InvalidDataException("SSH host entry payload is empty.");
    }
}
