using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Infrastructure.Platform;

namespace Shiguang.Tests;

/// <summary>
/// Remembered unlock F1 (plan §2.1–§2.3/§三/§七, reviews M1–M5/M7/M8):
/// custody foundation + session/gate wiring. The fake custody below
/// subclasses the production base class, so the state file, atomic
/// replace, failure classification and serialization under test are
/// the shipped code; only the platform wrap/unwrap hooks are faked
/// with a managed AES-GCM key standing in for the Keystore key.
/// </summary>
public sealed class RememberedUnlockF1Tests
{
    private const string DiaryPassword = "correct horse battery staple";
    private const string WrongPassword = "wrong horse battery staple";

    private static readonly HeadlessUnitTestSession HostedSession =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    // ---- Fake custody over the production base ---------------------

    private sealed class FakeCustody : DiaryKeyCustodyServiceBase
    {
        private readonly byte[] _wrapKey = RandomNumberGenerator.GetBytes(32);

        public FakeCustody(string stateFilePath) : base(stateFilePath)
        {
        }

        public bool SecureLockScreen { get; set; } = true;

        public bool SoftwareKey { get; set; }

        public DiaryKeyUnwrapOutcome? ForcedUnwrapOutcome { get; set; }

        public TaskCompletionSource? UnwrapGate { get; set; }

        public bool FailPersist { get; set; }

        public int WrapCount { get; private set; }

        public int UnwrapCount { get; private set; }

        public int DeleteKeyCount { get; private set; }

        public Guid LastBookId { get; private set; }

        public override bool IsSupported => true;

        protected override bool HasSecureLockScreen() => SecureLockScreen;

        protected override Task<(DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)> WrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey, bool allowStrongBox, CancellationToken cancellationToken)
        {
            WrapCount++;
            LastBookId = bookId;
            if (SoftwareKey)
            {
                DeleteKeyCount++;
                return Task.FromResult((
                    DiaryKeyWrapOutcome.SoftwareKeyRefused,
                    (byte[]?)null,
                    DiaryKeyCustodySecurityLevel.Software,
                    (string?)null));
            }

            var iv = RandomNumberGenerator.GetBytes(RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = new byte[diaryKey.Length];
            var tag = new byte[RememberedDiaryKeyFormat.TagSizeBytes];
            using var aes = new AesGcm(_wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
            aes.Encrypt(
                iv, diaryKey.Span, ciphertext, tag,
                RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
            var wrapped = new byte[RememberedDiaryKeyFormat.WrappedSizeBytes];
            wrapped[0] = RememberedDiaryKeyFormat.FormatVersion;
            iv.CopyTo(wrapped, 1);
            ciphertext.CopyTo(wrapped, 1 + iv.Length);
            tag.CopyTo(wrapped, 1 + iv.Length + ciphertext.Length);
            return Task.FromResult((
                DiaryKeyWrapOutcome.Wrapped,
                (byte[]?)wrapped,
                DiaryKeyCustodySecurityLevel.TrustedEnvironment,
                (string?)null));
        }

        protected override async Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
        {
            UnwrapCount++;
            LastBookId = bookId;
            if (UnwrapGate is { } gate)
            {
                await gate.Task;
            }

            if (ForcedUnwrapOutcome is { } forced)
            {
                return (forced, null, "FakePlatformFailure");
            }

            var iv = wrapped.Slice(1, RememberedDiaryKeyFormat.IvSizeBytes);
            var ciphertext = wrapped.Slice(
                1 + RememberedDiaryKeyFormat.IvSizeBytes,
                RememberedDiaryKeyFormat.DiaryKeySizeBytes);
            var tag = wrapped.Slice(1 + RememberedDiaryKeyFormat.IvSizeBytes
                + RememberedDiaryKeyFormat.DiaryKeySizeBytes);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(_wrapKey, RememberedDiaryKeyFormat.TagSizeBytes);
                aes.Decrypt(
                    iv.Span, ciphertext.Span, tag.Span, plaintext,
                    RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion));
                return (DiaryKeyUnwrapOutcome.Unwrapped, plaintext, null);
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                // H1: tag failure is a platform failure, retained.
                return (DiaryKeyUnwrapOutcome.PlatformFailure, null, ex.GetType().FullName);
            }
        }

        protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
        {
            DeleteKeyCount++;
            return Task.CompletedTask;
        }

        protected override Task PersistStateAsync(PersistedState state, CancellationToken cancellationToken)
        {
            if (FailPersist)
            {
                throw new IOException("simulated persistence failure");
            }

            return base.PersistStateAsync(state, cancellationToken);
        }
    }

