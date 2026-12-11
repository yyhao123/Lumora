using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Bootstrap;
using Shiguang.App.Diagnostics;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Shell view-model for single-view platforms (Android / iOS), modeled on
/// eDiary's Android UI: a bottom tab bar （日记 / 收藏 / 搜索 / 我的）, card
/// streams instead of the desktop three-pane layout, a floating action
/// button for new entries, and the desktop editor hosted as a full-screen
/// page.
///
/// Since the architecture-review split (item #1) this class only owns
/// shell concerns — tab navigation, the sheets that belong to no single
/// feature (calendar, more), the entry info page's open state, the toast
/// and the status line — and coordinates the feature view-models:
/// <see cref="Diary"/> （日记 tab), <see cref="Favorites"/> （收藏 tab),
/// <see cref="Search"/> （搜索 tab), <see cref="Editor"/> (editor session)
/// and <see cref="CardActions"/> (card long-press sheet). Cross-feature
/// refreshes flow through their events, mirroring how this shell has
/// always reacted to the shared panel/editor events.
/// </summary>
public sealed partial class MobileMainViewModel : ViewModelBase
{
    private const int DiaryTabIndex = 0;
    private const int FavoritesTabIndex = 1;
    private const int SearchTabIndex = 2;
    private const int ProfileTabIndex = 3;

    private readonly PlatformCapabilityStatus _capabilityStatus;

    private readonly ISoftKeyboardService _softKeyboardService;

    private readonly IScreenProtectionService _screenProtectionService;

    private readonly IDiaryEncryptionSession? _encryptionSession;

    private readonly IExportFileService? _exportFileService;

    [ObservableProperty]
    private int _selectedTab;

    [ObservableProperty]
    private string _statusMessage = LocalizationService.Instance.GetString("Shell.Status.Loading");

    [ObservableProperty]
    private bool _isCalendarOpen;

    [ObservableProperty]
    private bool _isMoreSheetOpen;

    [ObservableProperty]
    private bool _isEntryInfoOpen;

    [ObservableProperty]
    private bool _isVaultOpen;

    [ObservableProperty]
    private bool _isServersOpen;

    [ObservableProperty]
    private bool _isTerminalOpen;

    [ObservableProperty]
    private bool _isReaderOpen;

    /// <summary>Excerpt-diary batch: the excerpt detail page （书摘详情） above the diary stream.</summary>
    [ObservableProperty]
    private bool _isExcerptDetailOpen;

    /// <summary>Novel reader B2: the full-screen reading page above the bookshelf overlay.</summary>
    [ObservableProperty]
    private bool _isReadingOpen;

    /// <summary>Phase 2 package F: the diary entry reading page above the entry-info page.</summary>
    [ObservableProperty]
    private bool _isEntryReadingOpen;

    /// <summary>The reading view-model shown by the entry reading page.</summary>
    [ObservableProperty]
    private ReadingViewModel? _entryReading;

    private bool _infoViaEditor;

    [ObservableProperty]
    private string _toastMessage = string.Empty;

    private int _toastVersion;

