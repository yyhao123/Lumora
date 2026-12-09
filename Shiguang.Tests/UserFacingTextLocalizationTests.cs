using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;

namespace Shiguang.Tests;

/// <summary>
/// View-model and core copy that reaches the user follows the process
/// language. Stored nicknames, moods, and book titles are not rewritten.
/// </summary>
[Collection(LocalizationCollection.Name)]
public sealed class UserFacingTextLocalizationTests : IDisposable
{
    public UserFacingTextLocalizationTests()
    {
        LocalizationTestHost.ReleaseUiObservers();
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    public void Dispose()
    {
        LocalizationService.Instance.SetLanguage(LanguageType.zh);
    }

    [Fact]
    public void SshFailure_AndReminder_AndImport_FollowTheLanguage()
    {
        var failure = new SshConnectException(
            SshFailureKind.Network,
            "timed out",
            [new SshAttemptRecord("password", SshFailureKind.Network, "SocketException", "timed out")],
            ["password", "publickey"],
            "SSH-2.0-OpenSSH_9.6");
        var digest = new OnThisDayDigest(TotalCount: 2, DistinctYears: 1, NewestYearsAgo: 3, NewestYearCount: 2);

        Assert.Contains("网络不可达", failure.Describe(), StringComparison.Ordinal);
        Assert.Contains("密码", failure.Describe(), StringComparison.Ordinal);
        Assert.Equal(
            "3 年前的今天，你写过 2 篇日记，回去看看吧。",
            ReminderPolicy.ComposeOnThisDayBody(digest));
        Assert.Equal("写作提醒", ReminderPolicy.WritingNotificationTitle());
        Assert.Contains("只支持", ReaderImportException.ForKey(ReaderUserText.Unsupported).Message, StringComparison.Ordinal);

        LocalizationService.Instance.SetLanguage(LanguageType.en);

        var english = failure.Describe();
        Assert.Contains("network is unreachable", english, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Password", english, StringComparison.Ordinal);
        Assert.DoesNotContain("网络不可达", english, StringComparison.Ordinal);
        Assert.Contains("3 years ago today", ReminderPolicy.ComposeOnThisDayBody(digest), StringComparison.Ordinal);
        Assert.Equal("Writing reminder", ReminderPolicy.WritingNotificationTitle());
        Assert.Contains("Only TXT and EPUB", ReaderImportException.ForKey(ReaderUserText.Unsupported).Message, StringComparison.Ordinal);
        Assert.Equal("On this day", ReminderPolicy.OnThisDayNotificationTitle());
    }

    [Fact]
    public void ExportLabels_AndMood_FollowTheLanguage_WithoutRewritingStoredMood()
    {
        var entry = new DiaryEntry
        {
            Title = string.Empty,
            DiaryDate = new DateOnly(2026, 4, 13),
            Mood = "平静",
            Content = "<p>正文</p>",
        };

        var chinese = EntryMarkdownExporter.Build(entry, ["英语"]);
        Assert.Contains("# 无标题", chinese, StringComparison.Ordinal);
        Assert.Contains("心情：平静", chinese, StringComparison.Ordinal);
        Assert.Contains("2026年4月13日", chinese, StringComparison.Ordinal);

        LocalizationService.Instance.SetLanguage(LanguageType.en);

        var english = EntryMarkdownExporter.Build(entry, ["英语"]);
        Assert.Contains("# Untitled", english, StringComparison.Ordinal);
        Assert.Contains("Mood: Calm", english, StringComparison.Ordinal);
        Assert.Contains("April 13, 2026", english, StringComparison.Ordinal);
        Assert.Equal("平静", entry.Mood);
    }

    [Fact]
    public async Task DefaultNickname_FollowsTheLanguage_AndACustomNicknameStaysStored()
    {
        var settings = new FakeSettingsService();
        var viewModel = new MobileProfileViewModel(
            new FakeDiaryRepository(),
            new FakeTagRepository(),
            settings,
            new MemoryExportFileService());
        await viewModel.RefreshAsync();

        Assert.Equal("我的时光", viewModel.Nickname);
        Assert.Equal(
            SettingKeys.DefaultProfileNickname,
            await settings.GetAsync(SettingKeys.ProfileNickname, SettingKeys.DefaultProfileNickname));

        LocalizationService.Instance.SetLanguage(LanguageType.en);

        Assert.Equal("My Shiguang", viewModel.Nickname);
        Assert.Equal(
            SettingKeys.DefaultProfileNickname,
            await settings.GetAsync(SettingKeys.ProfileNickname, SettingKeys.DefaultProfileNickname));

        viewModel.OpenEditNicknameCommand.Execute(null);
        viewModel.EditNicknameText = "Night Boat";
        await viewModel.SaveNicknameCommand.ExecuteAsync(null);

        LocalizationService.Instance.SetLanguage(LanguageType.zh);
        Assert.Equal("Night Boat", viewModel.Nickname);
        Assert.Equal("Night Boat", await settings.GetAsync(SettingKeys.ProfileNickname, string.Empty));
    }

    [Fact]
    public void LunarRow_IsShownOnlyInChinese()
    {
        Assert.True(MobileDiaryText.ShowLunar(LocalizationService.Instance));
        Assert.Contains("马年", LunarDateText.Format(new DateOnly(2026, 4, 13)), StringComparison.Ordinal);

        LocalizationService.Instance.SetLanguage(LanguageType.en);

        Assert.False(MobileDiaryText.ShowLunar(LocalizationService.Instance));
    }

    private sealed class MemoryExportFileService : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(fileName);
    }
}
