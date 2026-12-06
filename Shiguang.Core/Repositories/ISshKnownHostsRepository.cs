using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>Outcome of comparing a presented host key against the trusted store.</summary>
public enum SshHostKeyCheck
{
    /// <summary>No key has ever been trusted for this host:port — first use, needs user confirmation.</summary>
    Unknown = 0,

    /// <summary>The presented key matches the trusted one (same fingerprint; key type is informational).</summary>
    Match,

    /// <summary>A DIFFERENT key is trusted for this host:port — possible MITM or a rebuilt server; connections must be blocked pending the user.</summary>
    Changed,
}

/// <summary>
/// Persistence for TOFU host-key trust (the plaintext SshKnownHosts
/// table). Kept separate from the vault repository on purpose: trust
/// lookups happen BEFORE any connection — and potentially while the
/// vault is still locked — so they must not depend on vault state.
/// </summary>
public interface ISshKnownHostsRepository
{
    /// <summary>The trusted record for host:port, or null when never trusted.</summary>
    Task<SshKnownHostRecord?> GetAsync(string host, int port, CancellationToken cancellationToken = default);

    /// <summary>All trusted records, most recently seen first.</summary>
    Task<IReadOnlyList<SshKnownHostRecord>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts a new trust record, or — when host:port is already
    /// trusted — updates KeyType/FingerprintSha256/LastSeenAt while
    /// PRESERVING the original FirstSeenAt (the record's history is the
    /// point of TOFU). This is the Match path only: re-seeing the key
    /// that is already trusted. The Changed path (accepting a DIFFERENT
    /// key after the strong warning) must NOT call this method — use
    /// <see cref="ReplaceTrustAsync"/> so FirstSeenAt belongs to the key
    /// actually trusted now.
    /// </summary>
    Task SaveAsync(SshKnownHostRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the trust for host:port with a NEW trust decision: any
    /// existing record is deleted and the supplied record is stored
    /// as-is, so its FirstSeenAt — the moment THIS key started being
    /// trusted — replaces the old one. This is the ONLY entry point the
    /// Changed path may use after the user accepts a different host key;
    /// calling <see cref="SaveAsync"/> there would keep the old key's
    /// FirstSeenAt and make the trust history lie. Delete and insert
    /// happen as one operation, so the store never sits empty in
    /// between.
    /// </summary>
    Task ReplaceTrustAsync(SshKnownHostRecord record, CancellationToken cancellationToken = default);

    /// <summary>Removes trust for host:port (the next connection becomes a first-use confirmation again).</summary>
    Task DeleteAsync(string host, int port, CancellationToken cancellationToken = default);

    /// <summary>
    /// Classifies a presented fingerprint for host:port without
    /// modifying anything: Unknown (never trusted), Match (same
    /// fingerprint), Changed (a different fingerprint is on record).
    /// </summary>
    Task<SshHostKeyCheck> CheckAsync(string host, int port, string fingerprintSha256, CancellationToken cancellationToken = default);
}
