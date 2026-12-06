using System.Security.Cryptography;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Core.Ssh;

/// <summary>Default <see cref="ISshConnectionService"/>; see the
/// interface for the credential and trust discipline this implements.</summary>
public sealed class SshConnectionService : ISshConnectionService
{
    private readonly IVaultSession _vaultSession;
    private readonly IPasswordVaultRepository _vaultRepository;
    private readonly ISshKnownHostsRepository _knownHosts;
    private readonly ISshConnector _connector;

    public SshConnectionService(
        IVaultSession vaultSession,
        IPasswordVaultRepository vaultRepository,
        ISshKnownHostsRepository knownHosts,
        ISshConnector connector)
    {
        _vaultSession = vaultSession ?? throw new ArgumentNullException(nameof(vaultSession));
        _vaultRepository = vaultRepository ?? throw new ArgumentNullException(nameof(vaultRepository));
        _knownHosts = knownHosts ?? throw new ArgumentNullException(nameof(knownHosts));
        _connector = connector ?? throw new ArgumentNullException(nameof(connector));
    }

    public async Task<SshSessionOutcome> ConnectAsync(
        Guid entryId, int columns, int rows, CancellationToken cancellationToken = default)
    {
        if (!_vaultSession.IsUnlocked)
        {
            return new SshSessionVaultLocked();
        }

        var payload = await LoadPayloadAsync(entryId, cancellationToken).ConfigureAwait(false);
        if (payload is null)
        {
            return new SshSessionEntryUnavailable();
        }

        return await ConnectWithPayloadAsync(entryId, payload, columns, rows, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SshSessionOutcome> AcceptTrustAndConnectAsync(
        SshHostKeyChallenge challenge, int columns, int rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(challenge);

        var now = DateTimeOffset.UtcNow;
        var record = new SshKnownHostRecord
        {
            Host = challenge.Host,
            Port = challenge.Port,
            KeyType = challenge.KeyAlgorithm,
            FingerprintSha256 = challenge.FingerprintSha256,
            FirstSeenAt = now,
            LastSeenAt = now,
        };

        if (challenge.Kind == SshHostKeyCheck.Changed)
        {
            // A changed key is a NEW trust decision: the record is
            // replaced wholesale so FirstSeenAt belongs to the key
            // trusted from this moment. A plain Save would preserve
            // the old key's FirstSeenAt and make the trust history
            // lie (B1 review ruling, hence ReplaceTrustAsync exists).
            await _knownHosts.ReplaceTrustAsync(record, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _knownHosts.SaveAsync(record, cancellationToken).ConfigureAwait(false);
        }

        return await ConnectAsync(challenge.EntryId, columns, rows, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads and decrypts the entry's payload. The result is a
    /// method-local secret: callers must not store it. Returns null
    /// when the entry is missing, soft-deleted, of another type, or
    /// its blob no longer decrypts (corruption) — the caller cannot
    /// and should not distinguish those.
    ///
    /// The decrypted byte array is the one copy of the plaintext that
    /// CAN be reliably erased (the strings deserialized from it
    /// cannot), so it is zeroed in a finally the moment
    /// deserialization is done with it — success and failure alike
    /// (B3 review M1).
    /// </summary>
    private async Task<SshHostEntryPayload?> LoadPayloadAsync(Guid entryId, CancellationToken cancellationToken)
    {
        var record = await _vaultRepository.GetEntryAsync(entryId, cancellationToken).ConfigureAwait(false);
        if (record is null || record.DeletedAt is not null || record.EntryType != VaultEntryTypes.SshHost)
        {
            return null;
        }

        byte[]? plaintext = null;
        try
        {
            plaintext = _vaultSession.DecryptPayload(record.CipherBlob);
            return SshHostEntryPayload.Deserialize(plaintext);
        }
        catch (Exception)
        {
            // A blob that no longer decrypts or parses: unavailable,
            // and its content is never logged.
            return null;
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private async Task<SshSessionOutcome> ConnectWithPayloadAsync(
        Guid entryId, SshHostEntryPayload payload, int columns, int rows, CancellationToken cancellationToken)
    {
        // Private-key entries: parse the stored key HERE, before any
        // network activity. A key that does not parse (classified per
        // the B1 contract) ends the call as SshSessionPrivateKeyError
        // — it must not reach the connector, where its failure would
        // be misread as a server-side problem. The parsed key file is
        // this call's property: the connector only borrows it for the
        // authentication method, and it is disposed in the finally
        // below whether the connection lives or dies (a live session
        // does not need it — authentication is a connect-time act,
        // and the connector has already dropped its reference to the
        // authentication method by then).
        Renci.SshNet.PrivateKeyFile? keyFile = null;
        if (payload.AuthMethod == SshAuthMethod.PrivateKey)
        {
            try
            {
                keyFile = SshPrivateKeyParser.Parse(payload.PrivateKey, payload.PrivateKeyPassphrase);
            }
            catch (SshPrivateKeyException ex)
            {
                payload.ScrubSecrets();
                return new SshSessionPrivateKeyError(ex.Error);
            }
        }

        // TOFU policy, consulted synchronously by the connector during
        // each handshake (it runs on the connector's worker thread, so
        // blocking on the repository here is safe and keeps the policy
        // in exactly one place). Only an exact Match is trusted
        // silently; Unknown and Changed both refuse the handshake —
        // before any credential is offered — and surface as a
        // challenge for the user to decide (plan D2).
        SshHostKeyChallenge? challenge = null;
        SshKnownHostRecord? matchedRecord = null;

        bool Trust(SshHostKeyInfo presented)
        {
            var check = _knownHosts
                .CheckAsync(payload.Host, payload.Port, presented.FingerprintSha256)
                .GetAwaiter().GetResult();
            if (check == SshHostKeyCheck.Match)
            {
                matchedRecord = _knownHosts
                    .GetAsync(payload.Host, payload.Port)
                    .GetAwaiter().GetResult();
                return true;
            }

            var existing = _knownHosts
                .GetAsync(payload.Host, payload.Port)
                .GetAwaiter().GetResult();
            challenge = new SshHostKeyChallenge(
                entryId,
                payload.Host,
                payload.Port,
                presented.KeyAlgorithm,
                presented.FingerprintSha256,
                check,
                existing);
            return false;
        }

        var request = new SshConnectionRequest(
            payload.Host, payload.Port, payload.Username, payload.Password, columns, rows, keyFile);

        SshConnectOutcome outcome;
        try
        {
            outcome = await _connector.ConnectAsync(request, Trust, cancellationToken).ConfigureAwait(false);
        }
        catch (SshConnectException ex)
        {
            return new SshSessionFailed(ex);
        }
        finally
        {
            // The parsed key file dies with this call (see above);
            // disposing it here covers the connected, refused and
            // thrown paths alike.
            keyFile?.Dispose();

            // The payload is method-local and dies with this call;
            // scrubbing ALL its secret fields (password, private key,
            // key passphrase — symmetric discipline, B3 review M1) is
            // cheap defense in depth for the window before the GC
            // collects it. Strings are immutable, so this only drops
            // the references; the reliably erased copy is the
            // decrypted byte array, zeroed in LoadPayloadAsync.
            // Nothing in the session, this service, or the outcome
            // keeps a copy.
            payload.ScrubSecrets();
        }

        switch (outcome)
        {
            case SshHostKeyRejected:
                // The trust callback refused the key and recorded why.
                return challenge is not null
                    ? new SshSessionTrustRequired(challenge)
                    : new SshSessionFailed(new SshConnectException(
                        SshFailureKind.HostKey,
                        "Host key was refused without a recorded challenge.",
                        [],
                        null));

            case SshConnected connected:
                if (matchedRecord is not null)
                {
                    // Match path: re-seeing the trusted key advances
                    // LastSeenAt only; SaveAsync preserves FirstSeenAt
                    // by design (and this is the ONLY path allowed to
                    // use it — see the repository contract).
                    var seen = new SshKnownHostRecord
                    {
                        Host = matchedRecord.Host,
                        Port = matchedRecord.Port,
                        KeyType = connected.HostKeyAlgorithm,
                        FingerprintSha256 = matchedRecord.FingerprintSha256,
                        FirstSeenAt = matchedRecord.FirstSeenAt,
                        LastSeenAt = DateTimeOffset.UtcNow,
                    };
                    await _knownHosts.SaveAsync(seen, cancellationToken).ConfigureAwait(false);
                }

                var session = new SshSession(
                    entryId,
                    payload.Name,
                    $"{payload.Username}@{payload.Host}:{payload.Port}",
                    connected.AuthMethodUsed,
                    connected.ServerVersion,
                    connected.HostKeyFingerprintSha256,
                    connected.Connection);
                return new SshSessionConnected(session);

            default:
                return new SshSessionFailed(new SshConnectException(
                    SshFailureKind.Other,
                    "Unknown connector outcome.",
                    [],
                    null));
        }
    }
}
