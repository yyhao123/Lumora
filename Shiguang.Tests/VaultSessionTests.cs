using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Stage-3 vault session: create / unlock / lock lifecycle against an
/// in-memory repository, the unlock throttle's integration (after the
/// free attempts a correct password is still refused until the wait
/// lapses), idle and background auto-lock, and master-password change.
/// Note CreateVaultAsync pays the production Argon2id cost (~1 s) —
/// these tests accept that instead of weakening the parameters.
/// </summary>
public sealed class VaultSessionTests
{
    private const string MasterPassword = "master password one";
    private const string NewMasterPassword = "master password two";

    private sealed class InMemoryVaultRepository : IPasswordVaultRepository
    {
        public PasswordVaultMetaRecord? Meta { get; private set; }

        public Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Meta);
        }

        public Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default)
        {
            Meta = meta;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<PasswordEntryRecord>>([]);
        }

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(string entryType, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<PasswordEntryRecord>>([]);
        }

        public Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<PasswordEntryRecord?>(null);
        }

        public Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private static async Task<(VaultSession Session, InMemoryVaultRepository Repository)> CreateUnlockedSessionAsync()
    {
        var repository = new InMemoryVaultRepository();
        var session = new VaultSession(repository);
        await session.InitializeAsync();
        await session.CreateVaultAsync(MasterPassword);
        return (session, repository);
    }

    [Fact]
    public async Task Unlock_WithoutVault_ReportsNoVault()
    {
        var session = new VaultSession(new InMemoryVaultRepository());

        Assert.Equal(VaultUnlockResult.NoVault, await session.UnlockAsync(MasterPassword));
        Assert.False(session.HasVault);
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task Create_UnlocksImmediately_AndPayloadRoundTrips()
    {
        var (session, _) = await CreateUnlockedSessionAsync();

        Assert.True(session.HasVault);
        Assert.True(session.IsUnlocked);

        var payload = new PasswordEntryPayload { Title = "GitHub", Username = "u", Password = "p" };
        var blob = session.EncryptPayload(payload.Serialize());
        var roundTripped = PasswordEntryPayload.Deserialize(session.DecryptPayload(blob));
        Assert.Equal("GitHub", roundTripped.Title);
        Assert.Equal("p", roundTripped.Password);
    }

    [Fact]
    public async Task Lock_ZeroesTheSession_AndPayloadAccessThrows()
    {
        var (session, _) = await CreateUnlockedSessionAsync();

        session.Lock();

        Assert.False(session.IsUnlocked);
        Assert.True(session.HasVault); // the vault still exists; only the key is gone
        Assert.Throws<InvalidOperationException>(() => session.EncryptPayload([1, 2, 3]));
    }

    [Fact]
    public async Task Unlock_WrongThenRightPassword()
    {
        var (session, _) = await CreateUnlockedSessionAsync();
        session.Lock();

        Assert.Equal(VaultUnlockResult.WrongPassword, await session.UnlockAsync("nope"));
        Assert.False(session.IsUnlocked);

        Assert.Equal(VaultUnlockResult.Success, await session.UnlockAsync(MasterPassword));
        Assert.True(session.IsUnlocked);
    }

    [Fact]
    public async Task Unlock_ThrottlesAfterFreeAttempts_EvenForTheRightPassword()
    {
        var (session, _) = await CreateUnlockedSessionAsync();
        session.Lock();

        for (var i = 0; i < UnlockThrottle.FreeAttempts + 1; i++)
        {
            Assert.Equal(VaultUnlockResult.WrongPassword, await session.UnlockAsync("nope"));
        }

        // The forced wait is now running: even the correct password is
        // refused without a key derivation.
        Assert.True(session.UnlockWaitRemaining(DateTimeOffset.UtcNow) > TimeSpan.Zero);
        Assert.Equal(VaultUnlockResult.Throttled, await session.UnlockAsync(MasterPassword));
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task AutoLock_LocksAfterTheIdleLimit_Only()
    {
        var (session, _) = await CreateUnlockedSessionAsync();
        var start = DateTimeOffset.UtcNow;
        session.Touch(start);

        Assert.False(session.CheckAutoLock(start + session.AutoLockAfter - TimeSpan.FromSeconds(1)));
        Assert.True(session.IsUnlocked);

        Assert.True(session.CheckAutoLock(start + session.AutoLockAfter));
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task Background_LocksAfterTheBackgroundLimit_Only()
    {
        var (session, _) = await CreateUnlockedSessionAsync();
        var start = DateTimeOffset.UtcNow;

        session.NotifyBackgrounded(start);
        Assert.False(session.CheckForegrounded(start + TimeSpan.FromSeconds(30)));
        Assert.True(session.IsUnlocked);

        session.NotifyBackgrounded(start);
        Assert.True(session.CheckForegrounded(start + session.BackgroundLockAfter));
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task ChangeMasterPassword_VerifiesCurrent_AndKeepsEntriesDecryptable()
    {
        var (session, _) = await CreateUnlockedSessionAsync();
        var payload = new PasswordEntryPayload { Title = "Mail", Password = "secret" };
        var blob = session.EncryptPayload(payload.Serialize());

        Assert.False(await session.ChangeMasterPasswordAsync("wrong current", NewMasterPassword));
        Assert.True(await session.ChangeMasterPasswordAsync(MasterPassword, NewMasterPassword));

        session.Lock();
        Assert.Equal(VaultUnlockResult.WrongPassword, await session.UnlockAsync(MasterPassword));
        Assert.Equal(VaultUnlockResult.Success, await session.UnlockAsync(NewMasterPassword));

        // The entry encrypted before the change decrypts unchanged:
        // only the vault key's wrapping was replaced.
        var roundTripped = PasswordEntryPayload.Deserialize(session.DecryptPayload(blob));
        Assert.Equal("secret", roundTripped.Password);
    }

    [Fact]
    public void MaskedUsername_HidesTheUsablePart()
    {
        Assert.Equal("hao****@qq.com", new PasswordEntryPayload { Username = "hao_x@qq.com" }.MaskedUsername);
        Assert.Equal("ab****", new PasswordEntryPayload { Username = "abcdef" }.MaskedUsername);
        Assert.Equal("a****", new PasswordEntryPayload { Username = "ab" }.MaskedUsername);
        Assert.Equal(string.Empty, new PasswordEntryPayload().MaskedUsername);
    }
}