    public MobileMainViewModel(
        MobileDiaryViewModel diary,
        MobileFavoritesViewModel favorites,
        MobileSearchViewModel search,
        MobileEditorSessionViewModel editor,
        MobileCardActionsViewModel cardActions,
        StatisticsPanelViewModel statistics,
        CategoryPanelViewModel categories,
        CalendarPanelViewModel calendar,
        EditorStatusViewModel editorStatus,
        SettingsViewModel settings,
        AppLockViewModel appLock,
        MobileEntryInfoViewModel entryInfo,
        VaultViewModel vault,
        SshServersViewModel servers,
        SshTerminalViewModel terminal,
        MobileProfileViewModel profile,
        MobileRecycleBinViewModel recycleBin,
        AboutViewModel about,
        ReaderShelfViewModel reader,
        ReaderSessionViewModel readerSession,
        MobileExcerptDetailViewModel excerptDetail,
        PlatformCapabilityStatus capabilityStatus,
        ISoftKeyboardService softKeyboardService,
        IScreenProtectionService screenProtectionService,
        ReminderSettingsViewModel reminders,
        DiaryEncryptionViewModel? diaryEncryption = null,
        IDiaryEncryptionSession? encryptionSession = null,
        IExportFileService? exportFileService = null)
    {
        Diary = diary;
        Favorites = favorites;
        Search = search;
        Editor = editor;
        CardActions = cardActions;
        Statistics = statistics;
        Categories = categories;
        Calendar = calendar;
        EditorStatus = editorStatus;
        Settings = settings;
        AppLock = appLock;
        EntryInfo = entryInfo;
        Vault = vault;
        Servers = servers;
        Terminal = terminal;
        Profile = profile;
        RecycleBin = recycleBin;
        About = about;
        Reader = reader;
        ReaderSession = readerSession;
        ExcerptDetail = excerptDetail;
        _capabilityStatus = capabilityStatus;
        _softKeyboardService = softKeyboardService;
        _screenProtectionService = screenProtectionService;
        Reminders = reminders;
        DiaryEncryption = diaryEncryption;
        _encryptionSession = encryptionSession;
        _exportFileService = exportFileService;

        // Phase 3 B4: every mobile lock gate (editor, card actions,
        // entry info, profile backup) routes to the same unlock page
        // — the 我的 tab's diary-encryption sub-page.
        Editor.UnlockRequested += (_, _) => _ = OpenDiaryEncryptionPageAsync();
        CardActions.UnlockRequested += (_, _) => _ = OpenDiaryEncryptionPageAsync();
        EntryInfo.UnlockRequested += (_, _) => _ = OpenDiaryEncryptionPageAsync();
        Profile.UnlockRequested += (_, _) => _ = OpenDiaryEncryptionPageAsync();
        if (_encryptionSession is not null)
        {
            _encryptionSession.StateChanged += (_, _) =>
            {
                if (!_encryptionSession.IsUnlocked)
                {
                    // §六.5: a lock closes the pages that hold decrypted
                    // content (the info page and its reading page); the
                    // editor empties itself through its own subscription.
                    IsEntryInfoOpen = false;
                    IsEntryReadingOpen = false;
                }
            };
        }

        if (DiaryEncryption is not null)
        {
            DiaryEncryption.PlaintextBackupReady += async (fileName, content) => await SavePlaintextBackupAsync(fileName, content);
            DiaryEncryption.ToastRequested += message => _ = ShowToastAsync(message);
        }

        EntryInfo.ToastRequested += message => _ = ShowToastAsync(message);
        EntryInfo.ReadingRequested += viewModel =>
        {
            EntryReading = viewModel;
            IsEntryReadingOpen = true;
        };
        Vault.ToastRequested += message => _ = ShowToastAsync(message);
        Vault.SshHostEditRequested += OnVaultSshHostEditRequested;
        Servers.ToastRequested += message => _ = ShowToastAsync(message);
        Servers.ConnectRequested += OnServersConnectRequested;
        Terminal.CloseRequested += () => IsTerminalOpen = false;
        Terminal.UnlockRequested += () => IsTerminalOpen = false;
        Profile.ToastRequested += message => _ = ShowToastAsync(message);
        About.ToastRequested += message => _ = ShowToastAsync(message);
        Profile.PropertyChanged += OnProfilePropertyChanged;
        Reader.ReadRequested += OnReadRequested;
        ReaderSession.SessionClosed += () =>
        {
            IsReadingOpen = false;
            CrashLog.Step("reader-exit: shell received SessionClosed, IsReadingOpen=false");
        };
        RecycleBin.ToastRequested += message => _ = ShowToastAsync(message);
        RecycleBin.Mutated += OnRecycleBinMutated;
        Diary.ExcerptActions.ToastRequested += message => _ = ShowToastAsync(message);
        Diary.ExcerptActions.Mutated += async () => await Diary.RefreshDiaryAsync();
        Diary.ExcerptActions.OpenRequested += card => OpenExcerptDetailPage(card);
        ExcerptDetail.ToastRequested += message => _ = ShowToastAsync(message);
        ExcerptDetail.Deleted += OnExcerptDetailDeletedAsync;
        ExcerptDetail.JumpRequested += excerpt => _ = OpenExcerptInReaderAsync(excerpt);
        EntryInfo.Mutated += OnEntryInfoMutated;
        EntryInfo.Deleted += OnEntryInfoDeleted;

        CardActions.ToastRequested += message => _ = ShowToastAsync(message);
        CardActions.Mutated += OnCardActionsMutatedAsync;
        Editor.StatusMessageRequested += message => StatusMessage = message;
        Editor.Closed += OnEditorClosed;
        Editor.EntryCreated += OnEditorEntryCreated;
        Editor.PropertyChanged += OnEditorPropertyChanged;
        Diary.ScrollToMonthRequested += (_, date) => ScrollToMonthRequested?.Invoke(this, date);

        DiaryEditor.EntrySaved += OnEntrySavedAsync;
        DiaryEditor.EntryAutoSaved += OnEntryAutoSavedAsync;
        DiaryEditor.StatusChanged += OnEditorStatusChanged;
        Statistics.EntryOpenRequested += OnPanelEntryOpenRequested;
        Categories.CategoriesChanged += OnCategoriesChanged;

        _ = InitializeAsync();
    }

    /// <summary>The 日记 tab (stream / archive / review segments, tag filter).</summary>
    public MobileDiaryViewModel Diary { get; }

    /// <summary>The 收藏 tab.</summary>
    public MobileFavoritesViewModel Favorites { get; }

    /// <summary>The 搜索 tab.</summary>
    public MobileSearchViewModel Search { get; }

    /// <summary>The full-screen editor session (open entry, meta chips, insert bar).</summary>
    public MobileEditorSessionViewModel Editor { get; }