    private sealed record Fixture(
        string DirectoryPath,
        string StateFilePath,
        SqliteDiaryRepository Repository,
        FakeCustody Custody,
        DiaryEncryptionSession Session,
        DiaryLockCoordinator Coordinator,
        Guid BookId);

    private static async Task<Fixture> CreateFixtureAsync(bool setupAndEnable = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var repository = new SqliteDiaryRepository(
            new StorageOptions(Path.Combine(directory, "diary.db")));
        var stateFile = Path.Combine(directory, "custody.bin");
        var custody = new FakeCustody(stateFile);
        var session = new DiaryEncryptionSession(
            repository,
            custody,
            async cancellationToken =>
                (await repository.GetDefaultBookAsync(cancellationToken)).Id);
        repository.EncryptionSession = session;
        var coordinator = new DiaryLockCoordinator();
        repository.LockCoordinator = coordinator;
        await session.InitializeAsync();
        var book = await repository.GetDefaultBookAsync();
        var fixture = new Fixture(directory, stateFile, repository, custody, session, coordinator, book.Id);
        if (setupAndEnable)
        {
            await session.SetupAsync(DiaryPassword, FastParameters());
            Assert.Equal(
                EnableRememberedUnlockResult.Enabled,
                await session.EnableRememberedUnlockAsync());
        }

        return fixture;
    }

    /// <summary>A fresh session over the same store+custody: the cold-start shape.</summary>
    private static DiaryEncryptionSession FreshSession(Fixture fixture) => new(
        fixture.Repository,
        fixture.Custody,
        async cancellationToken =>
            (await fixture.Repository.GetDefaultBookAsync(cancellationToken)).Id);

    // ---- M5 format / AAD -------------------------------------------

    [Fact]
    public void Format_WrappedSizeIs61_AndAadBindsDomainVersionRealBookAndKeyVersion()
    {
        Assert.Equal(61, RememberedDiaryKeyFormat.WrappedSizeBytes);
        var bookId = Guid.NewGuid();
        var aad = RememberedDiaryKeyFormat.BuildAad(bookId, keyVersion: 1);
        var domain = Encoding.UTF8.GetBytes("shiguang.diary.remembered.v1");
        Assert.Equal(domain, aad[..domain.Length]);
        Assert.Equal(RememberedDiaryKeyFormat.FormatVersion, aad[domain.Length]);
        Assert.Equal(bookId.ToByteArray(), aad[(domain.Length + 1)..(domain.Length + 17)]);
        Assert.Equal(1, BinaryPrimitives.ReadInt32BigEndian(aad.AsSpan(domain.Length + 17)));
        Assert.Throws<ArgumentException>(() => RememberedDiaryKeyFormat.BuildAad(Guid.Empty, 1));
        Assert.False(RememberedDiaryKeyFormat.IsWellFormed(new byte[60]));
        Assert.False(RememberedDiaryKeyFormat.IsWellFormed(new byte[62]));
        var wellFormed = new byte[61];
        wellFormed[0] = RememberedDiaryKeyFormat.FormatVersion;
        Assert.True(RememberedDiaryKeyFormat.IsWellFormed(wellFormed));
        wellFormed[0] = 99;
        Assert.False(RememberedDiaryKeyFormat.IsWellFormed(wellFormed));
    }

    [Fact]
    public async Task Store_PersistsSingleAtomicStateFile_WithRecordedSecurityLevel()
    {
        var fixture = await CreateFixtureAsync();
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.False(File.Exists(fixture.StateFilePath + ".tmp"));
        Assert.Equal(8 + 61, new FileInfo(fixture.StateFilePath).Length);
        var state = await fixture.Session.GetRememberedUnlockStateAsync();
        Assert.True(state.IsEnabled);
        Assert.False(state.IsSuspended);
        Assert.Equal(DiaryKeyCustodySecurityLevel.TrustedEnvironment, state.SecurityLevel);
        Assert.Equal(fixture.BookId, fixture.Custody.LastBookId);
        Assert.NotEqual(Guid.Empty, fixture.Custody.LastBookId);
    }

