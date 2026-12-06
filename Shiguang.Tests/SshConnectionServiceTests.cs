using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B3, the session layer: <see cref="SshConnectionService"/>
/// owns the credential path (vault → decrypt → connector → forget)
/// and the TOFU policy. These tests drive it with a scripted
/// connector — the fake performs the trust-callback handshake exactly
/// like SSH.NET does (present key → ask → connect or abort), so the
/// three TOFU states, the lock gate (D1), the private-key path (B4:
/// parse locally, hand over the key, classify parse failures without
/// a network round-trip) and the re-read-on-every-connect rule (D5)
/// are all covered without a network. End-to-end against a real
/// server is device acceptance, by design of this environment.
/// </summary>
public sealed class SshConnectionServiceTests
{
    private const string FingerprintA = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string FingerprintB = "SHA256:BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    // ---------- Fakes ----------

    private sealed class FakeVaultSession : IVaultSession
    {
        public bool HasVault { get; set; } = true;

        public bool IsUnlocked { get; set; } = true;

        public UnlockThrottle Throttle { get; } = new();

        public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

        public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

        public DateTimeOffset? LastActivityAt => null;

        public int TouchCount { get; private set; }

        public event EventHandler? StateChanged;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default)
        {
            IsUnlocked = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(VaultUnlockResult.Success);
        }

        public TimeSpan UnlockWaitRemaining(DateTimeOffset now) => TimeSpan.Zero;

