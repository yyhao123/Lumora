using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>Sub-pages of the mobile 我的 tab; <see cref="Home"/> is the profile page itself.</summary>
public enum MobileProfilePage
{
    Home,
    Settings,
    Book,
    Backup,
    AppLock,
    About,
    Appearance,
    SyncInfo,
    EditNickname,
    RecycleBin
}

/// <summary>
/// The redesigned mobile 我的 tab (design by 沈清和， structure echoing
/// eDiary's profile page, content entirely Shiguang's own): a header with
/// an editable nickname, a live statistics row computed from the
/// repository, an honest WebDAV status card (sync is not implemented yet,
/// and the card says so), three shortcut tiles （密码管理器 / 回收站 /
/// 设置）, and list rows leading to sub-pages hosted inside the tab.
///
/// The sub-pages deliberately reuse the feature view-models and services
/// that already exist — settings edits go through
/// <see cref="SettingsViewModel"/>, the PIN flows through
/// <see cref="AppLockViewModel"/>, categories through
/// <see cref="CategoryPanelViewModel"/> — this class only owns the
/// profile page's own state: navigation between its pages, the header
/// statistics, the nickname, the book summary and the backup export.
/// </summary>
public sealed partial class MobileProfileViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryTagRepository _tagRepository;
    private readonly ISettingsService _settingsService;
    private readonly IExportFileService _exportFileService;

    [ObservableProperty]
    private MobileProfilePage _currentPage = MobileProfilePage.Home;

    [ObservableProperty]
    private string _nickname = SettingKeys.DefaultProfileNickname;

    [ObservableProperty]
    private string _editNicknameText = string.Empty;

    [ObservableProperty]
    private string _companionText = "本地记录";

    [ObservableProperty]
    private int _totalEntries;

    [ObservableProperty]
    private int _favoriteCount;

    [ObservableProperty]
    private int _currentStreak;

    [ObservableProperty]
    private string _bookName = string.Empty;

    [ObservableProperty]
    private int _bookEntryCount;

    [ObservableProperty]
    private string _bookAgeText = string.Empty;

    [ObservableProperty]
    private string _backupStatusText = string.Empty;

    [ObservableProperty]
    private bool _isExporting;

    public MobileProfileViewModel(
        IDiaryRepository diaryRepository,
        IDiaryTagRepository tagRepository,
        ISettingsService settingsService,
        IExportFileService exportFileService)
    {
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
        _settingsService = settingsService;
        _exportFileService = exportFileService;
    }

    public bool IsHomePage => CurrentPage == MobileProfilePage.Home;

    public bool IsSettingsPage => CurrentPage == MobileProfilePage.Settings;

    public bool IsBookPage => CurrentPage == MobileProfilePage.Book;

    public bool IsBackupPage => CurrentPage == MobileProfilePage.Backup;

    public bool IsAppLockPage => CurrentPage == MobileProfilePage.AppLock;

    public bool IsAboutPage => CurrentPage == MobileProfilePage.About;

    public bool IsAppearancePage => CurrentPage == MobileProfilePage.Appearance;

    public bool IsSyncInfoPage => CurrentPage == MobileProfilePage.SyncInfo;

    public bool IsEditNicknamePage => CurrentPage == MobileProfilePage.EditNickname;

    public bool IsRecycleBinPage => CurrentPage == MobileProfilePage.RecycleBin;

    /// <summary>Any sub-page showing (the shell hides the FAB while one is up).</summary>
    public bool IsSubPageOpen => CurrentPage != MobileProfilePage.Home;

    public string StreakText => $"{CurrentStreak} 天";

    /// <summary>Version line for the about page, mirroring the desktop About dialog.</summary>
    public string AboutVersionText
    {
        get
        {
            var version = typeof(MobileProfileViewModel).Assembly.GetName().Version;
            return version is null ? "版本 —" : $"版本 {version.ToString(3)}";
        }
    }

    /// <summary>Raised for brief user feedback, surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    partial void OnCurrentPageChanged(MobileProfilePage value)
    {
        OnPropertyChanged(nameof(IsHomePage));
        OnPropertyChanged(nameof(IsSettingsPage));
        OnPropertyChanged(nameof(IsBookPage));
        OnPropertyChanged(nameof(IsBackupPage));
        OnPropertyChanged(nameof(IsAppLockPage));
        OnPropertyChanged(nameof(IsAboutPage));
        OnPropertyChanged(nameof(IsAppearancePage));
        OnPropertyChanged(nameof(IsSyncInfoPage));
        OnPropertyChanged(nameof(IsEditNicknamePage));
        OnPropertyChanged(nameof(IsRecycleBinPage));
        OnPropertyChanged(nameof(IsSubPageOpen));
    }

    partial void OnCurrentStreakChanged(int value)
    {
        OnPropertyChanged(nameof(StreakText));
    }

    /// <summary>Loads the nickname and recomputes every header statistic from the repository.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            Nickname = await _settingsService.GetAsync(SettingKeys.ProfileNickname, SettingKeys.DefaultProfileNickname);

            var entries = await _diaryRepository.ListAsync();
            var today = DateOnly.FromDateTime(DateTime.Now);
            TotalEntries = entries.Count;
            FavoriteCount = entries.Count(entry => entry.IsFavorite);
            CurrentStreak = ComputeCurrentStreak(entries.Select(entry => entry.DiaryDate).ToHashSet(), today);
            CompanionText = BuildCompanionText(entries.Select(entry => entry.DiaryDate), today);

            var book = await _diaryRepository.GetDefaultBookAsync();
            BookName = book.Name;
            BookEntryCount = entries.Count(entry => entry.BookId == book.Id);
            var bookDays = Math.Max(1, DateOnly.FromDateTime(DateTime.Now).DayNumber - DateOnly.FromDateTime(book.CreatedAt.LocalDateTime).DayNumber + 1);
            BookAgeText = $"创建于 {book.CreatedAt.LocalDateTime:yyyy-MM-dd} · 已使用 {bookDays} 天";
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileProfileViewModel.RefreshAsync", ex);
        }
    }

    /// <summary>
    /// Current streak, forgiving rule: the run is anchored at the most
    /// recent recorded day (today or earlier) and counted backwards from
    /// there, so a quiet yesterday — or a few quiet days since the last
    /// entry — does not zero the streak; only a gap inside the run ends
    /// it. (The 回顾 panel keeps the stricter statistics-service rule;
    /// this header number is the encouraging one.)
    /// </summary>
    public static int ComputeCurrentStreak(IReadOnlySet<DateOnly> days, DateOnly today)
    {
        DateOnly? anchor = null;
        foreach (var day in days)
        {
            if (day <= today && (anchor is null || day > anchor.Value))
            {
                anchor = day;
            }
        }

        if (anchor is null)
        {
            return 0;
        }

        var streak = 0;
        for (var day = anchor.Value; days.Contains(day); day = day.AddDays(-1))
        {
            streak++;
        }

        return streak;
    }

    private static string BuildCompanionText(IEnumerable<DateOnly> entryDates, DateOnly today)
    {
        var dates = entryDates as IReadOnlyCollection<DateOnly> ?? entryDates.ToList();
        if (dates.Count == 0)
        {
            return "本地记录";
        }

        var earliest = dates.Min();

        // Inclusive count: the day of the first entry is day 1.
        var days = Math.Max(1, today.DayNumber - earliest.DayNumber + 1);
        return $"本地记录 · 已陪伴 {days} 天";
    }

    // ---- Sub-page navigation ----

    public void GoToPage(MobileProfilePage page)
    {
        CurrentPage = page;
    }

    [RelayCommand]
    private void Back()
    {
        CurrentPage = MobileProfilePage.Home;
    }

    [RelayCommand]
    private void OpenSettings()
    {
        CurrentPage = MobileProfilePage.Settings;
    }

    [RelayCommand]
    private void OpenBook()
    {
        CurrentPage = MobileProfilePage.Book;
    }

    [RelayCommand]
    private void OpenBackup()
    {
        CurrentPage = MobileProfilePage.Backup;
    }

    [RelayCommand]
    private void OpenAppLock()
    {
        CurrentPage = MobileProfilePage.AppLock;
    }

    [RelayCommand]
    private void OpenAbout()
    {
        CurrentPage = MobileProfilePage.About;
    }

    [RelayCommand]
    private void OpenAppearance()
    {
        CurrentPage = MobileProfilePage.Appearance;
    }

    [RelayCommand]
    private void OpenSyncInfo()
    {
        CurrentPage = MobileProfilePage.SyncInfo;
    }

    [RelayCommand]
    private void OpenEditNickname()
    {
        EditNicknameText = Nickname;
        CurrentPage = MobileProfilePage.EditNickname;
    }

    [RelayCommand]
    private async Task SaveNicknameAsync()
    {
        var nickname = EditNicknameText.Trim();
        if (nickname.Length == 0)
        {
            nickname = SettingKeys.DefaultProfileNickname;
        }

        await _settingsService.SetAsync(SettingKeys.ProfileNickname, nickname);
        Nickname = nickname;
        CurrentPage = MobileProfilePage.Home;
        ToastRequested?.Invoke("昵称已保存");
    }

    // ---- Backup export ----

    /// <summary>
    /// Exports every live entry as one combined Markdown backup file via
    /// the same <see cref="IExportFileService"/> the entry info page uses
    /// (Download/ShiguangExports on Android). Restore/import is not
    /// implemented yet and the backup page says so.
    /// </summary>
    [RelayCommand]
    private async Task ExportBackupAsync()
    {
        if (IsExporting)
        {
            return;
        }

        IsExporting = true;
        try
        {
            var entries = await _diaryRepository.ListAsync();
            if (entries.Count == 0)
            {
                BackupStatusText = "还没有日记可以导出。";
                return;
            }

            var tagNames = await _tagRepository.GetTagNamesByEntryAsync();
            var builder = new StringBuilder();
            builder.Append("# 时光日记备份\n\n");
            builder.Append($"导出时间：{DateTime.Now:yyyy-MM-dd HH:mm} · 共 {entries.Count} 篇\n\n");
            foreach (var entry in entries.OrderBy(entry => entry.DiaryDate).ThenBy(entry => entry.CreatedAt))
            {
                builder.Append(EntryMarkdownExporter.Build(entry, tagNames.GetValueOrDefault(entry.Id, [])));
                builder.Append("\n---\n\n");
            }

            var fileName = $"Shiguang-Backup-{DateTime.Now:yyyyMMdd-HHmm}.md";
            var path = await _exportFileService.SaveTextFileAsync(fileName, builder.ToString());
            BackupStatusText = path is null
                ? "导出失败，请稍后重试。"
                : $"已导出 {entries.Count} 篇日记到 {path}";
            if (path is not null)
            {
                ToastRequested?.Invoke("备份已导出");
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileProfileViewModel.ExportBackupAsync", ex);
            BackupStatusText = "导出失败，请稍后重试。";
        }
        finally
        {
            IsExporting = false;
        }
    }
}
