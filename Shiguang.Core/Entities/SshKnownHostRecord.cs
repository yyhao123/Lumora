namespace Shiguang.Core.Entities;

/// <summary>
/// One trusted host key, TOFU-style (SSH MVP plan §2.1 #6). Unlike vault
/// entries this record is PLAINTEXT by design: a server's public host
/// key and its fingerprint are public information, not secrets — every
/// SSH client keeps them in a world-readable known_hosts file. What
/// must never land here is anything about the USER (no credentials, no
/// entry linkage beyond host:port itself).
///
/// Identity is (Host, Port): the same host on a different port is a
/// different trust decision.
/// </summary>
public sealed class SshKnownHostRecord
{
    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 22;

    /// <summary>Host key algorithm as the server presented it (e.g. "ssh-ed25519", "ssh-rsa").</summary>
    public string KeyType { get; set; } = string.Empty;

    /// <summary>SHA256 fingerprint of the host key, OpenSSH style (Base64, padding trimmed).</summary>
    public string FingerprintSha256 { get; set; } = string.Empty;

    /// <summary>When this key was first trusted (the TOFU confirmation moment).</summary>
    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this exact key was last seen on a connection.</summary>
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
}