        public Task<bool> ChangeMasterPasswordAsync(
            string currentMasterPassword,
            string newMasterPassword,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public void Lock()
        {
            IsUnlocked = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Touch(DateTimeOffset? now = null) => TouchCount++;

        public bool CheckAutoLock(DateTimeOffset now) => false;

        public void NotifyBackgrounded(DateTimeOffset now)
        {
        }

        public bool CheckForegrounded(DateTimeOffset now) => false;

        // Identity "encryption": the tests assert on payload flow, the
        // real AES path is covered by the vault's own tests.
        public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

        /// <summary>The exact array the last DecryptPayload call
        /// handed out. The service under test receives this very
        /// instance, so the M1 zeroing test can inspect what the
        /// connect call left of it.</summary>
        public byte[]? LastDecryptedPlaintext { get; private set; }

        public byte[] DecryptPayload(ReadOnlySpan<byte> blob)
        {
            var plaintext = blob.ToArray();
            LastDecryptedPlaintext = plaintext;
            return plaintext;
        }
    }

    private sealed class InMemoryVaultRepository : IPasswordVaultRepository
    {
        public Dictionary<Guid, PasswordEntryRecord> Records { get; } = [];

        public Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<PasswordVaultMetaRecord?>(null);

        public Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(
                Records.Values.Where(record => record.DeletedAt is null).ToList());

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(string entryType, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(
                Records.Values.Where(record => record.DeletedAt is null && record.EntryType == entryType).ToList());

        public Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(Records.GetValueOrDefault(id));

        public Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default)
        {
            Records[entry.Id] = entry;
            return Task.CompletedTask;
        }

        public Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
        {
            if (Records.TryGetValue(id, out var record))
            {
                record.DeletedAt = deletedAt;
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>The real repository semantics, in memory: Save
    /// preserves FirstSeenAt (Match path), ReplaceTrust replaces the
    /// whole record (Changed path) — the distinction B1's review
    /// ruled on, reproduced faithfully so the service tests actually
    /// pin it.</summary>
    private sealed class InMemoryKnownHostsRepository : ISshKnownHostsRepository
    {
        public Dictionary<(string Host, int Port), SshKnownHostRecord> Records { get; } = [];

        private static string Normalize(string host) => host.Trim().ToLowerInvariant();

        private static SshKnownHostRecord Clone(SshKnownHostRecord record) => new()
        {
            Host = record.Host,
            Port = record.Port,
            KeyType = record.KeyType,
            FingerprintSha256 = record.FingerprintSha256,
            FirstSeenAt = record.FirstSeenAt,
            LastSeenAt = record.LastSeenAt,
        };

        public Task<SshKnownHostRecord?> GetAsync(string host, int port, CancellationToken cancellationToken = default)
            => Task.FromResult(
                Records.TryGetValue((Normalize(host), port), out var record) ? Clone(record) : null);

        public Task<IReadOnlyList<SshKnownHostRecord>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SshKnownHostRecord>>(
                Records.Values.Select(Clone).ToList());

        public Task SaveAsync(SshKnownHostRecord record, CancellationToken cancellationToken = default)
        {
            var key = (Normalize(record.Host), record.Port);
            if (Records.TryGetValue(key, out var existing))
            {
                existing.KeyType = record.KeyType;
                existing.FingerprintSha256 = record.FingerprintSha256;
                existing.LastSeenAt = record.LastSeenAt;
            }
            else
            {
                Records[key] = Clone(record);
            }

            return Task.CompletedTask;
        }

        public Task ReplaceTrustAsync(SshKnownHostRecord record, CancellationToken cancellationToken = default)
        {
            Records[(Normalize(record.Host), record.Port)] = Clone(record);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string host, int port, CancellationToken cancellationToken = default)
        {
            Records.Remove((Normalize(host), port));
            return Task.CompletedTask;
        }

        public async Task<SshHostKeyCheck> CheckAsync(
            string host, int port, string fingerprintSha256, CancellationToken cancellationToken = default)
        {
            var existing = await GetAsync(host, port, cancellationToken);
            if (existing is null)
            {
                return SshHostKeyCheck.Unknown;
            }

            return string.Equals(existing.FingerprintSha256, fingerprintSha256, StringComparison.Ordinal)
                ? SshHostKeyCheck.Match
                : SshHostKeyCheck.Changed;
        }
    }

    public sealed class FakeShellConnection : ISshShellConnection
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MemoryStream Stream { get; } = new();

        public Stream Output => Stream;

        public bool IsConnected { get; private set; } = true;

        public event Action<int>? Exited;

        public List<byte> Written { get; } = [];

        public (int Columns, int Rows)? LastResize { get; private set; }

        public void Write(ReadOnlySpan<byte> data) => Written.AddRange(data.ToArray());

        public void Resize(int columns, int rows) => LastResize = (columns, rows);

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task;

        public void End()
        {
            IsConnected = false;
            Exited?.Invoke(0);
            _exit.TrySetResult(0);
        }

        public void Dispose() => End();
    }

    /// <summary>Scripted connector: presents a fixed host key through
    /// the trust callback exactly like the real handshake — refused
    /// means abort with SshHostKeyRejected, trusted means "connect"
    /// (or throw the scripted failure).</summary>
    private sealed class FakeConnector : ISshConnector
    {
        public string PresentedFingerprint { get; set; } = FingerprintA;

        public string PresentedAlgorithm { get; set; } = "ssh-ed25519";

        public Exception? Failure { get; set; }

        public List<SshConnectionRequest> Requests { get; } = [];

        public List<FakeShellConnection> Shells { get; } = [];

        public Task<SshConnectOutcome> ConnectAsync(
            SshConnectionRequest request,
            Func<SshHostKeyInfo, bool> hostKeyTrust,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var presented = new SshHostKeyInfo(PresentedFingerprint, PresentedAlgorithm);
            if (!hostKeyTrust(presented))
            {
                return Task.FromResult<SshConnectOutcome>(
                    new SshHostKeyRejected(PresentedFingerprint, PresentedAlgorithm));
            }

            if (Failure is not null)
            {
                return Task.FromException<SshConnectOutcome>(Failure);
            }

            var shell = new FakeShellConnection();
            Shells.Add(shell);
            return Task.FromResult<SshConnectOutcome>(new SshConnected(
                shell, PresentedFingerprint, PresentedAlgorithm, "password", "SSH-2.0-OpenSSH_9.6"));
        }
    }

    // ---------- Setup helpers ----------

    private sealed class Fixture
    {
        public FakeVaultSession Session { get; } = new();

        public InMemoryVaultRepository Vault { get; } = new();

        public InMemoryKnownHostsRepository KnownHosts { get; } = new();

        public FakeConnector Connector { get; } = new();

        public SshConnectionService Service => new(Session, Vault, KnownHosts, Connector);

        public Guid SeedHost(SshHostEntryPayload payload)
        {
            var record = new PasswordEntryRecord
            {
                Id = Guid.NewGuid(),
                EntryType = VaultEntryTypes.SshHost,
                CipherBlob = Session.EncryptPayload(payload.Serialize()),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            Vault.Records[record.Id] = record;
            return record.Id;
        }

        public void TrustKey(string host, int port, string fingerprint, DateTimeOffset firstSeenAt)
        {
            KnownHosts.Records[(host.Trim().ToLowerInvariant(), port)] = new SshKnownHostRecord
            {
                Host = host,
                Port = port,
                KeyType = "ssh-ed25519",
                FingerprintSha256 = fingerprint,
                FirstSeenAt = firstSeenAt,
                LastSeenAt = firstSeenAt,
            };
        }
    }

    private static SshHostEntryPayload PasswordPayload(string password = "host-secret") => new()
    {
        Name = "Orange Pi 家里",
        Host = "10.0.0.29",
        Port = 22,
        Username = "leon",
        AuthMethod = SshAuthMethod.Password,
        Password = password,
    };

    // ---------- Tests ----------

    [Fact]
    public async Task Connect_WhenVaultLocked_ReturnsVaultLocked_AndNeverCallsTheConnector()
    {
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload());
        fixture.Session.IsUnlocked = false;

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        Assert.IsType<SshSessionVaultLocked>(outcome);
        Assert.Empty(fixture.Connector.Requests);
    }

    [Fact]
    public async Task Connect_MissingOrForeignEntry_ReturnsEntryUnavailable()
    {
        var fixture = new Fixture();

        Assert.IsType<SshSessionEntryUnavailable>(
            await fixture.Service.ConnectAsync(Guid.NewGuid(), 80, 24));

        var loginRecord = new PasswordEntryRecord
        {
            Id = Guid.NewGuid(),
            EntryType = VaultEntryTypes.Login,
            CipherBlob = fixture.Session.EncryptPayload(new PasswordEntryPayload { Title = "GitHub" }.Serialize()),
        };
        fixture.Vault.Records[loginRecord.Id] = loginRecord;

        Assert.IsType<SshSessionEntryUnavailable>(
            await fixture.Service.ConnectAsync(loginRecord.Id, 80, 24));
        Assert.Empty(fixture.Connector.Requests);
    }

    [Fact]
    public async Task Connect_PrivateKeyEntry_WithAnUnparseableKey_FailsLocally_WithoutTouchingTheConnector()
    {
        var fixture = new Fixture();
        var payload = PasswordPayload();
        payload.AuthMethod = SshAuthMethod.PrivateKey;
        payload.Password = string.Empty;
        payload.PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nAAAA\n-----END OPENSSH PRIVATE KEY-----";
        var entryId = fixture.SeedHost(payload);

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        // B4: the key is parsed BEFORE any network activity; a body
        // that cannot even yield its container structure classifies
        // as CorruptKey, and the connector is never invoked — the
        // failure cannot be misread as a server-side problem, and no
        // password-chain attempt happens with the wrong credential.
        var error = Assert.IsType<SshSessionPrivateKeyError>(outcome);
        Assert.Equal(SshPrivateKeyError.CorruptKey, error.Error);
        Assert.Empty(fixture.Connector.Requests);
    }

    [Fact]
    public async Task Connect_PrivateKeyEntry_HandsTheConnectorTheParsedKey_NotThePassword()
    {
        var fixture = new Fixture();
        var payload = PasswordPayload();
        payload.AuthMethod = SshAuthMethod.PrivateKey;
        payload.Password = string.Empty;
        payload.PrivateKey = SshKeyFixtures.RsaOpenSshPlain;
        var entryId = fixture.SeedHost(payload);
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, DateTimeOffset.UtcNow.AddDays(-1));

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var connected = Assert.IsType<SshSessionConnected>(outcome);
        var request = Assert.Single(fixture.Connector.Requests);
        Assert.NotNull(request.PrivateKey);
        Assert.Equal(string.Empty, request.Password);
        connected.Session.Dispose();
    }

    [Fact]
    public async Task Connect_PrivateKeyEntry_EncryptedKeyWithoutPassphrase_IsPassphraseRequired()
    {
        var fixture = new Fixture();
        var payload = PasswordPayload();
        payload.AuthMethod = SshAuthMethod.PrivateKey;
        payload.Password = string.Empty;
        payload.PrivateKey = SshKeyFixtures.RsaOpenSshEncrypted;
        payload.PrivateKeyPassphrase = string.Empty;
        var entryId = fixture.SeedHost(payload);

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var error = Assert.IsType<SshSessionPrivateKeyError>(outcome);
        Assert.Equal(SshPrivateKeyError.PassphraseRequired, error.Error);
        Assert.Empty(fixture.Connector.Requests);
    }

    [Fact]
    public async Task Connect_PrivateKeyEntry_EncryptedKeyWithWrongPassphrase_IsWrongPassphrase()
    {
        var fixture = new Fixture();
        var payload = PasswordPayload();
        payload.AuthMethod = SshAuthMethod.PrivateKey;
        payload.Password = string.Empty;
        payload.PrivateKey = SshKeyFixtures.RsaOpenSshEncrypted;
        payload.PrivateKeyPassphrase = SshKeyFixtures.WrongPassphrase;
        var entryId = fixture.SeedHost(payload);

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var error = Assert.IsType<SshSessionPrivateKeyError>(outcome);
        Assert.Equal(SshPrivateKeyError.WrongPassphrase, error.Error);
        Assert.Empty(fixture.Connector.Requests);
    }

    [Fact]
    public async Task Connect_PrivateKeyEntry_EncryptedKeyWithRightPassphrase_Connects()
    {
        var fixture = new Fixture();
        var payload = PasswordPayload();
        payload.AuthMethod = SshAuthMethod.PrivateKey;
        payload.Password = string.Empty;
        payload.PrivateKey = SshKeyFixtures.RsaPkcs8Encrypted;
        payload.PrivateKeyPassphrase = SshKeyFixtures.RightPassphrase;
        var entryId = fixture.SeedHost(payload);
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, DateTimeOffset.UtcNow.AddDays(-1));

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var connected = Assert.IsType<SshSessionConnected>(outcome);
        Assert.NotNull(Assert.Single(fixture.Connector.Requests).PrivateKey);
        connected.Session.Dispose();
    }

    [Fact]
    public async Task Connect_MatchingKey_Connects_AndAdvancesLastSeenOnly()
    {
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload());
        var firstSeen = DateTimeOffset.UtcNow.AddDays(-30);
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, firstSeen);

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var connected = Assert.IsType<SshSessionConnected>(outcome);
        Assert.Equal("leon@10.0.0.29:22", connected.Session.AddressText);
        Assert.Equal("password", connected.Session.AuthMethodUsed);
        Assert.Equal(FingerprintA, connected.Session.HostKeyFingerprintSha256);