    /// <summary>The card long-press action sheet.</summary>
    public MobileCardActionsViewModel CardActions { get; }

    /// <summary>The shared editor view-model behind the editor session (same instance the editor view binds to).</summary>
    private DiaryEditorViewModel DiaryEditor => Editor.DiaryEditor;

    public StatisticsPanelViewModel Statistics { get; }

    /// <summary>Month calendar behind the diary tab's 日历 sheet (same data path as the desktop panel).</summary>
    public CalendarPanelViewModel Calendar { get; }

    public CategoryPanelViewModel Categories { get; }

    public EditorStatusViewModel EditorStatus { get; }

    /// <summary>Inline settings for the 我的 tab; persists through ISettingsService like the desktop dialog.</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>
    /// Retention reminders (writing reminder + on-this-day push) whose
    /// controls live in the 我的 → 设置 page; the shell loads them at
    /// startup so the platform schedule heals from the persisted
    /// settings even when the user never opens the page.
    /// </summary>
    public ReminderSettingsViewModel Reminders { get; }

    /// <summary>
    /// App lock (PIN gate at shell startup + its settings in the 我的 tab).
    /// Only the mobile shell constructs and initializes this; the desktop
    /// shell never touches it.
    /// </summary>
    public AppLockViewModel AppLock { get; }

    /// <summary>
    /// The single-entry 信息 page (editor ⋮ menu and card long-press sheet
    /// both open it). Coordinates its own sheets and actions; the shell only
    /// owns whether the page itself is open.
    /// </summary>
    public MobileEntryInfoViewModel EntryInfo { get; }

    /// <summary>
    /// The password vault (created / unlocked / browsed in its own
    /// full-screen overlay from the 我的 tab). Independent of the PIN app
    /// lock: the vault has its own master password and real encryption.
    /// </summary>
    public VaultViewModel Vault { get; }

    /// <summary>
    /// SSH host management (SSH MVP B2): its own full-screen overlay
    /// from the 我的 tab's 服务器 tile, gated on the same vault session
    /// as the password manager — locked means no host information at
    /// all (plan D3). Connecting lands in B3.
    /// </summary>
    public SshServersViewModel Servers { get; }

    public SshTerminalViewModel Terminal { get; }

    /// <summary>
    /// The redesigned 我的 tab: header statistics, nickname, sub-page
    /// navigation, book summary and backup export. Its sub-pages reuse the
    /// shell's other view-models （设置 / 应用锁 / 分类）.
    /// </summary>
    public MobileProfileViewModel Profile { get; }

    /// <summary>
    /// The diary-encryption page (Phase 3 B4), hosted by the mobile
    /// shell as a 我的-tab sub-page — set / unlock / change password /
    /// close / plaintext backup. Null in hand-built test graphs
    /// without the encryption view-model.
    /// </summary>
    public DiaryEncryptionViewModel? DiaryEncryption { get; }

    /// <summary>The recycle bin page, opened from the 我的 tab's shortcut tiles.</summary>
    public MobileRecycleBinViewModel RecycleBin { get; }

    public AboutViewModel About { get; }

    /// <summary>
    /// Novel reader B1: bookshelf + import + book detail behind the
    /// 我的 tab's 小说阅读 tile. Books are not secrets (plan D5), so
    /// this overlay takes no screen protection.
    /// </summary>
    public ReaderShelfViewModel Reader { get; }

    /// <summary>
    /// Novel reader B2: the reading session behind the full-screen
    /// reading overlay (scoped — the same instance the app-level
    /// backgrounding hook flushes progress through).
    /// </summary>
    public ReaderSessionViewModel ReaderSession { get; }

    /// <summary>
    /// The excerpt detail page's view-model (excerpt-diary batch):
    /// quote block + note editor + jump coordination source. The
    /// shell owns whether the page is open, like the entry info page.
    /// </summary>
    public MobileExcerptDetailViewModel ExcerptDetail { get; }

    private void OnReadRequested(Guid bookId)
    {
        IsReadingOpen = true;
        _ = ReaderSession.OpenBookAsync(bookId);
    }

    /// <summary>Preset auto-save intervals (seconds) offered in the 我的 tab settings.</summary>
    public IReadOnlyList<int> AutoSaveIntervalOptions { get; } = [5, 10, 15, 30, 60, 120];

    /// <summary>Raised when the diary stream should scroll the group of a month into view (calendar jump / archive jump).</summary>
    public event EventHandler<DateOnly>? ScrollToMonthRequested;

    /// <summary>Raised when the diary stream should scroll back to the very top （回到今天）.</summary>
    public event EventHandler? ScrollToTopRequested;

    public bool IsDiaryTab => SelectedTab == DiaryTabIndex;

    public bool IsFavoritesTab => SelectedTab == FavoritesTabIndex;

    public bool IsSearchTab => SelectedTab == SearchTabIndex;

