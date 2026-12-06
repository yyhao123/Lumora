using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.Ssh;

/// <summary>Result of asking <see cref="ISshConnectionService"/> to open
/// (or re-open) a session for a vault entry.</summary>
public abstract record SshSessionOutcome;

/// <summary>The session is up.</summary>
public sealed record SshSessionConnected(SshSession Session) : SshSessionOutcome;

/// <summary>
/// The server presented a host key that is not (or no longer) trusted.
/// Nothing was connected and no credential was offered. The caller
/// shows the challenge; on acceptance it calls
/// <see cref="ISshConnectionService.AcceptTrustAndConnectAsync"/> with
/// this very challenge, on rejection it simply drops it.
/// </summary>
public sealed record SshSessionTrustRequired(SshHostKeyChallenge Challenge) : SshSessionOutcome;

/// <summary>A classified connection failure (network / authentication / …).</summary>
public sealed record SshSessionFailed(SshConnectException Error) : SshSessionOutcome;

/// <summary>The vault is locked, so no credential can be taken. The
/// caller routes the user through an unlock first (plan D1/D5).</summary>
public sealed record SshSessionVaultLocked : SshSessionOutcome;

/// <summary>The entry's private key could not be parsed into a
/// usable key at all, classified per the B1 contract
/// (<see cref="SshPrivateKeyError"/>): empty, unsupported format,
/// passphrase missing or wrong, unsupported algorithm, corrupt
/// material. No connection was attempted — a key that does not parse
/// locally must not produce a network round-trip or a misleading
/// authentication failure. The caller turns the classification into
/// its specific user-facing message.</summary>
public sealed record SshSessionPrivateKeyError(SshPrivateKeyError Error) : SshSessionOutcome;

/// <summary>The entry is gone, is not an ssh-host entry, or its blob no
/// longer decrypts — there is nothing to connect to.</summary>
public sealed record SshSessionEntryUnavailable : SshSessionOutcome;

/// <summary>
/// A pending TOFU decision, produced when a server presents a host key
/// that is not currently trusted. Carries everything the confirmation
/// dialog (plan D2) must show: for a first sighting, the presented
/// fingerprint; for a change, the previously trusted record (old
/// fingerprint and its FirstSeenAt — the evidence a user judges
/// "server rebuilt" vs "possible MITM" by) alongside the new one.
/// </summary>
public sealed record SshHostKeyChallenge(
    Guid EntryId,
    string Host,
    int Port,
    string KeyAlgorithm,
    string FingerprintSha256,
    SshHostKeyCheck Kind,
    SshKnownHostRecord? ExistingRecord);

/// <summary>
/// The session layer above <see cref="ISshConnector"/>: owns the
/// credential path (vault entry → decrypt → connector → forget) and
/// the TOFU trust policy, so both shells and every test exercise
/// exactly one implementation.
///
/// Credential discipline: the decrypted payload is a method-local
/// value. It is read fresh from the vault on EVERY connect (initial
/// and reconnect alike — plan D5), handed to the connector, and never
/// stored on this service, on the returned <see cref="SshSession"/>,
/// or anywhere else. While the vault is locked no credential can be
/// taken at all, which is what makes new connections and reconnects
/// require an unlock (plan D1) while already-established sessions —
/// which hold no vault material — simply live on.
/// </summary>
public interface ISshConnectionService
{
    /// <summary>Opens a session for the given vault entry at the given
    /// initial terminal size (the grid resizes live afterwards).</summary>
    Task<SshSessionOutcome> ConnectAsync(
        Guid entryId, int columns, int rows, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the user's trust decision for a challenge and retries
    /// the connection: a first sighting is stored with
    /// <see cref="ISshKnownHostsRepository.SaveAsync"/>; a CHANGE is
    /// stored with <see cref="ISshKnownHostsRepository.ReplaceTrustAsync"/>
    /// only — never a plain Save — so the new key's FirstSeenAt starts
    /// at this decision (B1 review ruling). The retry re-reads the
    /// credential from the vault like any other connect.
    /// </summary>
    Task<SshSessionOutcome> AcceptTrustAndConnectAsync(
        SshHostKeyChallenge challenge, int columns, int rows, CancellationToken cancellationToken = default);
}