        var request = Assert.Single(fixture.Connector.Requests);
        Assert.Equal("host-secret", request.Password);
        Assert.Equal("leon", request.Username);

        // Match path: LastSeenAt advances, FirstSeenAt is the trust's
        // history and must not move.
        var stored = await fixture.KnownHosts.GetAsync("10.0.0.29", 22);
        Assert.NotNull(stored);
        Assert.Equal(firstSeen, stored.FirstSeenAt);
        Assert.True(stored.LastSeenAt > firstSeen);
        connected.Session.Dispose();
    }

    [Fact]
    public async Task Connect_UnknownKey_RequiresTrust_ThenAcceptStoresAndConnects()
    {
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload());

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var required = Assert.IsType<SshSessionTrustRequired>(outcome);
        Assert.Equal(SshHostKeyCheck.Unknown, required.Challenge.Kind);
        Assert.Equal(FingerprintA, required.Challenge.FingerprintSha256);
        Assert.Equal("ssh-ed25519", required.Challenge.KeyAlgorithm);
        Assert.Null(required.Challenge.ExistingRecord);
        // No credential was offered to an untrusted key: the one
        // request the connector saw was aborted at the handshake.
        Assert.Single(fixture.Connector.Requests);
        Assert.Empty(fixture.Connector.Shells);

        var accepted = await fixture.Service.AcceptTrustAndConnectAsync(required.Challenge, 80, 24);

        var connected = Assert.IsType<SshSessionConnected>(accepted);
        var stored = await fixture.KnownHosts.GetAsync("10.0.0.29", 22);
        Assert.NotNull(stored);
        Assert.Equal(FingerprintA, stored.FingerprintSha256);
        Assert.True(DateTimeOffset.UtcNow - stored.FirstSeenAt < TimeSpan.FromMinutes(1));
        connected.Session.Dispose();
    }

    [Fact]
    public async Task Connect_ChangedKey_AcceptReplacesTrust_AndResetsFirstSeenAt()
    {
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload());
        var oldFirstSeen = DateTimeOffset.UtcNow.AddDays(-90);
        fixture.TrustKey("10.0.0.29", 22, FingerprintB, oldFirstSeen);
        fixture.Connector.PresentedFingerprint = FingerprintA;

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var required = Assert.IsType<SshSessionTrustRequired>(outcome);
        Assert.Equal(SshHostKeyCheck.Changed, required.Challenge.Kind);
        Assert.NotNull(required.Challenge.ExistingRecord);
        Assert.Equal(FingerprintB, required.Challenge.ExistingRecord.FingerprintSha256);
        Assert.Equal(oldFirstSeen, required.Challenge.ExistingRecord.FirstSeenAt);
        Assert.Equal(FingerprintA, required.Challenge.FingerprintSha256);

        var accepted = await fixture.Service.AcceptTrustAndConnectAsync(required.Challenge, 80, 24);
        Assert.IsType<SshSessionConnected>(accepted);

        // The B1 ruling, pinned: accepting a different key is a NEW
        // trust decision — FirstSeenAt belongs to the new key, not to
        // the replaced one. A plain Save would have kept the old date.
        var stored = await fixture.KnownHosts.GetAsync("10.0.0.29", 22);
        Assert.NotNull(stored);
        Assert.Equal(FingerprintA, stored.FingerprintSha256);
        Assert.NotEqual(oldFirstSeen, stored.FirstSeenAt);
        Assert.True(DateTimeOffset.UtcNow - stored.FirstSeenAt < TimeSpan.FromMinutes(1));
        ((SshSessionConnected)accepted).Session.Dispose();
    }

    [Fact]
    public async Task Connect_AuthFailure_ComesBackAsClassifiedFailure()
    {
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload());
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, DateTimeOffset.UtcNow.AddDays(-1));
        var failure = new SshConnectException(
            SshFailureKind.Authentication,
            "Permission denied (password,publickey).",
            [new SshAttemptRecord("password", SshFailureKind.Authentication,
                "Renci.SshNet.Common.SshAuthenticationException", "Permission denied (password,publickey).")],
            ["password", "publickey"],
            "SSH-2.0-OpenSSH_9.6");
        fixture.Connector.Failure = failure;

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var failed = Assert.IsType<SshSessionFailed>(outcome);
        Assert.Same(failure, failed.Error);
        Assert.Equal(SshFailureKind.Authentication, failed.Error.Kind);
    }

    [Fact]
    public async Task Connect_EveryTime_ReReadsTheCredentialFromTheVault()
    {
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload("first-password"));
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, DateTimeOffset.UtcNow.AddDays(-1));

        var first = Assert.IsType<SshSessionConnected>(await fixture.Service.ConnectAsync(entryId, 80, 24));
        first.Session.Dispose();

        // The user rotates the server password and edits the entry.
        // D5: a reconnect re-decrypts the entry — if anything in the
        // chain had cached the old password, this would use it.
        var record = fixture.Vault.Records[entryId];
        record.CipherBlob = fixture.Session.EncryptPayload(PasswordPayload("rotated-password").Serialize());
        fixture.Vault.Records[entryId] = record;

        var second = Assert.IsType<SshSessionConnected>(await fixture.Service.ConnectAsync(entryId, 80, 24));
        second.Session.Dispose();

        Assert.Equal(2, fixture.Connector.Requests.Count);
        Assert.Equal("first-password", fixture.Connector.Requests[0].Password);
        Assert.Equal("rotated-password", fixture.Connector.Requests[1].Password);
    }

    [Fact]
    public async Task Connect_AfterTheCall_TheDecryptedPayloadBytesAreZeroed()
    {
        // B3 review M1: the decrypted byte[] is the one copy of the
        // plaintext that can be reliably erased, and the service must
        // erase it. The fake session hands out an array it keeps a
        // reference to, so this asserts on the very bytes the service
        // deserialized from — full length (it really carried the
        // payload, secrets included), all zero afterwards.
        var fixture = new Fixture();
        var payload = PasswordPayload();
        payload.PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nfake\n-----END OPENSSH PRIVATE KEY-----";
        payload.PrivateKeyPassphrase = "key-passphrase";
        var entryId = fixture.SeedHost(payload);
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, DateTimeOffset.UtcNow.AddDays(-1));
        var expectedLength = payload.Serialize().Length;

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        var connected = Assert.IsType<SshSessionConnected>(outcome);
        connected.Session.Dispose();

        var plaintext = fixture.Session.LastDecryptedPlaintext;
        Assert.NotNull(plaintext);
        Assert.Equal(expectedLength, plaintext.Length);
        Assert.All(plaintext, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task Connect_WhenTheConnectorThrows_TheDecryptedPayloadBytesAreStillZeroed()
    {
        // The zeroing finally wraps deserialization itself, so a
        // connect that fails downstream (here: a classified auth
        // failure out of the connector) leaves the same erased array.
        var fixture = new Fixture();
        var entryId = fixture.SeedHost(PasswordPayload());
        fixture.TrustKey("10.0.0.29", 22, FingerprintA, DateTimeOffset.UtcNow.AddDays(-1));
        fixture.Connector.Failure = new SshConnectException(
            SshFailureKind.Authentication,
            "Permission denied (password,publickey).",
            [],
            ["password", "publickey"],
            "SSH-2.0-OpenSSH_9.6");

        var outcome = await fixture.Service.ConnectAsync(entryId, 80, 24);

        Assert.IsType<SshSessionFailed>(outcome);
        var plaintext = fixture.Session.LastDecryptedPlaintext;
        Assert.NotNull(plaintext);
        Assert.All(plaintext, b => Assert.Equal(0, b));
    }
}