    public bool IsProfileTab => SelectedTab == ProfileTabIndex;

    /// <summary>The floating action button shows on the two entry-list tabs, never over the editor or info pages.</summary>
    public bool ShowFab => !Editor.IsEditorOpen && !IsEntryInfoOpen && !IsExcerptDetailOpen && !IsEntryReadingOpen && !IsVaultOpen && !IsServersOpen && !IsTerminalOpen && !IsReaderOpen && !Profile.IsSubPageOpen && (IsDiaryTab || IsFavoritesTab);

    /// <summary>
    /// The bottom tab bar hides while the editor page is open (eDiary's editor
    /// is full-screen too). With adjustResize the keyboard would otherwise
    /// push the tab bar up above itself, stacked under the editor's insert
    /// bar. It comes back as soon as the editor closes. The entry info page
    /// is full-screen as well and hides it too.
    /// </summary>
    public bool ShowTabBar => !Editor.IsEditorOpen && !IsEntryInfoOpen && !IsExcerptDetailOpen && !IsEntryReadingOpen && !IsVaultOpen && !IsServersOpen && !IsTerminalOpen && !IsReaderOpen;

    /// <summary>
    /// The editor page itself hides while the entry info page is open over
    /// it. The editor hosts a NativeWebView, whose Android surface is a
    /// separate native view composited above the shell's single Avalonia
    /// surface: it punches through every Avalonia overlay inside its own
    /// bounds, so the info page rendered only above the WebView's top edge
    /// and the rest was covered by the WebView's dark blank area (seen on
    /// device). Collapsing the editor page removes the native surface from
    /// composition — the same mechanism that hides the WebView when the
    /// editor closes. Because this is a pure function of the two open
    /// flags, closing the info page restores the editor only when it is
    /// still open: an info page opened from a card, or a delete flow that
    /// closed the editor, can never resurrect it.
    /// </summary>
    public bool ShowEditorPage => Editor.IsEditorOpen && !IsEntryInfoOpen;

