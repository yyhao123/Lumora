using FuX.Core.Aot.Localization;
using Shiguang.App.ViewModels;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Profile, lock, vault, and About strings follow the process language.
/// This collection does not run beside other tests, because switching
/// language is process-wide.
/// </summary>
[Collection(LocalizationCollection.Name)]
public sealed class ProfileAboutLocalizationTests : IDisposable
{
    public ProfileAboutLocalizationTests()
    {
        LocalizationTestHost.ReleaseUiObservers();
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    public void Dispose()
    {
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    [Fact]
    public async Task ProfileCompanion_AndAboutFaq_FollowTheLanguage()
    {
        var repository = new FakeDiaryRepository();
        var today = DateOnly.FromDateTime(DateTime.Now);
        repository.Entries.Add(new Shiguang.Core.Entities.DiaryEntry
        {
            Title = "today",
            Content = "content",
            DiaryDate = today,
        });
        var profile = new MobileProfileViewModel(
            repository,
            new FakeTagRepository(),
            new FakeSettingsService(),
            new FakeExportFileService());
        var about = new AboutViewModel(
            new FakeVersion(),
            new FakeLinks(),
            new FakeClipboard());
        try
        {
            await profile.RefreshAsync();
            Assert.Equal("本地记录 · 已陪伴 1 天", profile.CompanionText);
            Assert.Equal("1 天", profile.StreakText);
            Assert.Equal("保险库的主密码忘了怎么办？", about.FaqItems[0].Question);
            Assert.Contains("无法找回", about.FaqItems[0].Answer);
            Assert.Equal(9, about.FaqItems.Count);
            Assert.Equal(6, about.PrivacyParagraphs.Count);
            Assert.StartsWith("本地优先", about.PrivacyParagraphs[0]);

            LocalizationService.Instance.SetLanguage(LanguageType.en);

            Assert.Equal("On this device · 1 days together", profile.CompanionText);
            Assert.Equal("1 days", profile.StreakText);
            Assert.Equal("What if I forget the vault master password?", about.FaqItems[0].Question);
            Assert.Contains("cannot be recovered", about.FaqItems[0].Answer);
            Assert.StartsWith("Local first", about.PrivacyParagraphs[0]);
            Assert.Equal("About Shiguang", LocalizationService.Instance.GetString("Settings.About"));
        }
        finally
        {
            profile.Dispose();
            about.Dispose();
        }
    }

    [Fact]
    public void LockStatus_AndVaultStrength_FollowTheLanguage()
    {
        var appLock = new AppLockViewModel(new FakeSettingsService(), new FakeBiometricUnlockService());
        var vault = new VaultViewModel(
            new IdleVaultSession(),
            new StubVaultRepository(),
            new FakeClipboard());
        try
        {
            Assert.Equal("应用锁未开启", appLock.StatusMessage);
            Assert.Equal("强度：未输入", vault.CreatePasswordStrengthText);

            LocalizationService.Instance.SetLanguage(LanguageType.en);

            Assert.Equal("App lock is off", appLock.StatusMessage);
            Assert.Equal("Strength: Not entered", vault.CreatePasswordStrengthText);
            vault.CreatePassword = "abc";
            Assert.Equal("Strength: Very weak", vault.CreatePasswordStrengthText);
        }
        finally
        {
            appLock.Dispose();
            vault.Dispose();
        }
    }

    private sealed class FakeVersion : IAppVersionService
    {
        public string DisplayVersion => "1.0.0.0";
    }

    private sealed class FakeLinks : IExternalLinkService
    {
        public Task<bool> OpenUrlAsync(string url, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<bool> ComposeEmailAsync(string to, string subject, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class FakeClipboard : ISecureClipboardService
    {
        public Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task CopyTextAsync(string text, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IdleVaultSession : IVaultSession
    {
        public bool HasVault => false;

        public bool IsUnlocked => false;

        public UnlockThrottle Throttle { get; } = new();

        public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

        public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

        public DateTimeOffset? LastActivityAt => null;

        public event EventHandler? StateChanged;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default) =>
            Task.FromResult(VaultUnlockResult.NoVault);

        public TimeSpan UnlockWaitRemaining(DateTimeOffset now) => TimeSpan.Zero;

        public Task<bool> ChangeMasterPasswordAsync(string currentMasterPassword, string newMasterPassword, CancellationToken cancellationToken = default) =>
            Task.FromResult(false);

        public void Lock() => StateChanged?.Invoke(this, EventArgs.Empty);

        public void Touch(DateTimeOffset? now = null)
        {
        }

        public bool CheckAutoLock(DateTimeOffset now) => false;

        public void NotifyBackgrounded(DateTimeOffset now)
        {
        }

        public bool CheckForegrounded(DateTimeOffset now) => false;

        public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

        public byte[] DecryptPayload(ReadOnlySpan<byte> blob) => blob.ToArray();
    }

    private sealed class FakeExportFileService : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("unused");
    }
}
