using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// The redesigned 我的 tab's view-model: header statistics computed from
/// the repository (totals, favorites, the forgiving streak rule),
/// companion-days text, nickname persistence, and the backup export.
/// </summary>
public sealed class MobileProfileViewModelTests
{
    [Fact]
    public async Task Refresh_ComputesTotalsFavoritesAndCompanionDays()
    {
        var repository = new FakeDiaryRepository();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var favorite = Entry("fav", today);
        favorite.IsFavorite = true;
        repository.Entries.Add(favorite);
        repository.Entries.Add(Entry("plain", today.AddDays(-40)));
        var deleted = Entry("deleted", today.AddDays(-90));
        deleted.DeletedAt = DateTimeOffset.UtcNow;
        repository.Entries.Add(deleted);
        var viewModel = CreateViewModel(repository);

        await viewModel.RefreshAsync();

        // The soft-deleted entry counts for nothing on the profile page.
        Assert.Equal(2, viewModel.TotalEntries);
        Assert.Equal(1, viewModel.FavoriteCount);
        Assert.Equal($"本地记录 · 已陪伴 41 天", viewModel.CompanionText);
    }

    [Fact]
    public async Task Refresh_WithNoEntries_ShowsPlainCompanionTextAndZeroStreak()
    {
        var viewModel = CreateViewModel(new FakeDiaryRepository());

        await viewModel.RefreshAsync();

        Assert.Equal(0, viewModel.TotalEntries);
        Assert.Equal(0, viewModel.CurrentStreak);
        Assert.Equal("本地记录", viewModel.CompanionText);
    }

    [Fact]
    public void Streak_AnchorsAtMostRecentRecordedDay_NotJustTodayOrYesterday()
    {
        var today = new DateOnly(2026, 6, 20);
        // Last entry was 5 days ago, ending a 4-day run: the forgiving
        // header rule still reports 4 (the statistics service's stricter
        // rule would report 0 here).
        var days = new HashSet<DateOnly>
        {
            new(2026, 6, 15), new(2026, 6, 14), new(2026, 6, 13), new(2026, 6, 12),
            new(2026, 6, 1)
        };

        Assert.Equal(4, MobileProfileViewModel.ComputeCurrentStreak(days, today));
    }

    [Fact]
    public void Streak_GapInsideRun_EndsTheCount()
    {
        var today = new DateOnly(2026, 6, 20);
        var days = new HashSet<DateOnly>
        {
            today, today.AddDays(-1), today.AddDays(-3), today.AddDays(-4)
        };

        Assert.Equal(2, MobileProfileViewModel.ComputeCurrentStreak(days, today));
    }

    [Fact]
    public void Streak_FutureDatesAreIgnored()
    {
        var today = new DateOnly(2026, 6, 20);
        var days = new HashSet<DateOnly> { today.AddDays(3), today.AddDays(2) };

        Assert.Equal(0, MobileProfileViewModel.ComputeCurrentStreak(days, today));
    }

    [Fact]
    public async Task Nickname_DefaultsToMyShiguang_AndSavePersists()
    {
        var settings = new FakeSettingsService();
        var viewModel = CreateViewModel(new FakeDiaryRepository(), settings);

        await viewModel.RefreshAsync();
        Assert.Equal("我的时光", viewModel.Nickname);

        viewModel.OpenEditNicknameCommand.Execute(null);
        Assert.True(viewModel.IsEditNicknamePage);
        Assert.Equal("我的时光", viewModel.EditNicknameText);

        viewModel.EditNicknameText = "  夜航船  ";
        await viewModel.SaveNicknameCommand.ExecuteAsync(null);

        Assert.Equal("夜航船", viewModel.Nickname);
        Assert.True(viewModel.IsHomePage);
        Assert.Equal("夜航船", await settings.GetAsync(SettingKeys.ProfileNickname, string.Empty));
    }

    [Fact]
    public async Task ExportBackup_WritesCombinedMarkdownForAllLiveEntries()
    {
        var repository = new FakeDiaryRepository();
        repository.Entries.Add(Entry("第一篇", new DateOnly(2026, 6, 1)));
        repository.Entries.Add(Entry("第二篇", new DateOnly(2026, 6, 2)));
        var export = new FakeExportFileService();
        var viewModel = CreateViewModel(repository, exportFileService: export);

        await viewModel.ExportBackupCommand.ExecuteAsync(null);

        Assert.NotNull(export.LastContent);
        Assert.Contains("时光日记备份", export.LastContent);
        Assert.Contains("共 2 篇", export.LastContent);
        Assert.Contains("# 第一篇", export.LastContent);
        Assert.Contains("# 第二篇", export.LastContent);
        Assert.StartsWith("Shiguang-Backup-", export.LastFileName);
        Assert.Contains("已导出 2 篇日记到", viewModel.BackupStatusText);
    }

    [Fact]
    public async Task ExportBackup_WithNoEntries_ReportsNothingToExport()
    {
        var export = new FakeExportFileService();
        var viewModel = CreateViewModel(new FakeDiaryRepository(), exportFileService: export);

        await viewModel.ExportBackupCommand.ExecuteAsync(null);

        Assert.Null(export.LastContent);
        Assert.Equal("还没有日记可以导出。", viewModel.BackupStatusText);
    }

    [Fact]
    public void Navigation_SubPagesToggleAndBackReturnsHome()
    {
        var viewModel = CreateViewModel(new FakeDiaryRepository());

        viewModel.OpenSettingsCommand.Execute(null);
        Assert.True(viewModel.IsSettingsPage);
        Assert.True(viewModel.IsSubPageOpen);

        viewModel.BackCommand.Execute(null);
        Assert.True(viewModel.IsHomePage);
        Assert.False(viewModel.IsSubPageOpen);

        viewModel.GoToPage(MobileProfilePage.RecycleBin);
        Assert.True(viewModel.IsRecycleBinPage);
    }

    private static MobileProfileViewModel CreateViewModel(
        FakeDiaryRepository repository,
        FakeSettingsService? settings = null,
        FakeExportFileService? exportFileService = null)
    {
        return new MobileProfileViewModel(
            repository,
            new FakeTagRepository(),
            settings ?? new FakeSettingsService(),
            exportFileService ?? new FakeExportFileService());
    }

    private static DiaryEntry Entry(string title, DateOnly date)
    {
        return new DiaryEntry { Title = title, Content = "content", DiaryDate = date };
    }

    private sealed class FakeExportFileService : IExportFileService
    {
        public string? LastFileName { get; private set; }

        public string? LastContent { get; private set; }

        public Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default)
        {
            LastFileName = fileName;
            LastContent = content;
            return Task.FromResult<string?>($"Download/ShiguangExports/{fileName}");
        }
    }
}