    public bool HasToast => ToastMessage.Length > 0;

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsDiaryTab));
        OnPropertyChanged(nameof(IsFavoritesTab));
        OnPropertyChanged(nameof(IsSearchTab));
        OnPropertyChanged(nameof(IsProfileTab));
        OnPropertyChanged(nameof(ShowFab));
    }

    partial void OnIsEntryInfoOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
        OnPropertyChanged(nameof(ShowEditorPage));
        if (value)
        {
            // The info page opens over the editor, but the soft keyboard
            // is a native window that floats above every Avalonia overlay
            // (seen on device: the IME panel covered the lower half of
            // the info page). Dismiss it natively; the view additionally
            // moves focus off the editor WebView so it cannot reappear.
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnToastMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasToast));
    }

    partial void OnIsVaultOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
        // The vault overlay is the one surface that must never be
        // screenshotted or caught in the app-switcher thumbnail
        // (FLAG_SECURE on Android), for exactly as long as it is open.
        _screenProtectionService.SetProtected(value);
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsServersOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
        // Same rule as the vault overlay: while unlocked, this surface
        // shows server addresses and credential forms — FLAG_SECURE
        // for exactly as long as it is open.
        _screenProtectionService.SetProtected(value);
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsReaderOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
    }

    partial void OnIsExcerptDetailOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsEntryReadingOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
    }

    [RelayCommand]
    private void CloseEntryReading()
    {
        IsEntryReadingOpen = false;
    }

    partial void OnIsTerminalOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(ShowTabBar));
        // Screen protection is NOT toggled here: the terminal only
        // ever opens above the servers overlay, which already holds
        // FLAG_SECURE for the whole stack (and keeps holding it when
        // the terminal closes back onto the list).
        if (!value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    // ---- SSH terminal overlay (B3) ----

    private void OnServersConnectRequested(SshHostItemViewModel host)
    {
        IsTerminalOpen = true;
        _ = Terminal.ConnectAsync(host);
    }

    // ---- Password vault overlay ----

    [RelayCommand]
    private async Task OpenVaultAsync()
    {
        await Vault.PrepareAsync();
        IsVaultOpen = true;
    }

    [RelayCommand]
    private void CloseVault()
    {
        IsVaultOpen = false;
    }

    // ---- Servers overlay (SSH host management, B2) ----

    [RelayCommand]
    private async Task OpenServersAsync()
    {
        await Servers.PrepareAsync();
        IsServersOpen = true;
    }

    [RelayCommand]
    private void CloseServers()
    {
        IsServersOpen = false;
    }

    // ---- Reader overlay (novel reader B1) ----

    [RelayCommand]
    private async Task OpenReaderAsync()
    {
        IsReaderOpen = true;
        await Reader.LoadAsync();
    }

    [RelayCommand]
    private void CloseReader()
    {
        IsReaderOpen = false;
    }

    // ---- Excerpt detail page (excerpt-diary batch) ----
    // Opened by tapping an excerpt card in the diary stream or from
    // the excerpt card menu's 打开 row. Closing flushes the note
    // (the detail view-model's 离页 flush) and refreshes the stream
    // so the card's note preview is current.

    /// <summary>Excerpt card tap: open the detail page, unless the tap is the tail of a long-press (menu open).</summary>
    [RelayCommand]
    private void OpenExcerptDetail(MobileExcerptCardViewModel? card)
    {
        if (card is null || Diary.ExcerptActions.TryConsumeSuppression(card.ExcerptId))
        {
            return;
        }

        OpenExcerptDetailPage(card);
    }

    private void OpenExcerptDetailPage(MobileExcerptCardViewModel card)
    {
        ExcerptDetail.Load(card.Excerpt);
        IsExcerptDetailOpen = true;
    }

    [RelayCommand]
    private async Task CloseExcerptDetailAsync()
    {
        await CloseExcerptDetailCoreAsync();
        await Diary.RefreshDiaryAsync();
    }

    private async Task CloseExcerptDetailCoreAsync()
    {
        await ExcerptDetail.FlushNoteAsync();
        IsExcerptDetailOpen = false;
    }

    private async Task OnExcerptDetailDeletedAsync()
    {
        IsExcerptDetailOpen = false;
        await Diary.RefreshDiaryAsync();
    }

    /// <summary>
    /// 跳回原文 coordination (excerpt-diary batch): the one place
    /// that holds both the diary side and the reader session. The
    /// note is flushed and the detail page closed first; an already
    /// open book is closed through the session's own exit chain
    /// (progress flush included) before the excerpt's book opens;
    /// then the B4 jump (drift search + transient highlight) runs
    /// unchanged. The bookshelf overlay is raised under the reading
    /// page so the reader's existing close chain lands exactly
    /// where a shelf-opened book lands. Orphan excerpts never reach
    /// here — the detail page disables the action — but the guard
    /// stands in case a book disappears while the page is open.
    /// </summary>
    private async Task OpenExcerptInReaderAsync(ReaderExcerptRecord excerpt)
    {
        if (!excerpt.BookExists)
        {
            await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Excerpt.BookGone"));
            return;
        }

        try
        {
            await CloseExcerptDetailCoreAsync();
            if (ReaderSession.IsBookOpen)
            {
                await ReaderSession.CloseBookAsync();
            }

            IsReaderOpen = true;
            IsReadingOpen = true;
            await ReaderSession.OpenBookAsync(excerpt.BookId);
            await ReaderSession.JumpToExcerptAsync(excerpt);
            await Diary.RefreshDiaryAsync();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.OpenExcerptInReaderAsync", ex);
            await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Excerpt.OpenFailed"));
        }
    }

    /// <summary>
    /// The mobile shell's ONE system-back dispatch (B2 fix batch,
    /// defect 3): the Android head forwards system back through
    /// ShellBackNavigation (registered by MobileMainView) here, and
    /// the press counts as handled exactly when this returns true.
    /// (Round 1 entered through TopLevel.BackRequested, which never
    /// fired on device — B2 fix round 2, defect 1.)
    /// Overlays consume back in z-order (axaml stacking: terminal
    /// above reading above shelf above servers above vault above
    /// entry info), each through the same close path its own close
    /// button uses — no per-page back mechanisms. Inside the reading
    /// page the walk continues through the session's layer rule
    /// (catalogue → settings → bookmarks → menu, the desktop Esc
    /// order) and only then closes the book back to the shelf.
    /// Returns false when nothing is open, leaving the platform
    /// default (leaving the app) untouched. The diary editor page is
    /// deliberately not in this walk: leaving it runs its own
    /// save/close flow, which a system back must not shortcut.
    /// </summary>
    public bool HandleBackRequested()
    {
        // Exit-chain markers (B2 fix round 4, CrashLog → startup.log,
        // mirrored into Downloads/ShiguangLogs): entry state and the
        // handled result, so a device log can separate "the press
        // never reached the shell" from "the shell declined".
        CrashLog.Step(
            $"shell-back: dispatch entered (terminal={IsTerminalOpen}, reading={IsReadingOpen}, reader={IsReaderOpen}, servers={IsServersOpen}, vault={IsVaultOpen}, entryInfo={IsEntryInfoOpen})");
        var handled = HandleBackRequestedCore();
        CrashLog.Step($"shell-back: dispatch handled={handled}");
        return handled;
    }

    private bool HandleBackRequestedCore()
    {
        if (IsTerminalOpen)
        {
            IsTerminalOpen = false;
            return true;
        }

        if (IsReadingOpen)
        {
            if (!ReaderSession.CloseTopmostLayer())
            {
                // Final layer: back leaves the book for the shelf
                // (SessionClosed flips IsReadingOpen off).
                _ = ReaderSession.CloseBookAsync();
            }

            return true;
        }

        if (IsReaderOpen)
        {
            CloseReader();
            return true;
        }

        if (IsServersOpen)
        {
            CloseServers();
            return true;
        }

        if (IsVaultOpen)
        {
            CloseVault();
            return true;
        }

        if (IsEntryReadingOpen)
        {
            CloseEntryReading();
            return true;
        }

        if (IsExcerptDetailOpen)
        {
            // Same close path as the page's own 返回 button (note
            // flush included), fired and forgotten like the reader's
            // CloseBookAsync branch above.
            _ = CloseExcerptDetailAsync();
            return true;
        }

        if (IsEntryInfoOpen)
        {
            CloseEntryInfo();
            return true;
        }

        return false;
    }

    /// <summary>
    /// 编辑 on an ssh-host row inside the vault: swap overlays and land
    /// on that host's edit form in the servers surface — the one place
    /// host credentials are edited.
    /// </summary>
    private async void OnVaultSshHostEditRequested(Guid hostId)
    {
        IsVaultOpen = false;
        await Servers.PrepareAsync();
        IsServersOpen = true;
        if (!await Servers.EditHostByIdAsync(hostId))
        {
            await ShowToastAsync(LocalizationService.Instance.GetString("Vault.HostMissing"));
        }
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileEditorSessionViewModel.IsEditorOpen))
        {
            OnPropertyChanged(nameof(ShowFab));
            OnPropertyChanged(nameof(ShowTabBar));
            OnPropertyChanged(nameof(ShowEditorPage));
            if (!Editor.IsEditorOpen)
            {
                // Leaving the editor: if the keyboard is still up (the
                // user never tapped into the text, or a sheet flow closed
                // the page), it would linger over the list underneath.
                _softKeyboardService.HideKeyboard();
            }
        }
    }

    private async Task InitializeAsync()
    {
        // Same contract as the desktop shell: startup data-load failures are
        // captured in the crash log and surfaced, never lost.
        CrashLog.Step("MobileMainViewModel.InitializeAsync begin");
        try
        {
            // Lock state first: when a PIN is set the lock overlay covers
            // the shell from the first frame while data loads underneath.
            await AppLock.InitializeAsync();
            await Diary.RefreshDiaryAsync();
            await Favorites.RefreshFavoritesAsync();
            if (Diary.IsReviewSegment)
            {
                await Diary.LoadReviewAsync();
            }
            await Statistics.LoadAsync();
            await Categories.LoadAsync();
            await Profile.RefreshAsync();
            await Reminders.LoadAsync();
            EditorStatus.Update(DiaryEditor.GetStatus());
            // A platform capability that degraded at bootstrap (review
            // item #2) stays visible in the status line instead of
            // failing silently when the user taps share/export.
            StatusMessage = _capabilityStatus.HasWarnings
                ? LocalizationService.Instance.GetFormatString(
                    "Mobile.Status.Capabilities",
                    string.Join(
                        LocalizationService.Instance.GetString("Mobile.Status.WarningSeparator"),
                        _capabilityStatus.Warnings.Select(warning => LocalizationService.Instance.GetString(warning))))
                : LocalizationService.Instance.GetString("Shell.Status.Ready");
            CrashLog.Step("MobileMainViewModel.InitializeAsync completed");
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.InitializeAsync", ex);
            CrashLog.Step("MobileMainViewModel.InitializeAsync FAILED");
            StatusMessage = LocalizationService.Instance.GetFormatString("Shell.Status.LoadFailed", ex.Message);
        }
    }

    // ---- Tabs ----

    [RelayCommand]
    private async Task ShowDiaryTabAsync()
    {
        SelectedTab = DiaryTabIndex;
        await Diary.RefreshDiaryAsync();
    }

    [RelayCommand]
    private async Task ShowFavoritesTabAsync()
    {
        SelectedTab = FavoritesTabIndex;
        await Favorites.RefreshFavoritesAsync();
    }

    [RelayCommand]
    private void ShowSearchTab()
    {
        SelectedTab = SearchTabIndex;
    }

    [RelayCommand]
    private async Task ShowProfileTabAsync()
    {
        SelectedTab = ProfileTabIndex;
        await Profile.RefreshAsync();
        await Statistics.LoadAsync();
        await Categories.LoadAsync();
        // The reminder rows live in this tab's settings page; the
        // permission may have changed in the system settings meanwhile.
        Reminders.RefreshPermissionState();
    }

    /// <summary>
    /// A tap on the "on this day" notification (forwarded by the
    /// Android head through NotificationDeepLink, registered by the
    /// shell view): land on the diary tab's 回顾 segment, where the
    /// memory cards the push talked about are.
    /// </summary>
    public void OpenOnThisDayFromNotification()
    {
        SelectedTab = DiaryTabIndex;
        _ = Diary.GoToReviewSegmentAsync();
    }

    /// <summary>Statistics row 统计 ›: jump to the diary tab's 回顾 segment (statistics + on-this-day).</summary>
    [RelayCommand]
    private async Task OpenStatisticsReviewAsync()
    {
        SelectedTab = DiaryTabIndex;
        await Diary.GoToReviewSegmentAsync();
    }

    /// <summary>Shortcut tile 回收站： open the bin page inside the 我的 tab, freshly loaded.</summary>
    [RelayCommand]
    private async Task OpenRecycleBinAsync()
    {
        Profile.GoToPage(MobileProfilePage.RecycleBin);
        await RecycleBin.RefreshAsync();
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileProfileViewModel.IsSubPageOpen))
        {
            OnPropertyChanged(nameof(ShowFab));
        }
    }

    private async void OnRecycleBinMutated(object? sender, EventArgs e)
    {
        // A restore brings an entry back to the lists; a purge changes the
        // totals. Refresh the same surfaces entry deletions refresh.
        await Diary.RefreshDiaryAsync();
        await Favorites.RefreshFavoritesAsync();
        await Statistics.LoadAsync();
        await Profile.RefreshAsync();
    }

    // ---- More sheet (diary top-bar ⋮) ----

    [RelayCommand]
    private void OpenMoreSheet()
    {
        IsMoreSheetOpen = true;
    }

    [RelayCommand]
    private void CloseMoreSheet()
    {
        IsMoreSheetOpen = false;
    }

    /// <summary>回到今天： the stream is newest-first, so this scrolls to the very top.</summary>
    [RelayCommand]
    private void BackToToday()
    {
        IsMoreSheetOpen = false;
        Diary.GoToStreamSegment();
        ScrollToTopRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>More-sheet 日历 row: swap the more sheet for the calendar sheet.</summary>
    [RelayCommand]
    private async Task OpenCalendarFromMoreAsync()
    {
        IsMoreSheetOpen = false;
        await OpenCalendarAsync();
    }

    // ---- Calendar sheet (date jump / 补记） ----

    [RelayCommand]
    private async Task OpenCalendarAsync()
    {
        await Calendar.LoadAsync();
        IsCalendarOpen = true;
    }

    [RelayCommand]
    private void CloseCalendar()
    {
        IsCalendarOpen = false;
    }

    /// <summary>
    /// A day with entries closes the sheet and scrolls the diary stream to
    /// that date's group; a day without entries is the 补记 flow — a new
    /// entry is created for that date and opened in the editor.
    /// </summary>
    [RelayCommand]
    private async Task CalendarDayTappedAsync(CalendarDayViewModel? day)
    {
        if (day is null)
        {
            return;
        }

        var date = day.Date;
        var hasEntry = day.HasEntry;
        IsCalendarOpen = false;
        if (hasEntry)
        {
            // A tag-filtered stream may not contain the target month at all;
            // a calendar jump always lands on the full stream.
            if (Diary.HasTagFilter)
            {
                Diary.ClearTagFilter();
                Diary.GoToStreamSegment();
                await Diary.RefreshDiaryAsync();
            }

            ScrollToMonthRequested?.Invoke(this, date);
        }
        else
        {
            await Editor.CreateEntryForDateAsync(date);
        }
    }

    // ---- Entry info page ----
    // The editor top bar's ⋮ opens the info page directly for the entry
    // being edited (mutations route through the editor view-model). The
    // card action sheet's 信息 row opens the same page for a list entry
    // (mutations save through the repository).

    [RelayCommand]
    private async Task OpenEntryInfoFromEditorAsync()
    {
        if (DiaryEditor.CurrentEntryId is { } entryId)
        {
            await OpenEntryInfoAsync(entryId, viaEditor: true);
        }
    }

    [RelayCommand]
    private async Task OpenCardInfoAsync()
    {
        var card = CardActions.CurrentCard;
        CardActions.CloseSheet();
        if (card is not null)
        {
            await OpenEntryInfoAsync(card.EntryId, viaEditor: false);
        }
    }

    /// <summary>
    /// Phase 3 B4: the single "go to the unlock page" route for every
    /// mobile lock gate — switch to the 我的 tab, open the
    /// diary-encryption sub-page, and prepare its view-model.
    /// </summary>
    private async Task OpenDiaryEncryptionPageAsync()
    {
        SelectedTab = ProfileTabIndex;
        Profile.GoToPage(MobileProfilePage.DiaryEncryption);
        if (DiaryEncryption is not null)
        {
            await DiaryEncryption.PrepareAsync();
        }
    }

    /// <summary>
    /// Saves the encryption page's plaintext backup (Phase 3 B4): the
    /// page builds the document, the shell owns the file and the
    /// toast. A null export service (hand-built graphs) reports the
    /// failure instead of throwing.
    /// </summary>
    private async Task SavePlaintextBackupAsync(string fileName, string content)
    {
        if (_exportFileService is null)
        {
            await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Backup.Failed"));
            return;
        }

        try
        {
            var path = await _exportFileService.SaveTextFileAsync(fileName, content);
            if (path is null)
            {
                await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Backup.Failed"));
            }
            else
            {
                await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Backup.Toast"));
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.SavePlaintextBackupAsync", ex);
            await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Backup.Failed"));
        }
    }

    private async Task OpenEntryInfoAsync(Guid entryId, bool viaEditor)
    {
        _infoViaEditor = viaEditor;
        await EntryInfo.LoadAsync(entryId, viaEditor);
        // Phase 3 B4 (plan §六): a locked encrypted entry opens the
        // unlock page instead of the info page — the info page holds
        // the full decrypted content.
        if (EntryInfo.RequiresUnlock)
        {
            await OpenDiaryEncryptionPageAsync();
            return;
        }

        if (EntryInfo.HasEntry)
        {
            IsEntryInfoOpen = true;
        }
        else
        {
            await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Card.Missing"));
        }
    }

    [RelayCommand]
    private void CloseEntryInfo()
    {
        IsEntryInfoOpen = false;
    }

    private async void OnEntryInfoMutated()
    {
        // Quiet refresh only, mirroring editor auto-save handling: the
        // info page (and possibly the editor) is on top, so rebuilding the
        // lists underneath cannot disturb anything.
        await Diary.RefreshDiaryAsync();
        await Favorites.RefreshFavoritesAsync();
        if (Diary.IsReviewSegment)
        {
            await Diary.LoadReviewAsync();
        }
    }

    private async void OnEntryInfoDeleted()
    {
        IsEntryInfoOpen = false;
        if (_infoViaEditor)
        {
            // The entry the editor was showing no longer exists.
            Editor.IsEditorOpen = false;
        }

        await Diary.RefreshDiaryAsync();
        await Favorites.RefreshFavoritesAsync();
        if (Diary.IsReviewSegment)
        {
            await Diary.LoadReviewAsync();
        }

        await Statistics.LoadAsync();
        await Profile.RefreshAsync();
        await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Card.Deleted"));
    }

    // ---- Cross-feature coordination ----

    private async Task OnCardActionsMutatedAsync(CardMutatedEventArgs e)
    {
        await Diary.RefreshDiaryAsync();
        await Favorites.RefreshFavoritesAsync();
        if (Diary.IsReviewSegment)
        {
            await Diary.LoadReviewAsync();
        }

        if (e.EntryDeleted)
        {
            await Statistics.LoadAsync();
            await Profile.RefreshAsync();
        }
    }

    private async void OnEditorClosed(object? sender, EventArgs e)
    {
        // The list the user returns to must reflect any edits (including
        // auto-saves that landed while the editor page was open).
        switch (SelectedTab)
        {
            case DiaryTabIndex:
                await Diary.RefreshDiaryAsync();
                break;
            case FavoritesTabIndex:
                await Favorites.RefreshFavoritesAsync();
                break;
            case ProfileTabIndex:
                await Statistics.LoadAsync();
                await Categories.LoadAsync();
                await Profile.RefreshAsync();
                break;
            case SearchTabIndex when Search.HasSearched && !string.IsNullOrWhiteSpace(Search.SearchKeyword):
                await Search.SearchAsync();
                break;
        }
    }

    private async void OnEditorEntryCreated(object? sender, EventArgs e)
    {
        await Diary.RefreshDiaryAsync();
    }

    /// <summary>Brief on-screen confirmation for card actions (also mirrored into StatusMessage).</summary>
    private async Task ShowToastAsync(string message)
    {
        StatusMessage = message;
        var version = ++_toastVersion;
        ToastMessage = message;
        await Task.Delay(2500);
        if (_toastVersion == version)
        {
            ToastMessage = string.Empty;
        }
    }

    // ---- Shared panel/editor events (mirroring the desktop shell) ----

    private async void OnPanelEntryOpenRequested(object? sender, Guid entryId)
    {
        await Editor.OpenEntryAsync(entryId);
    }

    private async void OnCategoriesChanged(object? sender, EventArgs e)
    {
        await DiaryEditor.RefreshCategoriesAsync();
    }

    private async Task OnEntrySavedAsync(Core.Entities.DiaryEntry entry)
    {
        await Diary.RefreshDiaryAsync();
        await Favorites.RefreshFavoritesAsync();
        await Statistics.LoadAsync();
        await Categories.LoadAsync();
        StatusMessage = LocalizationService.Instance.GetString("Shell.Status.Saved");
    }

    private async Task OnEntryAutoSavedAsync(Core.Entities.DiaryEntry entry)
    {
        // Quiet refresh only: the editor page is on top, so rebuilding the
        // (invisible) lists cannot disturb typing.
        await Diary.RefreshDiaryAsync();
        await Favorites.RefreshFavoritesAsync();
        await Statistics.LoadAsync();
        await Categories.LoadAsync();
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private void OnEditorStatusChanged(object? sender, EventArgs e)
    {
        EditorStatus.Update(DiaryEditor.GetStatus());
    }
}
