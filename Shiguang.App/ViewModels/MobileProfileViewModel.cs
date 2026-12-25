using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Services;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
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
/// repository, an honest WebDAV status card (live coordinator state), three shortcut tiles （密码管理器 / 回收站 /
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
public sealed partial class MobileProfileViewModel : LocalizedViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryTagRepository _tagRepository;
    private readonly ISettingsService _settingsService;
    private readonly IExportFileService _exportFileService;
    private readonly IDiaryEncryptionSession? _encryptionSession;
    private readonly SyncCoordinator? _syncCoordinator;
    private readonly UnifiedSyncCoordinator? _unifiedSync;
    private string _syncStatusText = string.Empty;
    private int? _companionDays;
    private DateTimeOffset? _bookCreatedAt;
    private int _bookDays;
    private string? _backupKey;
    private object?[] _backupArgs = [];

    [ObservableProperty]
    private MobileProfilePage _currentPage = MobileProfilePage.Home;

    private string _storedNickname = SettingKeys.DefaultProfileNickname;

    [ObservableProperty]
    private string _editNicknameText = string.Empty;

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
    private bool _isExporting;

    public MobileProfileViewModel(
        IDiaryRepository diaryRepository,
        IDiaryTagRepository tagRepository,
        ISettingsService settingsService,
        IExportFileService exportFileService,
        IFuXLocalizer? localizer = null,
        IDiaryEncryptionSession? encryptionSession = null,
        SyncCoordinator? syncCoordinator = null,
        UnifiedSyncCoordinator? unifiedSync = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
        _settingsService = settingsService;
        _exportFileService = exportFileService;
        _encryptionSession = encryptionSession;
        _syncCoordinator = syncCoordinator;
        _unifiedSync = unifiedSync;
        // Sync events fire off the UI thread; marshal first.
        if (_unifiedSync is not null)
        {
            _unifiedSync.StateChanged += (_, _) =>
                PostToUiThread(() => _ = RefreshSyncStatusAsync());
        }
        if (_syncCoordinator is not null)
        {
            _syncCoordinator.StateChanged += (_, _) =>
                PostToUiThread(() => _ = RefreshSyncStatusAsync());
            _ = RefreshSyncStatusAsync();
        }
    }

    /// <summary>Live WebDAV card line (B3); honest states only, never a fake timestamp.</summary>
    public string SyncStatusText => _syncStatusText.Length > 0
        ? _syncStatusText
        : Localizer.GetString("Mobile.Profile.WebDavStatus.NotConfigured");

    private async Task RefreshSyncStatusAsync()
    {
        if (_syncCoordinator is null)
        {
            return;
        }

        try
        {
            if (!_syncCoordinator.IsConfigured)
            {
                _syncStatusText = Localizer.GetString(
                    "Mobile.Profile.WebDavStatus.NotConfigured");
            }
            else if (_unifiedSync is not null
                     && !(await _unifiedSync.RefreshAsync()).MasterEnabled)
            {
                _syncStatusText = Localizer.GetString("Mobile.Profile.WebDavStatus.Off");
            }
            else if (_unifiedSync is null && !_syncCoordinator.IsEnabled)
            {
                _syncStatusText = Localizer.GetString("Mobile.Profile.WebDavStatus.Off");
            }
            else
            {
                var status = await _syncCoordinator.GetStatusAsync()
                    .ConfigureAwait(true);
                _syncStatusText = Localizer.GetFormatString(
                    "Mobile.Profile.WebDavStatus.On",
                    status?.PendingCount ?? 0);
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileProfileViewModel.RefreshSyncStatusAsync", ex);
        }

        OnPropertyChanged(nameof(SyncStatusText));
    }

    /// <summary>
    /// The nickname to show. The stored default is left as
    /// <see cref="SettingKeys.DefaultProfileNickname"/> and only the
    /// display follows the language. A nickname the user typed is shown as stored.
    /// </summary>
    public string Nickname => IsDefaultNickname(_storedNickname)
        ? Localizer.GetString("Mobile.Profile.DefaultNickname")
        : _storedNickname;

    public string CompanionText => _companionDays is null
        ? Localizer.GetString("Mobile.Profile.Companion")
        : Localizer.GetFormatString("Mobile.Profile.CompanionDays", _companionDays.Value);

    public string StreakText => Localizer.GetFormatString("Mobile.Profile.StreakDays", CurrentStreak);

    public string BookEntryCountText => Localizer.GetFormatString("Mobile.Profile.BookEntries", BookEntryCount);

    public string BookAgeText => _bookCreatedAt is null
        ? string.Empty
        : Localizer.GetFormatString("Mobile.Profile.BookAge", _bookCreatedAt.Value.LocalDateTime, _bookDays);

    public string BackupStatusText => _backupKey is null
        ? string.Empty
        : Localizer.GetFormatString(_backupKey, _backupArgs);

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

    /// <summary>Raised for brief user feedback, surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Typed unlock intent (C2 R1): whole-book export while locked
    /// submits an intent; after unlock the shell returns to the
    /// backup page for a fresh confirmation (R2.2).
    /// </summary>
    public event Action<BookUnlockIntent>? BookUnlockRequested;

    /// <summary>
    /// Diary-derived statistics visibility (C2 R5.3 classification,
    /// D1 whole-book-invisible): entry/favorite counts, streak,
    /// companion days and the book entry count are diary metadata
    /// and are NOT shown while the book is locked. The book name
    /// stays visible — the login page itself names the book.
    /// </summary>
    public bool ShowDiaryStatistics => !DiaryEntryLockGate.IsBookLocked(_encryptionSession);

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

    /// <summary>Lock cleanup (C2 R4/R5.3): diary-derived statistics leave memory, not just the screen.</summary>
    public void ClearDiaryStatistics()
    {
        TotalEntries = 0;
        FavoriteCount = 0;
        CurrentStreak = 0;
        BookEntryCount = 0;
        _companionDays = null;
        _bookDays = 0;
        OnPropertyChanged(nameof(CompanionText));
        OnPropertyChanged(nameof(BookAgeText));
        OnPropertyChanged(nameof(ShowDiaryStatistics));
    }

    /// <summary>Re-projects statistics visibility after a lock-state transition.</summary>
    public void RefreshStatisticsVisibility() => OnPropertyChanged(nameof(ShowDiaryStatistics));

    /// <summary>Loads the nickname and recomputes every header statistic from the repository.</summary>
    public async Task RefreshAsync(IReadOnlyList<DiaryEntry>? snapshot = null)
    {
        try
        {
            SetStoredNickname(await _settingsService.GetAsync(SettingKeys.ProfileNickname, SettingKeys.DefaultProfileNickname));

            if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
            {
                // R5.3: locked — nickname and book name only; the
                // diary-derived statistics stay cleared.
                var lockedBook = await _diaryRepository.GetDefaultBookAsync();
                BookName = lockedBook.Name;
                ClearDiaryStatistics();
                return;
            }

            // Header statistics only — metadata, zero body decryption.
            var entries = snapshot ?? await _diaryRepository.ListDiaryEntryMetadataAsync();
            var today = DateOnly.FromDateTime(DateTime.Now);
            TotalEntries = entries.Count;
            FavoriteCount = entries.Count(entry => entry.IsFavorite);
            CurrentStreak = ComputeCurrentStreak(entries.Select(entry => entry.DiaryDate).ToHashSet(), today);
            _companionDays = CompanionDays(entries.Select(entry => entry.DiaryDate), today);
            OnPropertyChanged(nameof(CompanionText));

            var book = await _diaryRepository.GetDefaultBookAsync();
            BookName = book.Name;
            BookEntryCount = entries.Count(entry => entry.BookId == book.Id);
            _bookCreatedAt = book.CreatedAt;
            _bookDays = Math.Max(1, DateOnly.FromDateTime(DateTime.Now).DayNumber - DateOnly.FromDateTime(book.CreatedAt.LocalDateTime).DayNumber + 1);
            OnPropertyChanged(nameof(BookAgeText));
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

    private static int? CompanionDays(IEnumerable<DateOnly> entryDates, DateOnly today)
    {
        var dates = entryDates as IReadOnlyCollection<DateOnly> ?? entryDates.ToList();
        if (dates.Count == 0)
        {
            return null;
        }

        var earliest = dates.Min();

        // Inclusive count: the day of the first entry is day 1.
        return Math.Max(1, today.DayNumber - earliest.DayNumber + 1);
    }

    partial void OnBookEntryCountChanged(int value) => OnPropertyChanged(nameof(BookEntryCountText));

    private void SetBackup(string? key, params object?[] args)
    {
        _backupKey = key;
        _backupArgs = args;
        OnPropertyChanged(nameof(BackupStatusText));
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

    /// <summary>
    /// The diary-book management page (C1): book card, password
    /// sections and categories. This is the single entry that replaced
    /// the old diary-encryption row.
    /// </summary>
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

    /// <summary>Jump target for accounting/vault panels: the single sync center.</summary>
    public void OpenSyncCenter() => CurrentPage = MobileProfilePage.SyncInfo;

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
        if (nickname.Length == 0
            || nickname == Localizer.GetString("Mobile.Profile.DefaultNickname")
            || nickname == SettingKeys.DefaultProfileNickname)
        {
            nickname = SettingKeys.DefaultProfileNickname;
        }

        await _settingsService.SetAsync(SettingKeys.ProfileNickname, nickname);
        SetStoredNickname(nickname);
        CurrentPage = MobileProfilePage.Home;
        ToastRequested?.Invoke(Localizer.GetString("Mobile.Profile.NicknameSaved"));
    }

    // ---- Backup export ----

    /// <summary>
    /// Exports every live entry as one combined Markdown backup file via
    /// the same <see cref="IExportFileService"/> the entry info page uses
    /// (Download/ShiguangExports on Android). Restore/import is not
    /// implemented yet and the backup page says so.
    ///
    /// Phase 3 B4 (plan §六/§六.4): locked state exports nothing — the
    /// unlock page goes first (a locked export would silently write
    /// empty bodies for encrypted entries). Unlocked, undecryptable
    /// entries are skipped and counted in the backup status (the
    /// same rule as the encryption page's plaintext backup).
    /// </summary>
    [RelayCommand]
    private async Task ExportBackupAsync()
    {
        if (IsExporting)
        {
            return;
        }

        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            BookUnlockRequested?.Invoke(new BookUnlockIntent(
                BookUnlockIntentKind.WholeBookBackup, BookUnlockSource.ProfileTab));
            return;
        }

        IsExporting = true;
        try
        {
            var entries = await _diaryRepository.ListAsync();
            if (entries.Count == 0)
            {
                SetBackup("Mobile.Backup.Nothing");
                return;
            }

            var tagNames = await _tagRepository.GetTagNamesByEntryAsync();
            var builder = new StringBuilder();
            builder.Append("# ");
            builder.Append(Localizer.GetString("Mobile.Backup.FileTitle"));
            builder.Append("\n\n");
            builder.Append(Localizer.GetFormatString("Mobile.Backup.FileMeta", DateTime.Now, entries.Count));
            builder.Append("\n\n");
            var skipped = 0;
            var exported = 0;
            foreach (var entry in entries.OrderBy(entry => entry.DiaryDate).ThenBy(entry => entry.CreatedAt))
            {
                if (entry.DecryptionFailed)
                {
                    skipped++;
                    continue;
                }

                builder.Append(EntryMarkdownExporter.Build(entry, tagNames.GetValueOrDefault(entry.Id, [])));
                builder.Append("\n---\n\n");
                exported++;
            }

            var fileName = $"Shiguang-Backup-{DateTime.Now:yyyyMMdd-HHmm}.md";
            var path = await _exportFileService.SaveTextFileAsync(fileName, builder.ToString());
            if (path is null)
            {
                SetBackup("Mobile.Backup.Failed");
            }
            else if (skipped > 0)
            {
                SetBackup("Mobile.Backup.Partial", exported, skipped, path);
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Backup.Toast"));
            }
            else
            {
                SetBackup("Mobile.Backup.Done", entries.Count, path);
                ToastRequested?.Invoke(Localizer.GetString("Mobile.Backup.Toast"));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileProfileViewModel.ExportBackupAsync", ex);
            SetBackup("Mobile.Backup.Failed");
        }
        finally
        {
            IsExporting = false;
        }
    }

    private void SetStoredNickname(string nickname)
    {
        _storedNickname = nickname;
        OnPropertyChanged(nameof(Nickname));
    }

    private static bool IsDefaultNickname(string nickname) =>
        string.IsNullOrWhiteSpace(nickname) || nickname == SettingKeys.DefaultProfileNickname;
}
