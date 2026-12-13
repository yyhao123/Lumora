using System.Security.Cryptography;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Remembered unlock F3 acceptance (plan §八 items 1–10, sandbox
/// half). Every "restart" below rebuilds the repository, custody,
/// session, lock coordinator and book gate over the same on-disk
/// diary database and custody state file — the process-death shape.
/// Only the platform wrap key is faked: it lives in its own file
/// standing in for the Keystore alias (survives restart, deleted by
/// Clear, absent = permanent invalidation), while the state file,
/// failure classification, session and gate under test are the
/// shipped code. Device-only halves (flash, BFU, backup set) stay
/// on the report's device checklist.
/// </summary>
public sealed class RememberedUnlockF3AcceptanceTests
{
    private const string DiaryPassword = "correct horse battery staple";
    private const string NewDiaryPassword = "a brand new diary password";
    private const string EntryContent = "F3 重启链验收正文";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class FileKeyCustody : DiaryKeyCustodyServiceBase
    {
        private readonly string _keyFilePath;

        public FileKeyCustody(string stateFilePath, string keyFilePath)
            : base(stateFilePath) => _keyFilePath = keyFilePath;

        public DiaryKeyUnwrapOutcome? ForcedUnwrapOutcome { get; set; }

        public override bool IsSupported => true;

        protected override bool HasSecureLockScreen() => true;

        protected override async Task<(DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)>
            WrapKeyAsync(Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey,
                bool allowStrongBox, CancellationToken cancellationToken)
        {
            var wrapKey = RandomNumberGenerator.GetBytes(32);
            await File.WriteAllBytesAsync(_keyFilePath, wrapKey, cancellationToken);
            var iv = RandomNumberGenerator.GetBytes(RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = new byte[diaryKey.Length];
            var tag = new byte[RememberedDiaryKeyFormat.TagSizeBytes];
            using var aes = new AesGcm(wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
            aes.Encrypt(iv, diaryKey.Span, ciphertext, tag,
                RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
            CryptographicOperations.ZeroMemory(wrapKey);
            var wrapped = new byte[RememberedDiaryKeyFormat.WrappedSizeBytes];
            wrapped[0] = RememberedDiaryKeyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);
            return (DiaryKeyWrapOutcome.Wrapped, wrapped,
                DiaryKeyCustodySecurityLevel.TrustedEnvironment, null);
        }

        protected override async Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped,
            CancellationToken cancellationToken)
        {
            if (ForcedUnwrapOutcome is { } forced)
            {
                return (forced, null, "FakePlatformFailure");
            }

            if (!File.Exists(_keyFilePath))
            {
                // H1: Keystore alias gone is retained, not cleared.
                return (DiaryKeyUnwrapOutcome.PlatformFailure, null, "KeyAliasMissing");
            }

            var wrapKey = await File.ReadAllBytesAsync(_keyFilePath, cancellationToken);
            var plaintext = new byte[RememberedDiaryKeyFormat.DiaryKeySizeBytes];
            try
            {
                using var aes = new AesGcm(wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
                aes.Decrypt(
                    wrapped.Slice(1, RememberedDiaryKeyFormat.IvSizeBytes).Span,
                    wrapped.Slice(1 + RememberedDiaryKeyFormat.IvSizeBytes,
                        RememberedDiaryKeyFormat.DiaryKeySizeBytes).Span,
                    wrapped.Slice(1 + RememberedDiaryKeyFormat.IvSizeBytes
                        + RememberedDiaryKeyFormat.DiaryKeySizeBytes).Span,
                    plaintext,
                    RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
                return (DiaryKeyUnwrapOutcome.Unwrapped, plaintext, null);
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return (DiaryKeyUnwrapOutcome.PlatformFailure, null, ex.GetType().FullName);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(wrapKey);
            }
        }

        protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
        {
            File.Delete(_keyFilePath);
            return Task.CompletedTask;
        }
    }

    private sealed record Process(
        SqliteDiaryRepository Repository,
        FileKeyCustody Custody,
        DiaryEncryptionSession Session,
        DiaryLockCoordinator Coordinator,
        BookGateCoordinator Gate);

    private sealed class World
    {
        public required string DirectoryPath { get; init; }
        public string DbPath => Path.Combine(DirectoryPath, "diary.db");
        public string StatePath => Path.Combine(DirectoryPath, "custody.bin");
        public string KeyPath => Path.Combine(DirectoryPath, "platform-key.bin");
        public Guid EntryId { get; set; }

        public Process Restart()
        {
            var repository = new SqliteDiaryRepository(new StorageOptions(DbPath));
            var custody = new FileKeyCustody(StatePath, KeyPath);
            var session = new DiaryEncryptionSession(
                repository, custody,
                async ct => (await repository.GetDefaultBookAsync(ct)).Id);
            repository.EncryptionSession = session;
            var coordinator = new DiaryLockCoordinator();
            repository.LockCoordinator = coordinator;
            return new Process(repository, custody, session, coordinator,
                new BookGateCoordinator(session, coordinator));
        }
    }

    private static async Task<(World World, Process Process)> SetupEnabledAsync()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var world = new World { DirectoryPath = directory };
        var process = world.Restart();
        await process.Session.InitializeAsync();
        await process.Session.SetupAsync(DiaryPassword, FastParameters());
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await process.Session.EnableRememberedUnlockAsync(DiaryPassword));
        var entry = new DiaryEntry { Title = "F3", Content = EntryContent };
        await process.Repository.SaveAsync(entry);
        world.EntryId = entry.Id;
        return (world, process);
    }

    private static async Task<Process> ColdStartAsync(World world)
    {
        var process = world.Restart();
        await process.Session.InitializeAsync();
        process.Gate.MarkInitialized();
        return process;
    }

    private static async Task AssertEntryReadableAsync(World world, Process process)
    {
        var entry = await process.Repository.GetByIdAsync(world.EntryId);
        Assert.NotNull(entry);
        Assert.Equal(EntryContent, entry!.Content);
    }

    // §八.1 cold start auto-enters and reads real encrypted content.
    [Fact]
    public async Task Item1_RestartChain_ColdStartAutoUnlocks_AndReadsEntry()
    {
        var (world, _) = await SetupEnabledAsync();

        var cold = await ColdStartAsync(world);
        Assert.False(cold.Session.IsUnlocked);
        Assert.True(cold.Gate.IsColdRememberedAttemptPending);
        Assert.Equal(BookGateState.Unknown, cold.Gate.State);

        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.Unlocked, cold.Gate.State);
        await AssertEntryReadableAsync(world, cold);
    }

    // §八.2 manual lock suspends across restart; one password entry
    // restores auto-entry on the next cold start.
    [Fact]
    public async Task Item2_RestartChain_ManualLockSuspends_PasswordRestoresAuto()
    {
        var (world, process) = await SetupEnabledAsync();
        Assert.Equal(
            DiaryLockOutcome.Locked,
            await process.Coordinator.RequestLockAsync(process.Session, DiaryLockReason.Manual));

        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Suspended,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.Locked, cold.Gate.State);
        Assert.Equal(DiaryUnlockResult.Success, await cold.Session.UnlockAsync(DiaryPassword));
        await AssertEntryReadableAsync(world, cold);

        var next = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await next.Gate.TryColdStartRememberedUnlockAsync());
        await AssertEntryReadableAsync(world, next);
    }

    // §八.3 disabling deletes wrapped key and platform key; the next
    // cold start needs the password.
    [Fact]
    public async Task Item3_Disable_DeletesStateAndPlatformKey_RestartNeedsPassword()
    {
        var (world, process) = await SetupEnabledAsync();
        await process.Session.DisableRememberedUnlockAsync();
        Assert.False(File.Exists(world.StatePath));
        Assert.False(File.Exists(world.KeyPath));

        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.NotEnabled,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.Locked, cold.Gate.State);
        Assert.Equal(DiaryUnlockResult.Success, await cold.Session.UnlockAsync(DiaryPassword));
        await AssertEntryReadableAsync(world, cold);
    }

    // §八.4 password change keeps remembered unlock (Diary Key
    // unchanged); the old password dies, the new one works.
    [Fact]
    public async Task Item4_ChangePassword_RestartStillAuto_OldPasswordDead()
    {
        var (world, process) = await SetupEnabledAsync();
        Assert.True(await process.Session.ChangePasswordAsync(
            DiaryPassword, NewDiaryPassword, FastParameters()));

        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        await AssertEntryReadableAsync(world, cold);

        cold.Session.Lock();
        Assert.Equal(DiaryUnlockResult.WrongPassword, await cold.Session.UnlockAsync(DiaryPassword));
        Assert.Equal(DiaryUnlockResult.Success, await cold.Session.UnlockAsync(NewDiaryPassword));
    }

    // §八.5 as hardened by H1/H2: platform key deleted / wrapped
    // blob corrupted are platform failures — custody and switch
    // are retained, no expiry notice, password entry loses
    // nothing and self-heals custody by rebuilding it.
    [Fact]
    public async Task Item5_PlatformKeyDeleted_FallbackNoLossSelfHeals()
    {
        var (world, _) = await SetupEnabledAsync();
        File.Delete(world.KeyPath);

        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.Locked, cold.Gate.State);
        Assert.False(cold.Session.RememberedUnlockInvalidatedNoticePending);
        Assert.True(cold.Session.RememberedUnlockTemporarilyUnavailable);
        Assert.True(File.Exists(world.StatePath));

        Assert.Equal(DiaryUnlockResult.Success, await cold.Session.UnlockAsync(DiaryPassword));
        await AssertEntryReadableAsync(world, cold);
        Assert.True(File.Exists(world.StatePath));
        Assert.True(File.Exists(world.KeyPath)); // self-heal rebuilt it
        Assert.True((await cold.Session.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(cold.Session.RememberedUnlockTemporarilyUnavailable);
    }

    [Fact]
    public async Task Item5_WrappedBlobCorrupted_FallbackNoLossSelfHeals()
    {
        var (world, _) = await SetupEnabledAsync();
        var bytes = await File.ReadAllBytesAsync(world.StatePath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(world.StatePath, bytes);

        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.False(cold.Session.RememberedUnlockInvalidatedNoticePending);
        Assert.True(File.Exists(world.StatePath));
        Assert.Equal(DiaryUnlockResult.Success, await cold.Session.UnlockAsync(DiaryPassword));
        await AssertEntryReadableAsync(world, cold);
        Assert.True(File.Exists(world.StatePath));
        Assert.True((await cold.Session.GetRememberedUnlockStateAsync()).IsEnabled);
    }

    // §八.6 auto-lock: one-tap enters, password path works, and an
    // active throttle never blocks one-tap.
    [Fact]
    public async Task Item6_AutoLock_OneTapAndPassword_ThrottleDoesNotBlockOneTap()
    {
        var (world, _) = await SetupEnabledAsync();
        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await cold.Gate.TryColdStartRememberedUnlockAsync());

        Assert.Equal(
            DiaryLockOutcome.Locked,
            await cold.Coordinator.RequestLockAsync(cold.Session, DiaryLockReason.Auto));
        Assert.False((await cold.Session.GetRememberedUnlockStateAsync()).IsSuspended);
        var login = new BookLoginViewModel(cold.Session);
        await login.BeginRoundAsync();
        Assert.True(login.ShowRememberedUnlock);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await login.UnlockRememberedCoreAsync());
        await AssertEntryReadableAsync(world, cold);

        // Password path after another auto-lock.
        await cold.Coordinator.RequestLockAsync(cold.Session, DiaryLockReason.Auto);
        Assert.Equal(DiaryUnlockResult.Success, await cold.Session.UnlockAsync(DiaryPassword));

        // Drive the throttle past the free attempts; one-tap is not
        // a password guess and must not be throttled.
        await cold.Coordinator.RequestLockAsync(cold.Session, DiaryLockReason.Auto);
        for (var i = 0; i < UnlockThrottle.FreeAttempts + 1; i++)
        {
            Assert.Equal(
                DiaryUnlockResult.WrongPassword,
                await cold.Session.UnlockAsync("wrong horse battery staple"));
        }

        Assert.True(cold.Session.Throttle.CurrentDelay > TimeSpan.Zero);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await cold.Session.UnlockRememberedAsync());
        await AssertEntryReadableAsync(world, cold);
    }

    // §八.7 / §七 dual-lock four combinations. The PIN half is the
    // shipped AppLockPin record; the book half is the real gate.
    // The mobile shell defers the cold attempt until the PIN passes
    // (MobileMainViewModel), modelled here by attempting only after
    // PIN verification in the both-set case.
    [Fact]
    public async Task Item7_DualLock_FourCombinations()
    {
        // Neither: no encryption, no PIN -> straight in.
        var plainDirectory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(plainDirectory);
        var plainWorld = new World { DirectoryPath = plainDirectory };
        var plain = await ColdStartAsync(plainWorld);
        Assert.Equal(
            DiaryRememberedUnlockResult.NoEncryption,
            await plain.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.NoEncryption, plain.Gate.State);

        // PIN only: PIN gates entry, book itself needs no password.
        var pinHash = AppLockPin.CreateHash("1357");
        Assert.False(AppLockPin.Verify("0000", pinHash));
        Assert.True(AppLockPin.Verify("1357", pinHash));
        Assert.Equal(BookGateState.NoEncryption, plain.Gate.State);

        // Password + remembered, no PIN: cold start straight in.
        var (world, _) = await SetupEnabledAsync();
        var noPin = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await noPin.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.Unlocked, noPin.Gate.State);

        // Both: gate stays Unknown (blank) while the PIN is up; the
        // attempt runs only after the PIN passes, then straight in
        // with no diary password.
        var both = await ColdStartAsync(world);
        Assert.Equal(BookGateState.Unknown, both.Gate.State);
        Assert.True(both.Gate.IsColdRememberedAttemptPending);
        Assert.False(both.Session.IsUnlocked);
        Assert.True(AppLockPin.Verify("1357", pinHash));
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await both.Gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(BookGateState.Unlocked, both.Gate.State);
        await AssertEntryReadableAsync(world, both);
    }

    // §八.8 (code-review half): no remembered-unlock state exists in
    // the settings key space, so nothing can enter a future sync
    // whitelist from there; the wrapped key lives only in the
    // custody state file.
    [Fact]
    public void Item8_NoRememberedUnlockSettingKey()
    {
        var keys = typeof(SettingKeys)
            .GetFields(System.Reflection.BindingFlags.Public
                | System.Reflection.BindingFlags.Static)
            .Select(field => field.Name)
            .ToList();
        Assert.DoesNotContain(keys, name =>
            name.Contains("Remember", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Custody", StringComparison.OrdinalIgnoreCase));
    }

    // §八.9 sandbox counterpart: a transient failure (BFU / device
    // locked class) keeps the wrapped key and switch, raises no
    // invalidation notice, and the next cold start auto-enters.
    [Fact]
    public async Task Item9_TransientFailure_KeepsEverything_NextColdStartAuto()
    {
        var (world, _) = await SetupEnabledAsync();
        var cold = await ColdStartAsync(world);
        cold.Custody.ForcedUnwrapOutcome = DiaryKeyUnwrapOutcome.PlatformFailure;
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.True(File.Exists(world.StatePath));
        Assert.True(File.Exists(world.KeyPath));
        Assert.True((await cold.Session.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(cold.Session.RememberedUnlockInvalidatedNoticePending);

        var next = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await next.Gate.TryColdStartRememberedUnlockAsync());
        await AssertEntryReadableAsync(world, next);
    }

    // §八.10 (vault half): remembered diary unlock never unlocks
    // the password vault; a fresh vault session still demands the
    // master password.
    [Fact]
    public async Task Item10_VaultStillNeedsMasterPassword_AfterRememberedUnlock()
    {
        var (world, _) = await SetupEnabledAsync();
        var vaultRepository = new SqlitePasswordVaultRepository(
            new StorageOptions(Path.Combine(world.DirectoryPath, "vault.db")));
        var vault = new VaultSession(vaultRepository);
        await vault.InitializeAsync();
        await vault.CreateVaultAsync("vault master password");
        Assert.True(vault.IsUnlocked);

        var cold = await ColdStartAsync(world);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await cold.Gate.TryColdStartRememberedUnlockAsync());
        Assert.True(cold.Session.IsUnlocked);

        var freshVault = new VaultSession(new SqlitePasswordVaultRepository(
            new StorageOptions(Path.Combine(world.DirectoryPath, "vault.db"))));
        await freshVault.InitializeAsync();
        Assert.True(freshVault.HasVault);
        Assert.False(freshVault.IsUnlocked);
        Assert.Equal(
            VaultUnlockResult.WrongPassword,
            await freshVault.UnlockAsync(DiaryPassword));
        Assert.Equal(
            VaultUnlockResult.Success,
            await freshVault.UnlockAsync("vault master password"));
    }
}
