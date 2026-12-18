using System.Security.Cryptography;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Remembered unlock suppresses idle/background auto-lock (user
/// ruling 2026-12-18): with one-tap/cold-start entry the auto-lock
/// page protects nothing beyond the device lock screen. Manual
/// lock still suspends remembered unlock and truly locks; turning
/// remembered unlock off re-arms the 5-minute idle / 1-minute
/// background auto-lock. The PIN app lock is untouched.
/// </summary>
public sealed class RememberedNoAutoLockTests
{
    private const string DiaryPassword = "correct horse battery staple";
    private static readonly Guid BookId = Guid.NewGuid();

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class FakeMetaStore : IDiaryEncryptionMetaStore
    {
        public DiaryEncryptionMetaRecord? Record { get; set; }

        public Task<DiaryEncryptionMetaRecord?> GetMetaAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Record);

        public Task SaveMetaAsync(
            DiaryEncryptionMetaRecord meta, CancellationToken cancellationToken = default)
        {
            Record = meta;
            return Task.CompletedTask;
        }

        public Task DeleteMetaAsync(CancellationToken cancellationToken = default)
        {
            Record = null;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCustody : IDiaryKeyCustodyService
    {
        private byte[]? _key;

        public bool IsSupported => true;

        public Action<string>? DiagnosticSink { get; set; }

        public bool Enabled { get; private set; }

        public bool Suspended { get; private set; }

        public bool FailClearSuspension { get; set; }

        public Task<DiaryKeyCustodyState> GetStateAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DiaryKeyCustodyState(
                true, Enabled, Suspended,
                DiaryKeyCustodySecurityLevel.TrustedEnvironment, false));

        public Task<DiaryKeyCustodyStoreResult> StoreAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey,
            CancellationToken cancellationToken = default)
        {
            _key = diaryKey.ToArray();
            Enabled = true;
            Suspended = false;
            return Task.FromResult(DiaryKeyCustodyStoreResult.Stored);
        }

        public Task<DiaryKeyCustodyRetrieveResult> TryRetrieveAsync(
            Guid bookId, int keyVersion, CancellationToken cancellationToken = default)
        {
            if (!Enabled || _key is null)
            {
                return Task.FromResult(
                    DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.NotEnabled));
            }

            if (Suspended)
            {
                return Task.FromResult(
                    DiaryKeyCustodyRetrieveResult.Fail(DiaryKeyCustodyRetrieveOutcome.Suspended));
            }

            return Task.FromResult(new DiaryKeyCustodyRetrieveResult(
                DiaryKeyCustodyRetrieveOutcome.Retrieved, (byte[])_key.Clone()));
        }

        public Task<bool> SetSuspendedAsync(
            bool suspended, CancellationToken cancellationToken = default)
        {
            if (!suspended && FailClearSuspension)
            {
                return Task.FromResult(false);
            }

            Suspended = suspended;
            return Task.FromResult(true);
        }

        public Task<bool> ClearAsync(
            CancellationToken cancellationToken = default,
            DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.SwitchDisabled)
        {
            if (_key is not null)
            {
                CryptographicOperations.ZeroMemory(_key);
                _key = null;
            }

            Enabled = false;
            Suspended = false;
            return Task.FromResult(true);
        }
    }

    private static (FakeMetaStore Store, FakeCustody Custody, DiaryEncryptionSession Session)
        CreateSession()
    {
        var store = new FakeMetaStore();
        var (material, diaryKey) = DiaryKeyMaterial.Create(DiaryPassword, FastParameters());
        try
        {
            store.Record = DiaryEncryptionMetaRecord.FromMaterial(
                material, DateTimeOffset.UtcNow);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(diaryKey);
        }

        var custody = new FakeCustody();
        var session = new DiaryEncryptionSession(
            store, custody, _ => Task.FromResult(BookId));
        return (store, custody, session);
    }

    private static DiaryEncryptionSession FreshSession(
        FakeMetaStore store, FakeCustody custody) =>
        new(store, custody, _ => Task.FromResult(BookId));

    private static async Task UnlockAndEnableAsync(DiaryEncryptionSession session)
    {
        await session.InitializeAsync();
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await session.EnableRememberedUnlockAsync(DiaryPassword));
    }

    [Fact]
    public async Task RememberedOn_IdleAndBackground_DoNotAutoLock()
    {
        var (_, _, session) = CreateSession();
        await UnlockAndEnableAsync(session);

        var now = DateTimeOffset.UtcNow;
        session.Touch(now);
        Assert.False(session.IsAutoLockDue(now.AddHours(2)));
        Assert.False(session.CheckAutoLock(now.AddHours(2)));
        Assert.True(session.IsUnlocked);

        session.NotifyBackgrounded(now);
        Assert.False(session.IsAutoLockDue(now.AddHours(2)));
        Assert.False(session.CheckForegrounded(now.AddHours(2)));
        Assert.True(session.IsUnlocked);
    }

    [Fact]
    public async Task RememberedOff_IdleAndBackground_AutoLock()
    {
        var (_, _, session) = CreateSession();
        await session.InitializeAsync();
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));

        var now = DateTimeOffset.UtcNow;
        session.Touch(now);
        Assert.True(session.IsAutoLockDue(now.AddMinutes(6)));
        Assert.True(session.CheckAutoLock(now.AddMinutes(6)));
        Assert.False(session.IsUnlocked);

        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        session.NotifyBackgrounded(now);
        Assert.True(session.CheckForegrounded(now.AddMinutes(2)));
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task DisableRemembered_ReArmsAutoLockFromDisableMoment()
    {
        var (_, _, session) = CreateSession();
        await UnlockAndEnableAsync(session);

        var now = DateTimeOffset.UtcNow;
        session.Touch(now.AddHours(-2));
        Assert.False(session.CheckAutoLock(now));

        await session.DisableRememberedUnlockAsync();
        // Re-armed, but the idle clock restarted at disable: no
        // instant lock, lock after a fresh 5 idle minutes.
        Assert.False(session.CheckAutoLock(DateTimeOffset.UtcNow));
        var afterDisable = DateTimeOffset.UtcNow;
        session.Touch(afterDisable);
        Assert.True(session.CheckAutoLock(afterDisable.AddMinutes(6)));
        Assert.False(session.IsUnlocked);
    }

    [Fact]
    public async Task ManualLock_Suspends_PasswordUnlockRestoresSuppression()
    {
        var (_, custody, session) = CreateSession();
        await UnlockAndEnableAsync(session);

        // Manual lock procedure: suspend first, then lock.
        Assert.True(await session.SuspendRememberedUnlockAsync());
        session.Lock();
        Assert.False(session.IsUnlocked);
        Assert.True(custody.Suspended);
        Assert.Equal(
            DiaryRememberedUnlockResult.Suspended,
            await session.UnlockRememberedAsync());

        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        Assert.False(custody.Suspended);

        var now = DateTimeOffset.UtcNow;
        session.Touch(now);
        Assert.False(session.CheckAutoLock(now.AddHours(2)));
        session.NotifyBackgrounded(now);
        Assert.False(session.CheckForegrounded(now.AddHours(2)));
        Assert.True(session.IsUnlocked);
    }

    [Fact]
    public async Task ColdStartRememberedUnlock_NoAutoLock()
    {
        var (store, custody, session) = CreateSession();
        await UnlockAndEnableAsync(session);
        session.Lock();

        var fresh = FreshSession(store, custody);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(fresh.IsUnlocked);

        var now = DateTimeOffset.UtcNow;
        fresh.Touch(now);
        Assert.False(fresh.CheckAutoLock(now.AddHours(2)));
        fresh.NotifyBackgrounded(now);
        Assert.False(fresh.CheckForegrounded(now.AddHours(2)));
        Assert.True(fresh.IsUnlocked);
    }

    [Fact]
    public async Task SuspensionClearFailure_AutoLockStaysArmed()
    {
        var (_, custody, session) = CreateSession();
        await UnlockAndEnableAsync(session);
        Assert.True(await session.SuspendRememberedUnlockAsync());
        session.Lock();

        custody.FailClearSuspension = true;
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        Assert.True(custody.Suspended);

        var now = DateTimeOffset.UtcNow;
        session.Touch(now);
        Assert.True(session.CheckAutoLock(now.AddMinutes(6)));
        Assert.False(session.IsUnlocked);
    }
}