    [Fact]
    public async Task Retrieve_WrongBookIdAad_IsTransient_AndRetains()
    {
        // H1: a tag/AAD failure is a platform failure, never proof
        // of permanence — custody is retained for retry/self-heal.
        var fixture = await CreateFixtureAsync();
        var result = await fixture.Custody.TryRetrieveAsync(Guid.NewGuid(), keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.TransientFailure, result.Outcome);
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True((await fixture.Custody.GetStateAsync()).IsEnabled);
        var retry = await fixture.Custody.TryRetrieveAsync(fixture.BookId, keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.Retrieved, retry.Outcome);
    }

    // ---- Cold start / one-tap happy path ---------------------------

    [Fact]
    public async Task ColdStart_RememberedUnlock_EntersWithoutPassword_OncePerProcess()
    {
        var fixture = await CreateFixtureAsync();
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.False(fresh.IsUnlocked);

        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(fresh.IsUnlocked);
        Assert.Equal(0, fresh.Throttle.ConsecutiveFailures);

        fresh.Lock();
        var unwraps = fixture.Custody.UnwrapCount;
        Assert.Equal(
            DiaryRememberedUnlockResult.AlreadyAttempted,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.Equal(unwraps, fixture.Custody.UnwrapCount);
        Assert.False(fresh.IsUnlocked);

        // One-tap remains available after the cold attempt.
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
        Assert.True(fresh.IsUnlocked);
    }

    [Fact]
    public async Task RememberedUnlock_DoesNotTouchThrottle_EitherDirection()
    {
        var fixture = await CreateFixtureAsync();
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(DiaryUnlockResult.WrongPassword, await fresh.UnlockAsync(WrongPassword));
        Assert.Equal(1, fresh.Throttle.ConsecutiveFailures);

        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
        Assert.Equal(1, fresh.Throttle.ConsecutiveFailures);
    }

    // ---- M1 failure classification ---------------------------------

    [Fact]
    public async Task TransientFailure_KeepsWrappedKeyAndSwitch_NoNotice()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.ForcedUnwrapOutcome = DiaryKeyUnwrapOutcome.PlatformFailure;
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();

        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.False(fresh.IsUnlocked);
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(fresh.RememberedUnlockInvalidatedNoticePending);

        // Next cold start retries and succeeds.
        fixture.Custody.ForcedUnwrapOutcome = null;
        var next = FreshSession(fixture);
        await next.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await next.TryColdStartRememberedUnlockAsync());
    }

    [Fact]
    public async Task PlatformFailure_Retains_AndPasswordUnlockSelfHeals()
    {
        // H1/H2 (the 1.0.25 device bug shape): a platform unwrap
        // failure retains custody and the switch, shows no expiry
        // notice, and the following password entry rebuilds it.
        var fixture = await CreateFixtureAsync();
        fixture.Custody.ForcedUnwrapOutcome = DiaryKeyUnwrapOutcome.PlatformFailure;
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();

        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.False(fresh.RememberedUnlockInvalidatedNoticePending);
        Assert.True(fresh.RememberedUnlockTemporarilyUnavailable);

        fixture.Custody.ForcedUnwrapOutcome = null;
        var wraps = fixture.Custody.WrapCount;
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.True(fixture.Custody.WrapCount > wraps); // self-heal re-store
        Assert.False(fresh.RememberedUnlockTemporarilyUnavailable);
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsEnabled);

        fresh.Lock();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    [Fact]
    public async Task CorruptStateFile_FailsClosed_AndRetrievalClearsAsPermanent()
    {
        var fixture = await CreateFixtureAsync();
        await File.WriteAllBytesAsync(fixture.StateFilePath, [1, 2, 3]);
        var state = await fixture.Custody.GetStateAsync();
        Assert.True(state.IsCorrupt);
        Assert.False(state.CanAttemptUnlock);

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.PermanentlyInvalidated,
            await fresh.UnlockRememberedAsync());
        Assert.False(fresh.IsUnlocked);
        Assert.False(File.Exists(fixture.StateFilePath));
    }

    [Fact]
    public async Task TamperedWrappedBlob_TagFailure_IsTransient_ThenSelfHeals()
    {
        // H1: even a genuinely tampered blob only produces a tag
        // failure, which is not locally provable permanence; the
        // password entry self-heals custody (H2).
        var fixture = await CreateFixtureAsync();
        var bytes = await File.ReadAllBytesAsync(fixture.StateFilePath);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(fixture.StateFilePath, bytes);

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.UnlockRememberedAsync());
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.False(fresh.RememberedUnlockInvalidatedNoticePending);

        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        fresh.Lock();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    [Fact]
    public async Task VerificationBlobMismatch_OldWrappedKey_ClearsAsPermanent()
    {
        // Enable against book A, then close + re-setup (new Diary
        // Key) while resurrecting the old state file: tag verifies,
        // verification blob must refuse and clear.
        var fixture = await CreateFixtureAsync();
        var oldState = await File.ReadAllBytesAsync(fixture.StateFilePath);
        await fixture.Repository.DeleteMetaAsync();
        await fixture.Session.ReloadMetaAsync();
        Assert.False(File.Exists(fixture.StateFilePath));

        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        await File.WriteAllBytesAsync(fixture.StateFilePath, oldState);
        fixture.Session.Lock();

        Assert.Equal(
            DiaryRememberedUnlockResult.PermanentlyInvalidated,
            await fixture.Session.UnlockRememberedAsync());
        Assert.False(fixture.Session.IsUnlocked);
        Assert.False(File.Exists(fixture.StateFilePath));
    }

    // ---- M2 secure lock screen -------------------------------------

    [Fact]
    public async Task Enable_WithoutSecureLockScreen_Refused()
    {
        var fixture = await CreateFixtureAsync(setupAndEnable: false);
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        fixture.Custody.SecureLockScreen = false;
        Assert.Equal(
            EnableRememberedUnlockResult.NoSecureLockScreen,
            await fixture.Session.EnableRememberedUnlockAsync());
        Assert.False(File.Exists(fixture.StateFilePath));
    }

    [Fact]
    public async Task Enable_SoftwareLevelKey_RefusedAndDeleted()
    {
        var fixture = await CreateFixtureAsync(setupAndEnable: false);
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        fixture.Custody.SoftwareKey = true;
        Assert.Equal(
            EnableRememberedUnlockResult.SoftwareKeyRefused,
            await fixture.Session.EnableRememberedUnlockAsync());
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.True(fixture.Custody.DeleteKeyCount > 0);
    }

    [Fact]
    public async Task LockScreenRemoved_SuspendsUntilRestoredAndPasswordEntered()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.SecureLockScreen = false;
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();

        Assert.Equal(
            DiaryRememberedUnlockResult.NoSecureLockScreen,
            await fresh.TryColdStartRememberedUnlockAsync());
        var state = await fresh.GetRememberedUnlockStateAsync();
        Assert.True(state.IsEnabled);
        Assert.True(state.IsSuspended);
        Assert.False(fresh.RememberedUnlockInvalidatedNoticePending);

        // Password entry while the lock screen is still missing does
        // not lift the suspension.
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsSuspended);
        fresh.Lock();

        // Restored lock screen + one password entry lifts it.
        fixture.Custody.SecureLockScreen = true;
        Assert.Equal(
            DiaryRememberedUnlockResult.Suspended,
            await fresh.UnlockRememberedAsync());
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.False((await fresh.GetRememberedUnlockStateAsync()).IsSuspended);
        fresh.Lock();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    // ---- M3 manual suspension --------------------------------------

    [Fact]
    public async Task ManualLock_SuspendsPersistently_PasswordUnlockRestores()
    {
        var fixture = await CreateFixtureAsync();
        var outcome = await fixture.Coordinator.RequestLockAsync(
            fixture.Session, DiaryLockReason.Manual);
        Assert.Equal(DiaryLockOutcome.Locked, outcome);
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Suspended,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.Equal(DiaryUnlockResult.Success, await fresh.UnlockAsync(DiaryPassword));
        Assert.False((await fresh.GetRememberedUnlockStateAsync()).IsSuspended);
        fresh.Lock();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    [Fact]
    public async Task AutoLock_NeverSuspends_OneTapStillWorks()
    {
        var fixture = await CreateFixtureAsync();
        var outcome = await fixture.Coordinator.RequestLockAsync(
            fixture.Session, DiaryLockReason.Auto);
        Assert.Equal(DiaryLockOutcome.Locked, outcome);
        Assert.False((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fixture.Session.UnlockRememberedAsync());
    }

    [Fact]
    public async Task ManualLock_AlreadyLocked_StillSuspends()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Session.Lock();
        var outcome = await fixture.Coordinator.RequestLockAsync(
            fixture.Session, DiaryLockReason.Manual);
        Assert.Equal(DiaryLockOutcome.AlreadyLocked, outcome);
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);
    }

    [Fact]
    public async Task ManualLock_DeferredForDirtyEditor_SuspendsImmediately_AndRetryKeepsReason()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Coordinator.IsDirtyProvider = () => true;
        var outcome = await fixture.Coordinator.RequestLockAsync(
            fixture.Session, DiaryLockReason.Manual);
        Assert.Equal(DiaryLockOutcome.DeferredForUnsavedContent, outcome);
        Assert.True(fixture.Session.IsUnlocked);
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);
        Assert.Equal(DiaryLockReason.Manual, fixture.Coordinator.DeferredLockReason);

        fixture.Coordinator.IsDirtyProvider = () => false;
        var retry = await fixture.Coordinator.RequestLockAsync(
            fixture.Session, fixture.Coordinator.DeferredLockReason);
        Assert.Equal(DiaryLockOutcome.Locked, retry);
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);
    }

    [Fact]
    public async Task ManualLock_SuspensionPersistFailure_DegradesToClear()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.FailPersist = true;
        var outcome = await fixture.Coordinator.RequestLockAsync(
            fixture.Session, DiaryLockReason.Manual);
        Assert.Equal(DiaryLockOutcome.Locked, outcome);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.True(fixture.Custody.DeleteKeyCount > 0);
    }

    [Fact]
    public async Task ChangePassword_DoesNotLiftSuspension_AndWrappedKeyStaysValid()
    {
        var fixture = await CreateFixtureAsync();
        // Deferred manual lock: session still unlocked, suspension
        // already persisted — the one state where a password change
        // could wrongly lift it.
        fixture.Coordinator.IsDirtyProvider = () => true;
        Assert.Equal(
            DiaryLockOutcome.DeferredForUnsavedContent,
            await fixture.Coordinator.RequestLockAsync(fixture.Session, DiaryLockReason.Manual));
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);

        Assert.True(await fixture.Session.ChangePasswordAsync(
            DiaryPassword, "a brand new diary password", FastParameters()));
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);

        fixture.Coordinator.IsDirtyProvider = () => false;
        Assert.Equal(
            DiaryLockOutcome.Locked,
            await fixture.Coordinator.RequestLockAsync(
                fixture.Session, fixture.Coordinator.DeferredLockReason));
        Assert.Equal(
            DiaryRememberedUnlockResult.Suspended,
            await fixture.Session.UnlockRememberedAsync());

        // New password lifts the suspension; the wrapped key (same
        // Diary Key) then works again without re-enabling.
        Assert.Equal(
            DiaryUnlockResult.Success,
            await fixture.Session.UnlockAsync("a brand new diary password"));
        Assert.False((await fixture.Session.GetRememberedUnlockStateAsync()).IsSuspended);
        fixture.Session.Lock();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fixture.Session.UnlockRememberedAsync());
    }

    // ---- M4 races / timeout ----------------------------------------

    [Fact]
    public async Task LateUnwrap_AfterManualLock_IsDiscarded()
    {
        var fixture = await CreateFixtureAsync();
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        var gate = new TaskCompletionSource();
        fixture.Custody.UnwrapGate = gate;

        var attempt = fresh.UnlockRememberedAsync();
        await Task.Delay(50);
        var outcome = await fixture.Coordinator.RequestLockAsync(fresh, DiaryLockReason.Manual);
        Assert.Equal(DiaryLockOutcome.AlreadyLocked, outcome);
        gate.SetResult();

        Assert.Equal(DiaryRememberedUnlockResult.Discarded, await attempt);
        Assert.False(fresh.IsUnlocked);
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsSuspended);
    }

    [Fact]
    public async Task LateUnwrap_AfterDisable_IsDiscarded_AndCustodyCleared()
    {
        var fixture = await CreateFixtureAsync();
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        var gate = new TaskCompletionSource();
        fixture.Custody.UnwrapGate = gate;

        var attempt = fresh.UnlockRememberedAsync();
        await Task.Delay(50);
        var disable = fresh.DisableRememberedUnlockAsync();
        gate.SetResult();

        Assert.Equal(DiaryRememberedUnlockResult.Discarded, await attempt);
        await disable;
        Assert.False(fresh.IsUnlocked);
        Assert.False(File.Exists(fixture.StateFilePath));
    }

    [Fact]
    public async Task AttemptTimeout_IsTransient_AndLateResultDiscarded()
    {
        var fixture = await CreateFixtureAsync();
        var fresh = FreshSession(fixture);
        fresh.RememberedUnlockTimeout = TimeSpan.FromMilliseconds(100);
        await fresh.InitializeAsync();
        var gate = new TaskCompletionSource();
        fixture.Custody.UnwrapGate = gate;

        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await fresh.UnlockRememberedAsync());
        Assert.False(fresh.IsUnlocked);
        Assert.True(File.Exists(fixture.StateFilePath));

        gate.SetResult();
        await Task.Delay(200);
        Assert.False(fresh.IsUnlocked);
        Assert.True((await fresh.GetRememberedUnlockStateAsync()).IsEnabled);
    }

    // ---- M7 VerifyPassword -----------------------------------------

    [Fact]
    public async Task VerifyPassword_ComparesSessionKey_WithoutDisturbingSession()
    {
        var fixture = await CreateFixtureAsync(setupAndEnable: false);
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        var activity = fixture.Session.LastActivityAt;

        Assert.False(fixture.Session.VerifyPassword(WrongPassword));
        Assert.Equal(1, fixture.Session.Throttle.ConsecutiveFailures);
        Assert.True(fixture.Session.IsUnlocked);
        Assert.Equal(activity, fixture.Session.LastActivityAt);

        Assert.True(fixture.Session.VerifyPassword(DiaryPassword));
        Assert.Equal(0, fixture.Session.Throttle.ConsecutiveFailures);
        Assert.True(fixture.Session.IsUnlocked);
        Assert.Equal(activity, fixture.Session.LastActivityAt);

        fixture.Session.Lock();
        Assert.False(fixture.Session.VerifyPassword(DiaryPassword));
    }

    [Fact]
    public async Task Enable_DirectFromUnlocked_NoSecondPassword_LockedRefused()
    {
        var fixture = await CreateFixtureAsync(setupAndEnable: false);
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        // Already unlocked: enabling wraps the current Diary Key
        // directly, no password re-entry, no throttle touched.
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await fixture.Session.EnableRememberedUnlockAsync());
        Assert.Equal(0, fixture.Session.Throttle.ConsecutiveFailures);
        Assert.True(File.Exists(fixture.StateFilePath));

        await fixture.Session.DisableRememberedUnlockAsync();
        fixture.Session.Lock();
        Assert.Equal(
            EnableRememberedUnlockResult.NotUnlocked,
            await fixture.Session.EnableRememberedUnlockAsync());
        Assert.False(File.Exists(fixture.StateFilePath));
    }

    // ---- M8 orphan / close -----------------------------------------

    [Fact]
    public async Task NoMeta_ColdStartClearsOrphan_AndNeverAttempts()
    {
        var fixture = await CreateFixtureAsync();
        await fixture.Repository.DeleteMetaAsync();
        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.False(File.Exists(fixture.StateFilePath));
        var unwraps = fixture.Custody.UnwrapCount;
        Assert.Equal(
            DiaryRememberedUnlockResult.NoEncryption,
            await fresh.TryColdStartRememberedUnlockAsync());
        Assert.Equal(unwraps, fixture.Custody.UnwrapCount);
    }

    [Fact]
    public async Task ReloadMeta_MetaGone_ClearsCustody()
    {
        var fixture = await CreateFixtureAsync();
        await fixture.Repository.DeleteMetaAsync();
        await fixture.Session.ReloadMetaAsync();
        Assert.False(fixture.Session.HasEncryption);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.True(fixture.Custody.DeleteKeyCount > 0);
    }

    [Fact]
    public void Defaults_NewBookChecked_ExistingUserOff()
    {
        Assert.True(RememberUnlockDefaults.DefaultCheckedForNewBook);
        Assert.False(RememberUnlockDefaults.DefaultEnabledForExistingUser);
    }

    [Fact]
    public async Task UnsupportedCustody_EverythingReportsUnsupported()
    {
        var custody = new UnsupportedDiaryKeyCustodyService();
        Assert.False(custody.IsSupported);
        Assert.Equal(
            DiaryKeyCustodyRetrieveOutcome.Unsupported,
            (await custody.TryRetrieveAsync(Guid.NewGuid(), 1)).Outcome);
        Assert.True(await custody.SetSuspendedAsync(true));
        Assert.True(await custody.ClearAsync());
    }

    // ---- Book gate cold attempt ------------------------------------

    [Fact]
    public async Task BookGate_ColdAttemptPending_ReadsUnknown_ThenUnlocked()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            RememberedSupported = true,
            RememberedState = new DiaryKeyCustodyState(
                true, true, false, DiaryKeyCustodySecurityLevel.TrustedEnvironment, false),
            RememberedUnlockResult = DiaryRememberedUnlockResult.Success,
        };
        var gate = new BookGateCoordinator(session, new DiaryLockCoordinator());
        gate.MarkInitialized();
        Assert.True(gate.IsColdRememberedAttemptPending);
        Assert.Equal(BookGateState.Unknown, gate.State);

        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await gate.TryColdStartRememberedUnlockAsync());
        Assert.False(gate.IsColdRememberedAttemptPending);
        Assert.Equal(BookGateState.Unlocked, gate.State);

        Assert.Equal(
            DiaryRememberedUnlockResult.AlreadyAttempted,
            await gate.TryColdStartRememberedUnlockAsync());
        Assert.Equal(1, session.ColdStartRememberedAttempts);
    }

    [Fact]
    public void BookGate_UnsupportedCustody_NoColdPending_BehaviorUnchanged()
    {
        var session = new StubDiaryEncryptionSession { HasEncryption = true };
        var gate = new BookGateCoordinator(session, null);
        gate.MarkInitialized();
        Assert.False(gate.IsColdRememberedAttemptPending);
        Assert.Equal(BookGateState.Locked, gate.State);
    }

    // ---- Login page one-tap state ----------------------------------

    private static StubDiaryEncryptionSession RememberedStub(
        DiaryRememberedUnlockResult result = DiaryRememberedUnlockResult.Success) => new()
    {
        HasEncryption = true,
        RememberedSupported = true,
        RememberedState = new DiaryKeyCustodyState(
            true, true, false, DiaryKeyCustodySecurityLevel.TrustedEnvironment, false),
        RememberedUnlockResult = result,
    };

    [Fact]
    public async Task BookLogin_EnabledNotSuspended_OpensOneTap_SecondaryPassword()
    {
        var session = RememberedStub();
        var login = new BookLoginViewModel(session);
        await login.BeginRoundAsync();
        Assert.True(login.ShowRememberedUnlock);
        Assert.False(login.ShowPasswordForm);
        Assert.True(login.CanUnlockRemembered);
        Assert.False(login.ShowRememberedInvalidatedNotice);

        login.UsePasswordCommand.Execute(null);
        Assert.True(login.ShowPasswordForm);
        Assert.True(login.ShowRememberedReturn);
        login.UseRememberedCommand.Execute(null);
        Assert.True(login.ShowRememberedUnlock);

        var succeeded = false;
        login.UnlockSucceeded += () => succeeded = true;
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await login.UnlockRememberedCoreAsync());
        Assert.True(succeeded);
        Assert.True(session.IsUnlocked);
    }

    [Fact]
    public async Task BookLogin_Suspended_OpensPasswordForm()
    {
        var session = RememberedStub();
        session.RememberedState = session.RememberedState with { IsSuspended = true };
        var login = new BookLoginViewModel(session);
        await login.BeginRoundAsync();
        Assert.False(login.ShowRememberedUnlock);
        Assert.True(login.ShowPasswordForm);
    }

    [Fact]
    public async Task BookLogin_PermanentInvalidation_ShowsNoticeAndPasswordForm()
    {
        var session = RememberedStub(DiaryRememberedUnlockResult.PermanentlyInvalidated);
        var login = new BookLoginViewModel(session);
        await login.BeginRoundAsync();
        Assert.True(login.ShowRememberedUnlock);
        Assert.Equal(
            DiaryRememberedUnlockResult.PermanentlyInvalidated,
            await login.UnlockRememberedCoreAsync());
        Assert.True(login.ShowRememberedInvalidatedNotice);
        Assert.True(login.ShowPasswordForm);
        Assert.False(login.RememberedAvailable);
    }

    [Fact]
    public async Task BookLogin_TransientFailure_KeepsOneTap_NoNotice()
    {
        var session = RememberedStub(DiaryRememberedUnlockResult.TransientFailure);
        var login = new BookLoginViewModel(session);
        await login.BeginRoundAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.TransientFailure,
            await login.UnlockRememberedCoreAsync());
        Assert.True(login.ShowRememberedUnlock);
        Assert.True(login.HasError);
        Assert.False(login.ShowRememberedInvalidatedNotice);
    }

    [Fact]
    public async Task BookLogin_ColdInvalidationNotice_ShowsOnFirstRoundOnly()
    {
        var session = RememberedStub();
        session.RememberedUnlockInvalidatedNoticePending = true;
        session.RememberedState = DiaryKeyCustodyState.Disabled;
        var login = new BookLoginViewModel(session);
        await login.BeginRoundAsync();
        Assert.True(login.ShowRememberedInvalidatedNotice);
        Assert.True(login.ShowPasswordForm);

        var second = new BookLoginViewModel(session);
        await second.BeginRoundAsync();
        Assert.False(second.ShowRememberedInvalidatedNotice);
    }

    [HostedFact]
    public void BookLoginView_OneTapState_RendersPrimaryAndSecondary()
    {
        var session = RememberedStub();
        var login = new BookLoginViewModel(session) { BookName = "我的日记" };
        login.BeginRoundAsync().GetAwaiter().GetResult();
        RunSync(() =>
        {
            var view = new BookLoginView { DataContext = login };
            var window = new Window { Content = view, Width = 400, Height = 860 };
            window.Show();
            PumpDispatcher(300);

            var texts = VisibleTexts(view);
            Assert.Contains("已记住解锁，点按进入。使用口令解锁 ›", texts);
            var buttonTexts = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsEffectivelyVisible)
                .Select(button => button.Content as string ?? string.Empty)
                .ToList();
            Assert.Contains("一键解锁", buttonTexts);
            Assert.Contains("使用口令解锁", buttonTexts);
            var oneTap = view.GetVisualDescendants().OfType<Button>()
                .First(button => ReferenceEquals(button.Command, login.UnlockRememberedCommand));
            Assert.True(oneTap.IsEffectivelyVisible);
            Assert.True(oneTap.IsEnabled);
            var passwordBox = view.GetVisualDescendants().OfType<TextBox>().Single();
            Assert.False(passwordBox.IsEffectivelyVisible);

            login.UsePasswordCommand.Execute(null);
            PumpDispatcher(100);
            Assert.True(passwordBox.IsEffectivelyVisible);
            window.Close();
        });
    }

    // ---- Production DI topology ------------------------------------

    [Fact]
    public void ProductionDi_CustodyAndSessionAreSingletons_PlatformCustody()
    {
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        var custody = provider.GetRequiredService<IDiaryKeyCustodyService>();
        Assert.Same(custody, provider.GetRequiredService<IDiaryKeyCustodyService>());
        var session = provider.GetRequiredService<IDiaryEncryptionSession>();
        Assert.Same(session, provider.GetRequiredService<IDiaryEncryptionSession>());
        // F2: Windows desktop resolves the DPAPI custody; every
        // other non-Android platform (this Linux test host included)
        // keeps the unsupported default and offers no switch.
        Assert.Equal(OperatingSystem.IsWindows(), custody.IsSupported);
        Assert.Equal(OperatingSystem.IsWindows(), session.IsRememberedUnlockSupported);
        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<WindowsDiaryKeyCustodyService>(custody);
        }
        else
        {
            Assert.IsType<UnsupportedDiaryKeyCustodyService>(custody);
        }
        var login = provider.GetRequiredService<BookLoginViewModel>();
        Assert.Same(login, provider.GetRequiredService<BookLoginViewModel>());
    }

    // ---- Hosted helpers (mirroring BookVisualC3Tests) ---------------

    private static void RunSync(Action action) =>
        HostedSession.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();

    private static void PumpDispatcher(int milliseconds)
    {
        var frame = new DispatcherFrame();
        DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(milliseconds));
        Dispatcher.UIThread.PushFrame(frame);
    }

    private static List<string> VisibleTexts(Control root) =>
        root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible)
            .Select(text => text.Text ?? string.Empty)
            .ToList();
}
