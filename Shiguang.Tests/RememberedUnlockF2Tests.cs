using System.Security.Cryptography;
using System.Xml.Linq;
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
/// Remembered unlock F2 (plan §2.4/§四/§五, reviews M2/M5/M6/M8):
/// switch UI + frozen disclosure + Windows DPAPI custody + full
/// backup exclusion. Management/wizard flows run on a real session
/// over a fake custody subclassing the production base (only the
/// platform wrap hooks are faked); DPAPI runs through the internal
/// seam with an entropy-bound fake protect/unprotect, so the
/// envelope, entropy binding and M1 classification under test are
/// the shipped code — the genuine DPAPI call is Windows-device
/// verification (F3).
/// </summary>
public sealed class RememberedUnlockF2Tests
{
    private const string DiaryPassword = "correct horse battery staple";
    private const string WrongPassword = "wrong horse battery staple";
    private const string NewPassword = "new correct horse battery";

    private const string FrozenDisclosure =
        "开启后，冷启动将自动进入日记本，不再要求输入日记口令，闲置或切到后台也不会自动锁定；手动上锁后须输一次口令。手机丢失且锁屏被打开时，日记内容可被直接查看；"
        + "加密仍可防止日记文件或同步数据被单独拷走后读取。忘记口令仍将永久无法打开已加密日记。须保持手机锁屏。";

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

        public bool Supported { get; set; } = true;

        public bool SecureLockScreen { get; set; } = true;

        public bool SoftwareKey { get; set; }

        public int DeleteKeyCount { get; private set; }

        public override bool IsSupported => Supported;

        protected override bool HasSecureLockScreen() => SecureLockScreen;

        protected override Task<(DiaryKeyWrapOutcome, byte[]?, DiaryKeyCustodySecurityLevel, string?)> WrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> diaryKey, bool allowStrongBox, CancellationToken cancellationToken)
        {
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

        protected override Task<(DiaryKeyUnwrapOutcome, byte[]?, string?)> UnwrapKeyAsync(
            Guid bookId, int keyVersion, ReadOnlyMemory<byte> wrapped, CancellationToken cancellationToken)
        {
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
                return Task.FromResult((DiaryKeyUnwrapOutcome.Unwrapped, (byte[]?)plaintext, (string?)null));
            }
            catch (CryptographicException ex)
            {
                CryptographicOperations.ZeroMemory(plaintext);
                return Task.FromResult(
                    (DiaryKeyUnwrapOutcome.PlatformFailure, (byte[]?)null, (string?)ex.GetType().FullName));
            }
        }

        protected override Task DeletePlatformKeyAsync(CancellationToken cancellationToken)
        {
            DeleteKeyCount++;
            return Task.CompletedTask;
        }
    }

    private sealed record Fixture(
        string DirectoryPath,
        string StateFilePath,
        SqliteDiaryRepository Repository,
        FakeCustody Custody,
        DiaryEncryptionSession Session,
        DiaryEncryptionService Service,
        DiaryEncryptionViewModel Management,
        Guid BookId);

    private static async Task<Fixture> CreateFixtureAsync(bool setupPassword = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var options = new StorageOptions(Path.Combine(directory, "diary.db"));
        var repository = new SqliteDiaryRepository(options);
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
        var service = new DiaryEncryptionService(
            session,
            repository,
            repository,
            repository,
            new DiaryBulkEncryptionJob(session, repository),
            new DiarySearchIndexRebuildJob(session, repository));
        var management = new DiaryEncryptionViewModel(
            session, service, lockCoordinator: coordinator, repository: repository);
        await session.InitializeAsync();
        var book = await repository.GetDefaultBookAsync();
        var fixture = new Fixture(
            directory, stateFile, repository, custody, session, service, management, book.Id);
        if (setupPassword)
        {
            await session.SetupAsync(DiaryPassword, FastParameters());
            await management.PrepareAsync();
        }

        return fixture;
    }

    private static DiaryEncryptionSession FreshSession(Fixture fixture) => new(
        fixture.Repository,
        fixture.Custody,
        async cancellationToken =>
            (await fixture.Repository.GetDefaultBookAsync(cancellationToken)).Id);

    private static BookSetupWizardViewModel CreateWizard(Fixture fixture) => new(
        fixture.Repository,
        new SqliteSettingsService(
            new StorageOptions(Path.Combine(fixture.DirectoryPath, "diary.db"))),
        fixture.Session,
        fixture.Service);

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for " + description);
            }

            await Task.Delay(50);
        }
    }

    // ---- Defaults (E1) ----------------------------------------------

    [Fact]
    public async Task Defaults_WizardChecked_ManagementSetupUnchecked()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var wizard = CreateWizard(fixture);
        Assert.True(wizard.RememberUnlock);
        Assert.False(fixture.Management.SetupRememberUnlock);
        Assert.Equal(
            RememberUnlockDefaults.DefaultCheckedForNewBook, wizard.RememberUnlock);
        Assert.Equal(
            RememberUnlockDefaults.DefaultEnabledForExistingUser,
            fixture.Management.SetupRememberUnlock);
    }

    // ---- Switch flow -------------------------------------------------

    [Fact]
    public async Task SwitchOn_OpensConfirm_StaysOffUntilPasswordVerified()
    {
        var fixture = await CreateFixtureAsync();
        var management = fixture.Management;
        Assert.True(management.ShowRememberedUnlockSection);
        Assert.False(management.RememberedUnlockEnabled);
        Assert.Equal("记住解锁已关闭：每次冷启动须输口令。", management.RememberedUnlockStatusText);

        // Flipping the switch only opens the confirmation dialog.
        management.RememberedUnlockEnabled = true;
        Assert.True(management.ConfirmingRememberedEnable);
        Assert.False(management.RememberedUnlockEnabled);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.Equal(FrozenDisclosure, management.RememberedDisclosureText);

        // Wrong password: nothing generated, failure throttled,
        // dialog stays open with the reason.
        management.RememberedEnablePassword = WrongPassword;
        Assert.Equal(
            EnableRememberedUnlockResult.WrongPassword,
            await management.ConfirmEnableRememberedUnlockCoreAsync());
        Assert.True(management.ConfirmingRememberedEnable);
        Assert.True(management.HasRememberedEnableError);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.Equal(1, fixture.Session.Throttle.ConsecutiveFailures);
        Assert.False(management.RememberedUnlockEnabled);

        // Correct password: wrapped key generated, switch on,
        // frozen status line resident.
        management.RememberedEnablePassword = DiaryPassword;
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await management.ConfirmEnableRememberedUnlockCoreAsync());
        Assert.False(management.ConfirmingRememberedEnable);
        Assert.True(management.RememberedUnlockEnabled);
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.Equal(
            "记住解锁已开启：冷启动自动进入，闲置/后台不自动锁定。手动上锁后须输一次口令。",
            management.RememberedUnlockStatusText);
    }

    [Fact]
    public async Task SwitchOff_NoPassword_DeletesWrappedKeyAndPlatformKey()
    {
        var fixture = await CreateFixtureAsync();
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await fixture.Session.EnableRememberedUnlockAsync(DiaryPassword));
        await fixture.Management.RefreshRememberedUnlockStateAsync();
        Assert.True(fixture.Management.RememberedUnlockEnabled);
        var deletesBefore = fixture.Custody.DeleteKeyCount;
        string? toast = null;
        fixture.Management.ToastRequested += message => toast = message;

        fixture.Management.RememberedUnlockEnabled = false;
        await WaitUntilAsync(
            () => !File.Exists(fixture.StateFilePath), "the wrapped key to be deleted");
        await WaitUntilAsync(() => toast is not null, "the disabled toast");
        Assert.False((await fixture.Session.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.True(fixture.Custody.DeleteKeyCount > deletesBefore);
        Assert.Contains("已关闭", toast);
    }

    [Fact]
    public async Task Enable_NoSecureLockScreen_ExplicitError_NothingGenerated()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.SecureLockScreen = false;
        var management = fixture.Management;
        management.RememberedUnlockEnabled = true;
        management.RememberedEnablePassword = DiaryPassword;
        Assert.Equal(
            EnableRememberedUnlockResult.NoSecureLockScreen,
            await management.ConfirmEnableRememberedUnlockCoreAsync());
        Assert.Contains("安全锁屏", management.RememberedEnableError);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.False(management.RememberedUnlockEnabled);
    }

    [Fact]
    public async Task Enable_SoftwareKey_ExplicitError_NothingGenerated()
    {
        var fixture = await CreateFixtureAsync();
        fixture.Custody.SoftwareKey = true;
        var management = fixture.Management;
        management.RememberedUnlockEnabled = true;
        management.RememberedEnablePassword = DiaryPassword;
        Assert.Equal(
            EnableRememberedUnlockResult.SoftwareKeyRefused,
            await management.ConfirmEnableRememberedUnlockCoreAsync());
        Assert.Contains("软件级", management.RememberedEnableError);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.False(management.RememberedUnlockEnabled);
    }

    // ---- M8 reachability ---------------------------------------------

    [Fact]
    public async Task Disable_WhileLocked_Refused()
    {
        var fixture = await CreateFixtureAsync();
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await fixture.Session.EnableRememberedUnlockAsync(DiaryPassword));
        await fixture.Management.RefreshRememberedUnlockStateAsync();
        fixture.Session.Lock();
        Assert.False(fixture.Management.ShowRememberedUnlockSection);

        await fixture.Management.DisableRememberedUnlockCoreAsync();
        Assert.True((await fixture.Session.GetRememberedUnlockStateAsync()).IsEnabled);
        Assert.True(File.Exists(fixture.StateFilePath));
        Assert.True(fixture.Session.HasEncryption);
    }

    [Fact]
    public void Management_NoCloseEncryptionEntry()
    {
        // Mandatory book password (2026-12-13 ruling): closing
        // encryption would reopen the plaintext path, so neither the
        // command nor the service method exists anymore.
        Assert.Null(typeof(DiaryEncryptionViewModel).GetProperty("CloseEncryptionCommand"));
        Assert.Null(typeof(IDiaryEncryptionService).GetMethod("CloseEncryptionAsync"));
    }

    [Fact]
    public async Task ChangePassword_RememberedStillValid_NoteDisclosesNoRevocation()
    {
        var fixture = await CreateFixtureAsync();
        Assert.Equal(
            EnableRememberedUnlockResult.Enabled,
            await fixture.Session.EnableRememberedUnlockAsync(DiaryPassword));
        await fixture.Management.RefreshRememberedUnlockStateAsync();
        Assert.Contains("不会撤销", fixture.Management.RememberedChangePasswordNoteText);

        var management = fixture.Management;
        management.OpenChangePasswordCommand.Execute(null);
        management.ChangeCurrentPassword = DiaryPassword;
        management.ChangeNewPassword = NewPassword;
        management.ChangeNewPasswordConfirm = NewPassword;
        management.ChangePasswordCommand.Execute(null);
        await WaitUntilAsync(
            () => management.Page == DiaryEncryptionPage.Status, "the password change");
        Assert.True(management.RememberedUnlockEnabled);

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    [Fact]
    public async Task UnsupportedPlatform_HidesSwitchAndCheckboxes()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        fixture.Custody.Supported = false;
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        await fixture.Management.PrepareAsync();
        Assert.False(fixture.Management.ShowRememberedUnlockSection);

        fixture.Management.SetupPassword = DiaryPassword;
        Assert.False(fixture.Management.ShowSetupRememberUnlock);

        var wizard = CreateWizard(fixture);
        wizard.Password = DiaryPassword;
        Assert.False(wizard.ShowRememberUnlockOption);
    }

    // ---- Management setup form ----------------------------------------

    [Fact]
    public async Task SetupForm_Ticked_GeneratesWrappedKeyAtSetup()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var management = fixture.Management;
        await management.PrepareAsync();
        Assert.Equal(DiaryEncryptionPage.Setup, management.Page);
        Assert.False(management.ShowSetupRememberUnlock);

        management.SetupPassword = DiaryPassword;
        management.SetupPasswordConfirm = DiaryPassword;
        Assert.True(management.ShowSetupRememberUnlock);
        Assert.False(management.SetupRememberUnlock);
        management.SetupRememberUnlock = true;
        management.ForgetAcknowledged = true;
        management.SetupCommand.Execute(null);
        await WaitUntilAsync(
            () => management.Page == DiaryEncryptionPage.Status, "setup to finish");
        await WaitUntilAsync(
            () => management.RememberedUnlockEnabled, "remembered unlock to enable");
        Assert.True(File.Exists(fixture.StateFilePath));

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    [Fact]
    public async Task SetupForm_DefaultUnchecked_NoWrappedKey()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var management = fixture.Management;
        await management.PrepareAsync();
        management.SetupPassword = DiaryPassword;
        management.SetupPasswordConfirm = DiaryPassword;
        management.ForgetAcknowledged = true;
        management.SetupCommand.Execute(null);
        await WaitUntilAsync(
            () => management.Page == DiaryEncryptionPage.Status, "setup to finish");
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.False(management.RememberedUnlockEnabled);
    }

    [Fact]
    public async Task SetupForm_EnableFails_DegradesWithNotice_NoRollback()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        fixture.Custody.SecureLockScreen = false;
        var management = fixture.Management;
        await management.PrepareAsync();
        management.SetupPassword = DiaryPassword;
        management.SetupPasswordConfirm = DiaryPassword;
        management.SetupRememberUnlock = true;
        management.ForgetAcknowledged = true;
        management.SetupCommand.Execute(null);
        await WaitUntilAsync(
            () => management.Page == DiaryEncryptionPage.Status, "setup to finish");
        Assert.True(fixture.Session.HasEncryption);
        Assert.True(fixture.Session.IsUnlocked);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.Contains("未能开启", management.ErrorMessage);
        Assert.Contains("安全锁屏", management.ErrorMessage);
    }

    // ---- Wizard ---------------------------------------------------------

    [Fact]
    public async Task Wizard_NewBookDefaultChecked_GeneratesWrappedKey()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var wizard = CreateWizard(fixture);
        Assert.True(await wizard.TryOpenAsync());
        Assert.True(wizard.RememberUnlock);
        // Mandatory password: the option is resident from the start.
        Assert.True(wizard.ShowRememberUnlockOption);

        wizard.Password = DiaryPassword;
        wizard.PasswordConfirm = DiaryPassword;
        Assert.True(wizard.ShowRememberUnlockOption);
        Assert.Equal(FrozenDisclosure, wizard.RememberedDisclosureText);
        wizard.ForgetAcknowledged = true;
        wizard.CreateBookCommand.Execute(null);
        await WaitUntilAsync(() => !wizard.IsOpen, "the wizard to complete");
        Assert.True(File.Exists(fixture.StateFilePath));

        var fresh = FreshSession(fixture);
        await fresh.InitializeAsync();
        Assert.Equal(
            DiaryRememberedUnlockResult.Success,
            await fresh.UnlockRememberedAsync());
    }

    [Fact]
    public async Task Wizard_Unchecked_NoWrappedKey_OptionStaysResident()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var wizard = CreateWizard(fixture);
        Assert.True(await wizard.TryOpenAsync());

        wizard.Password = DiaryPassword;
        Assert.True(wizard.ShowRememberUnlockOption);
        wizard.Password = string.Empty;
        // Mandatory password: clearing blocks creation, the option
        // itself stays resident.
        Assert.True(wizard.ShowRememberUnlockOption);
        Assert.False(wizard.CanCreate);

        wizard.Password = DiaryPassword;
        wizard.PasswordConfirm = DiaryPassword;
        wizard.RememberUnlock = false;
        wizard.ForgetAcknowledged = true;
        wizard.CreateBookCommand.Execute(null);
        await WaitUntilAsync(() => !wizard.IsOpen, "the wizard to complete");
        Assert.True(fixture.Session.HasEncryption);
        Assert.False(File.Exists(fixture.StateFilePath));
    }

    [Fact]
    public async Task Wizard_EnableFails_NoticeInToast_NoRollback()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        fixture.Custody.SecureLockScreen = false;
        var wizard = CreateWizard(fixture);
        Assert.True(await wizard.TryOpenAsync());
        string? toast = null;
        wizard.ToastRequested += message => toast = message;
        wizard.Password = DiaryPassword;
        wizard.PasswordConfirm = DiaryPassword;
        wizard.ForgetAcknowledged = true;
        wizard.CreateBookCommand.Execute(null);
        await WaitUntilAsync(() => !wizard.IsOpen, "the wizard to complete");
        Assert.True(fixture.Session.HasEncryption);
        Assert.False(File.Exists(fixture.StateFilePath));
        Assert.NotNull(toast);
        Assert.Contains("未能开启", toast);
        Assert.Contains("安全锁屏", toast);
    }

    // ---- Disclosure copy ------------------------------------------------

    [Fact]
    public async Task Disclosure_WindowsVariant_SeparateDpapiSentence()
    {
        var fixture = await CreateFixtureAsync();
        var management = fixture.Management;
        management.UseWindowsDpapiDisclosure = true;
        Assert.DoesNotContain("手机", management.RememberedDisclosureText);
        Assert.Contains("忘记口令仍将永久无法打开", management.RememberedDisclosureText);
        Assert.True(management.ShowRememberedDpapiDisclosure);
        Assert.Contains("DPAPI", management.RememberedDpapiDisclosureText);
        Assert.Contains("当前用户", management.RememberedDpapiDisclosureText);
        Assert.Contains("弱于 Android", management.RememberedDpapiDisclosureText);
        Assert.Contains("锁屏不会阻止", management.RememberedDpapiDisclosureText);

        management.UseWindowsDpapiDisclosure = false;
        Assert.Equal(FrozenDisclosure, management.RememberedDisclosureText);
        Assert.False(management.ShowRememberedDpapiDisclosure);
    }

    [Fact]
    public void DisclosureKeys_FrozenZh_PresentInAllLanguages()
    {
        var directory = Path.Combine(
            FindRepoRoot(), "Shiguang.App", "Localization", "Resources");
        var zh = ReadResx(Path.Combine(directory, "AppTranslations.zh-CN.resx"));
        var neutral = ReadResx(Path.Combine(directory, "AppTranslations.resx"));
        var en = ReadResx(Path.Combine(directory, "AppTranslations.en-US.resx"));

        Assert.Equal(FrozenDisclosure, zh["Book.Remembered.Disclosure"]);
        Assert.Equal(
            "记住解锁已开启：冷启动自动进入，闲置/后台不自动锁定。手动上锁后须输一次口令。",
            zh["Book.Remembered.StatusOn"]);
        Assert.Equal(
            "已记住解锁，点按进入。使用口令解锁 ›",
            zh["Book.Login.RememberedHint"]);
        Assert.Contains("不会撤销", zh["Book.Remembered.ChangePasswordNote"]);
        Assert.Contains("DPAPI", zh["Book.Remembered.DpapiDisclosure"]);

        foreach (var key in zh.Keys.Where(k => k.StartsWith("Book.Remembered.", StringComparison.Ordinal)))
        {
            Assert.True(neutral.ContainsKey(key), key);
            Assert.True(en.ContainsKey(key), key);
            Assert.False(string.IsNullOrWhiteSpace(en[key]), key);
        }
    }

    // ---- Windows DPAPI custody ------------------------------------------

    private sealed class FakeDpapi
    {
        public List<byte[]> Entropies { get; } = [];

        public Exception? ProtectFailure { get; set; }

        public Exception? UnprotectFailure { get; set; }

        public byte[] Protect(byte[] plaintext, byte[] entropy)
        {
            Entropies.Add((byte[])entropy.Clone());
            if (ProtectFailure is not null)
            {
                throw ProtectFailure;
            }

            return Transform(plaintext, entropy);
        }

        public byte[] Unprotect(byte[] protectedData, byte[] entropy)
        {
            Entropies.Add((byte[])entropy.Clone());
            if (UnprotectFailure is not null)
            {
                throw UnprotectFailure;
            }

            return Transform(protectedData, entropy);
        }

        // Entropy-bound like DPAPI: the wrong entropy unwraps to the
        // wrong key, which the AES-GCM tag then refuses.
        private static byte[] Transform(byte[] data, byte[] entropy)
        {
            var mask = SHA256.HashData(entropy);
            var result = new byte[data.Length];
            for (var i = 0; i < data.Length; i++)
            {
                result[i] = (byte)(data[i] ^ mask[i % mask.Length]);
            }

            return result;
        }
    }

    private static (WindowsDiaryKeyCustodyService Service, string State, string Key, FakeDpapi Dpapi)
        CreateWindowsCustody(bool isWindows = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var state = Path.Combine(directory, WindowsDiaryKeyCustodyService.StateFileName);
        var key = Path.Combine(directory, WindowsDiaryKeyCustodyService.KeyFileName);
        var dpapi = new FakeDpapi();
        var service = new WindowsDiaryKeyCustodyService(
            state, key, isWindows, dpapi.Protect, dpapi.Unprotect);
        return (service, state, key, dpapi);
    }

    [Fact]
    public async Task WindowsCustody_RoundTrip_EntropyBindsDomainBookAndKeyVersion()
    {
        var (service, state, key, dpapi) = CreateWindowsCustody();
        var bookId = Guid.NewGuid();
        var diaryKey = RandomNumberGenerator.GetBytes(32);

        Assert.Equal(
            DiaryKeyCustodyStoreResult.Stored,
            await service.StoreAsync(bookId, keyVersion: 1, diaryKey));
        Assert.True(File.Exists(state));
        Assert.True(File.Exists(key));
        Assert.Equal(8 + RememberedDiaryKeyFormat.WrappedSizeBytes, new FileInfo(state).Length);
        var snapshot = await service.GetStateAsync();
        Assert.True(snapshot.IsEnabled);
        Assert.Equal(DiaryKeyCustodySecurityLevel.DpapiCurrentUser, snapshot.SecurityLevel);
        Assert.Equal(
            RememberedDiaryKeyFormat.BuildAad(bookId, 1), dpapi.Entropies[0]);

        var retrieved = await service.TryRetrieveAsync(bookId, keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.Retrieved, retrieved.Outcome);
        Assert.Equal(diaryKey, retrieved.DiaryKey);
        Assert.Equal(
            RememberedDiaryKeyFormat.BuildAad(bookId, 1), dpapi.Entropies[1]);

        // Wrong book id: entropy mismatch / GCM tag refusal is a
        // platform failure (H1) — retained, and the right book
        // still retrieves afterwards.
        var wrongBook = await service.TryRetrieveAsync(Guid.NewGuid(), keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.TransientFailure, wrongBook.Outcome);
        Assert.True(File.Exists(state));
        Assert.True(File.Exists(key));
        Assert.Equal(
            DiaryKeyCustodyRetrieveOutcome.Retrieved,
            (await service.TryRetrieveAsync(bookId, keyVersion: 1)).Outcome);
    }

    [Fact]
    public async Task WindowsCustody_DpapiRefusal_Transient_RetainsBothFiles()
    {
        // H1: DPAPI CryptographicException is retained like every
        // platform failure (copied-blob self-heal is H2's job).
        var (service, state, key, dpapi) = CreateWindowsCustody();
        var bookId = Guid.NewGuid();
        var diaryKey = RandomNumberGenerator.GetBytes(32);
        await service.StoreAsync(bookId, 1, diaryKey);
        dpapi.UnprotectFailure = new CryptographicException("wrong user");
        var result = await service.TryRetrieveAsync(bookId, 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.TransientFailure, result.Outcome);
        Assert.True(File.Exists(state));
        Assert.True(File.Exists(key));
        Assert.True((await service.GetStateAsync()).IsEnabled);

        dpapi.UnprotectFailure = null;
        var retry = await service.TryRetrieveAsync(bookId, 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.Retrieved, retry.Outcome);
        Assert.Equal(diaryKey, retry.DiaryKey);
    }

    [Fact]
    public async Task WindowsCustody_EnvironmentFailure_Transient_KeepsEverything()
    {
        var (service, state, key, dpapi) = CreateWindowsCustody();
        var bookId = Guid.NewGuid();
        var diaryKey = RandomNumberGenerator.GetBytes(32);
        await service.StoreAsync(bookId, 1, diaryKey);
        dpapi.UnprotectFailure = new PlatformNotSupportedException("no DPAPI here");
        var result = await service.TryRetrieveAsync(bookId, 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.TransientFailure, result.Outcome);
        Assert.True(File.Exists(state));
        Assert.True(File.Exists(key));
        Assert.True((await service.GetStateAsync()).IsEnabled);

        dpapi.UnprotectFailure = null;
        var retry = await service.TryRetrieveAsync(bookId, 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.Retrieved, retry.Outcome);
        Assert.Equal(diaryKey, retry.DiaryKey);

        // H1: no platform exception classifies as permanent; the
        // classification helper is gone with the old M1 split.
    }

    [Fact]
    public async Task WindowsCustody_MissingOrCorruptKeyFile_Transient_RetainsState()
    {
        // H1: alias-missing equivalent — retained, switch stays on.
        var (service, state, key, _) = CreateWindowsCustody();
        var bookId = Guid.NewGuid();
        await service.StoreAsync(bookId, 1, RandomNumberGenerator.GetBytes(32));
        File.Delete(key);
        Assert.Equal(
            DiaryKeyCustodyRetrieveOutcome.TransientFailure,
            (await service.TryRetrieveAsync(bookId, 1)).Outcome);
        Assert.True(File.Exists(state));
        Assert.True((await service.GetStateAsync()).IsEnabled);

        await service.StoreAsync(bookId, 1, RandomNumberGenerator.GetBytes(32));
        await File.WriteAllBytesAsync(key, []);
        Assert.Equal(
            DiaryKeyCustodyRetrieveOutcome.TransientFailure,
            (await service.TryRetrieveAsync(bookId, 1)).Outcome);
        Assert.True(File.Exists(state));
        Assert.True((await service.GetStateAsync()).IsEnabled);
    }

    [Fact]
    public async Task WindowsCustody_ProtectFailure_Transient_NothingPersisted()
    {
        var (service, state, key, dpapi) = CreateWindowsCustody();
        dpapi.ProtectFailure = new CryptographicException("DPAPI unavailable");
        Assert.Equal(
            DiaryKeyCustodyStoreResult.TransientFailure,
            await service.StoreAsync(Guid.NewGuid(), 1, RandomNumberGenerator.GetBytes(32)));
        Assert.False(File.Exists(state));
        Assert.False(File.Exists(key));
    }

    [Fact]
    public async Task WindowsCustody_ClearDeletesBothFiles_NonWindowsUnsupported()
    {
        var (service, state, key, _) = CreateWindowsCustody();
        await service.StoreAsync(Guid.NewGuid(), 1, RandomNumberGenerator.GetBytes(32));
        Assert.True(await service.ClearAsync());
        Assert.False(File.Exists(state));
        Assert.False(File.Exists(key));

        var (unsupported, _, _, _) = CreateWindowsCustody(isWindows: false);
        Assert.False(unsupported.IsSupported);
        Assert.Equal(
            DiaryKeyCustodyStoreResult.Unsupported,
            await unsupported.StoreAsync(Guid.NewGuid(), 1, RandomNumberGenerator.GetBytes(32)));
        Assert.Equal(
            DiaryKeyCustodyState.Unsupported, await unsupported.GetStateAsync());
    }

    // ---- Backup exclusion (M6) ------------------------------------------

    private static readonly string[] AllBackupDomains =
    [
        "root", "file", "database", "sharedpref", "external",
        "device-root", "device-file", "device-database", "device-sharedpref",
    ];

    [Fact]
    public void Manifest_ExplicitFullBackupExclusion_PermissionsUnchanged()
    {
        var manifestPath = Path.Combine(
            FindRepoRoot(), "Shiguang.Android", "Properties", "AndroidManifest.xml");
        var document = XDocument.Load(manifestPath);
        XNamespace android = "http://schemas.android.com/apk/res/android";
        var application = document.Root!.Element("application")!;
        Assert.Equal("false", application.Attribute(android + "allowBackup")?.Value);
        Assert.Equal(
            "@xml/data_extraction_rules",
            application.Attribute(android + "dataExtractionRules")?.Value);
        Assert.Equal(
            "@xml/backup_rules",
            application.Attribute(android + "fullBackupContent")?.Value);

        var permissions = document.Root.Elements("uses-permission")
            .Select(e => e.Attribute(android + "name")?.Value)
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => name!)
            .ToArray();
        Assert.Equal(
            [
                "android.permission.INTERNET",
                "android.permission.POST_NOTIFICATIONS",
                "android.permission.RECEIVE_BOOT_COMPLETED",
                "android.permission.USE_BIOMETRIC",
            ],
            permissions);
    }

    [Fact]
    public void BackupRules_ExcludeEveryDomain_CloudTransferAndLegacy()
    {
        var xmlDirectory = Path.Combine(
            FindRepoRoot(), "Shiguang.Android", "Resources", "xml");

        var extraction = XDocument.Load(Path.Combine(xmlDirectory, "data_extraction_rules.xml"));
        Assert.Equal("data-extraction-rules", extraction.Root!.Name.LocalName);
        foreach (var face in new[] { "cloud-backup", "device-transfer" })
        {
            var section = extraction.Root.Element(face);
            Assert.NotNull(section);
            AssertFullExclusion(section!);
        }

        var legacy = XDocument.Load(Path.Combine(xmlDirectory, "backup_rules.xml"));
        Assert.Equal("full-backup-content", legacy.Root!.Name.LocalName);
        AssertFullExclusion(legacy.Root);
    }

    private static void AssertFullExclusion(XElement section)
    {
        Assert.Empty(section.Elements("include"));
        var excludes = section.Elements("exclude").ToList();
        Assert.Equal(
            AllBackupDomains.OrderBy(d => d, StringComparer.Ordinal),
            excludes.Select(e => e.Attribute("domain")?.Value)
                .OrderBy(d => d, StringComparer.Ordinal));
        Assert.All(excludes, e => Assert.Equal(".", e.Attribute("path")?.Value));
    }

    // ---- Production DI topology ------------------------------------------

    [Fact]
    public void ProductionDi_ManagementAndWizardSingletons_CustodyMatchesPlatform()
    {
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        var management = provider.GetRequiredService<DiaryEncryptionViewModel>();
        Assert.Same(management, provider.GetRequiredService<DiaryEncryptionViewModel>());
        var wizard = provider.GetRequiredService<BookSetupWizardViewModel>();
        Assert.Same(wizard, provider.GetRequiredService<BookSetupWizardViewModel>());
        var custody = provider.GetRequiredService<IDiaryKeyCustodyService>();
        Assert.Equal(OperatingSystem.IsWindows(), custody.IsSupported);
        Assert.Equal(OperatingSystem.IsWindows(), management.UseWindowsDpapiDisclosure);
        Assert.Equal(OperatingSystem.IsWindows(), wizard.UseWindowsDpapiDisclosure);
        if (!OperatingSystem.IsWindows())
        {
            // macOS/Linux/iOS shape: no switch, no checkbox.
            Assert.False(management.ShowRememberedUnlockSection);
            wizard.Password = DiaryPassword;
            Assert.False(wizard.ShowRememberUnlockOption);
        }
    }

    // ---- View presentation ------------------------------------------------

    [HostedFact]
    public void ManagementView_SwitchRowStatusLineAndConfirmPanel_Render()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            IsUnlocked = true,
            Password = DiaryPassword,
            RememberedSupported = true,
            RememberedState = DiaryKeyCustodyState.Disabled,
        };
        var management = new DiaryEncryptionViewModel(
            session, new StubDiaryEncryptionService(session))
        {
            Page = DiaryEncryptionPage.Status,
        };
        management.RefreshRememberedUnlockStateAsync().GetAwaiter().GetResult();
        RunSync(() =>
        {
            var view = new DiaryEncryptionView { DataContext = management };
            var window = new Window { Content = view, Width = 440, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var toggle = view.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            Assert.True(toggle.IsEffectivelyVisible);
            Assert.False(toggle.IsChecked);
            Assert.Contains("记住解锁", VisibleTexts(view));
            Assert.Contains(
                "记住解锁已关闭：每次冷启动须输口令。", VisibleTexts(view));

            // Flipping the switch opens the confirmation panel with
            // the frozen disclosure; the switch itself stays off.
            toggle.IsChecked = true;
            PumpDispatcher(200);
            Assert.True(management.ConfirmingRememberedEnable);
            Assert.False(management.RememberedUnlockEnabled);
            Assert.Contains(FrozenDisclosure, VisibleTexts(view));
            Assert.Contains("重新输入日记口令", VisibleTexts(view));

            management.RememberedEnablePassword = DiaryPassword;
            var enable = view.GetVisualDescendants().OfType<Button>()
                .First(b => ReferenceEquals(b.Command, management.ConfirmRememberedEnableCommand));
            enable.Command!.Execute(null);
            PumpUntil(() => management.RememberedUnlockEnabled, "remembered unlock to enable");
            PumpDispatcher(200);
            Assert.True(toggle.IsChecked);
            Assert.Contains(
                "记住解锁已开启：冷启动自动进入，闲置/后台不自动锁定。手动上锁后须输一次口令。",
                VisibleTexts(view));
            Assert.Contains(
                "改口令不会撤销已记住解锁的设备；如需撤销，请关闭记住解锁。",
                VisibleTexts(view));
            window.Close();
        });
    }

    [HostedFact]
    public void ManagementView_Unsupported_NoSwitchRow()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            IsUnlocked = true,
            RememberedSupported = false,
        };
        var management = new DiaryEncryptionViewModel(
            session, new StubDiaryEncryptionService(session))
        {
            Page = DiaryEncryptionPage.Status,
        };
        RunSync(() =>
        {
            var view = new DiaryEncryptionView { DataContext = management };
            var window = new Window { Content = view, Width = 440, Height = 900 };
            window.Show();
            PumpDispatcher(300);
            var toggle = view.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            Assert.False(toggle.IsEffectivelyVisible);
            Assert.DoesNotContain("记住解锁", VisibleTexts(view));
            window.Close();
        });
    }

    [HostedFact]
    public void ManagementView_NoCloseEncryptionButton()
    {
        var session = new StubDiaryEncryptionSession
        {
            HasEncryption = true,
            IsUnlocked = true,
            RememberedSupported = true,
            RememberedState = DiaryKeyCustodyState.Disabled,
        };
        var management = new DiaryEncryptionViewModel(
            session, new StubDiaryEncryptionService(session))
        {
            Page = DiaryEncryptionPage.Status,
        };
        RunSync(() =>
        {
            var view = new DiaryEncryptionView { DataContext = management };
            var window = new Window { Content = view, Width = 440, Height = 900 };
            window.Show();
            PumpDispatcher(300);
            Assert.DoesNotContain("关闭加密", VisibleTexts(view));
            Assert.DoesNotContain(
                view.GetVisualDescendants().OfType<Button>(),
                b => (b.Content as string)?.Contains("关闭加密") == true);
            window.Close();
        });
    }

    [HostedFact]
    public async Task WizardView_CheckboxCheckedByDefault_DisclosureResident()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var wizard = CreateWizard(fixture);
        Assert.True(await wizard.TryOpenAsync());
        RunSync(() =>
        {
            var view = new BookSetupWizardView { DataContext = wizard };
            var window = new Window { Content = view, Width = 440, Height = 900 };
            window.Show();
            PumpDispatcher(300);
            // Choice first (2026-12-19), then the create form.
            wizard.ChooseCreateCommand.Execute(null);
            PumpDispatcher(200);

            var rememberBox = view.GetVisualDescendants().OfType<CheckBox>()
                .First(c => (c.Content as string)?.Contains("记住解锁") == true);
            // Mandatory password: resident and checked from the start.
            Assert.True(rememberBox.IsEffectivelyVisible);
            Assert.True(rememberBox.IsChecked);
            Assert.Contains(FrozenDisclosure, VisibleTexts(view));

            wizard.Password = DiaryPassword;
            PumpDispatcher(200);
            Assert.True(rememberBox.IsEffectivelyVisible);
            Assert.True(rememberBox.IsChecked);

            wizard.Password = string.Empty;
            PumpDispatcher(200);
            Assert.True(rememberBox.IsEffectivelyVisible);
            window.Close();
        });
    }

    [HostedFact]
    public async Task ManagementView_SetupForm_CheckboxUncheckedByDefault()
    {
        var fixture = await CreateFixtureAsync(setupPassword: false);
        var management = fixture.Management;
        await management.PrepareAsync();
        RunSync(() =>
        {
            var view = new DiaryEncryptionView { DataContext = management };
            var window = new Window { Content = view, Width = 440, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var rememberBox = view.GetVisualDescendants().OfType<CheckBox>()
                .First(c => (c.Content as string)?.Contains("记住解锁") == true);
            Assert.False(rememberBox.IsEffectivelyVisible);

            management.SetupPassword = DiaryPassword;
            PumpDispatcher(200);
            Assert.True(rememberBox.IsEffectivelyVisible);
            Assert.False(rememberBox.IsChecked);
            Assert.Contains(FrozenDisclosure, VisibleTexts(view));
            window.Close();
        });
    }

    // ---- Helpers -----------------------------------------------------------

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    private static Dictionary<string, string> ReadResx(string path) =>
        XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(
                e => e.Attribute("name")!.Value,
                e => e.Element("value")?.Value ?? string.Empty);

    private static void RunSync(Action action) =>
        HostedSession.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();

    private static void PumpDispatcher(int milliseconds)
    {
        var frame = new DispatcherFrame();
        DispatcherTimer.RunOnce(() => frame.Continue = false, TimeSpan.FromMilliseconds(milliseconds));
        Dispatcher.UIThread.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Timed out waiting for " + description);
            }

            PumpDispatcher(50);
        }
    }

    private static List<string> VisibleTexts(Control root) =>
        root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible)
            .Select(text => text.Text ?? string.Empty)
            .ToList();
}
