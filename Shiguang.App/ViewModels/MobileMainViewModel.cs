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
    private readonly TaskCompletionSource _firstScreen = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task FirstScreenReady => _firstScreen.Task;

    private const int DiaryTabIndex = 0;
    private const int FavoritesTabIndex = 1;
    private const int SearchTabIndex = 2;
    private const int ProfileTabIndex = 3;

    private readonly PlatformCapabilityStatus _capabilityStatus;

    private readonly ISoftKeyboardService _softKeyboardService;

    private readonly IScreenProtectionService _screenProtectionService;

    private readonly IDiaryEncryptionSession? _encryptionSession;

    private readonly IExportFileService? _exportFileService;

    private readonly BookGateCoordinator _bookGate;

    private readonly Services.SyncCoordinator? _syncCoordinator;
    private readonly Services.UnifiedSyncCoordinator? _unifiedSync;

    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;

    // Remembered unlock (F1): the cold-start attempt is deferred
    // while the PIN overlay is up and runs the moment the PIN
    // passes, so the login page never flashes between PIN and
    // automatic entry (fixed order, plan §七).
    private bool _coldAttemptDeferredForPin;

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
    private bool _isAccountingOpen;

    [ObservableProperty]
    private bool _isReportOpen;

    [ObservableProperty]
    private bool _isAiChatOpen;

    [ObservableProperty]
    private string _accountingSubtitle = string.Empty;

    // In-flight background accounting prepare / subtitle refresh.
    // Open/close never await these (2026-12-23 exit-freeze): while
    // a sync merge holds the accounting gate, an awaited prepare
    // or subtitle load kept OpenAccountingCommand running, so the
    // 记账 tile stayed grey (CanExecute=false) after leaving.
    private Task? _accountingPrepareTask;
    private Task? _accountingSubtitleTask;

    /// <summary>Test seam: the background prepare round, if any.</summary>
    public Task? PendingAccountingPrepare => _accountingPrepareTask;

    /// <summary>Test seam: the background subtitle refresh, if any.</summary>
    public Task? PendingAccountingSubtitleRefresh => _accountingSubtitleTask;

    [ObservableProperty]
    private string _accountingDayCardText = string.Empty;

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

    /// <summary>C1 first-use book-creation wizard overlay (below the PIN lock overlay).</summary>
    [ObservableProperty]
    private bool _isBookSetupWizardOpen;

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
        IExportFileService? exportFileService = null,
        BookSetupWizardViewModel? bookSetupWizard = null,
        IDiaryLockCoordinator? lockCoordinator = null,
        BookLoginViewModel? bookLogin = null,
        SyncSettingsViewModel? syncSettings = null,
        Services.SyncCoordinator? syncCoordinator = null,
        AccountingViewModel? accounting = null,
        Services.UnifiedSyncCoordinator? unifiedSync = null,
        LocalReportViewModel? report = null,
        AiChatViewModel? aiChat = null)
    {
        Diary = diary;
        Diary.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MobileDiaryViewModel.IsStreamSegment))
            {
                OnPropertyChanged(nameof(ShowQuickActions));
            }
        };
        Favorites = favorites;
        Search = search;
        Editor = editor;
        CardActions = cardActions;
        Statistics = statistics;
        Categories = categories;
        Calendar = calendar;
        EditorStatus = editorStatus;
        Settings = settings;
        // Mobile settings page: edits apply instantly (mockup v2,
        // no Save button); the desktop dialog keeps Save/Cancel.
        Settings.InstantApply = true;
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
        Accounting = accounting;
        Report = report;
        AiChat = aiChat;
        SyncSettings = syncSettings;
        _syncCoordinator = syncCoordinator;
        _unifiedSync = unifiedSync;
        // Refresh-style sync button left of the 日记 segment:
        // manual three-line round, badge + spin, and the sync
        // center when sync is not set up / switched off.
        SyncButton = new SyncButtonViewModel(
            syncCoordinator,
            unifiedSync,
            LocalizationService.Instance,
            OpenSyncCenter,
            message => _ = ShowToastAsync(message),
            PostToUiThread);
        if (_syncCoordinator is not null)
        {
            _syncCoordinator.LocalDataChanged += OnSyncLocalDataChanged;
        }
        _encryptionSession = encryptionSession;
        _exportFileService = exportFileService;
        BookSetupWizard = bookSetupWizard;

        // C2 book gate (R1): feature view-models submit typed
        // unlock intents; this shell is the single subscriber, the
        // single login-page presenter and the pending-slot owner.
        _bookGate = new BookGateCoordinator(_encryptionSession, lockCoordinator);
        BookLogin = bookLogin
            ?? (_encryptionSession is null ? null : new BookLoginViewModel(_encryptionSession));
        Editor.BookUnlockRequested += SubmitBookIntent;
        CardActions.BookUnlockRequested += SubmitBookIntent;
        EntryInfo.BookUnlockRequested += SubmitBookIntent;
        Profile.BookUnlockRequested += SubmitBookIntent;
        _bookGate.PresentationRequested += () =>
        {
            if (BookLogin is not null)
            {
                _ = BookLogin.BeginRoundAsync();
            }
        };
        _bookGate.Changed += NotifyBookGateChanged;
        if (BookLogin is not null)
        {
            BookLogin.UnlockSucceeded += () => _ = OnBookLoginSucceededAsync();
            BookLogin.SubmissionStateChanged += busy =>
            {
                if (busy)
                {
                    _bookGate.BeginSubmit();
                }
                else
                {
                    _bookGate.EndSubmit();
                }
            };
        }

        if (_encryptionSession is not null)
        {
            _encryptionSession.StateChanged += OnEncryptionStateChanged;
        }

        AppLock.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppLockViewModel.IsLocked)
                or nameof(AppLockViewModel.IsInitialized))
            {
                NotifyBookGateChanged();
                if (!AppLock.IsLocked && _coldAttemptDeferredForPin)
                {
                    _coldAttemptDeferredForPin = false;
                    _ = RunDeferredColdAttemptAsync();
                }
            }
        };

        if (DiaryEncryption is not null)
        {
            DiaryEncryption.PlaintextBackupReady += async (fileName, content) => await SavePlaintextBackupAsync(fileName, content);
            DiaryEncryption.ToastRequested += message => _ = ShowToastAsync(message);
            DiaryEncryption.BookBecameReadable += () => _ = RefreshAfterBookReadableAsync();
        }

        if (BookSetupWizard is not null)
        {
            BookSetupWizard.ToastRequested += message => _ = ShowToastAsync(message);
            BookSetupWizard.Completed += async (_, _) =>
            {
                IsBookSetupWizardOpen = false;
                await Profile.RefreshAsync();
                await RefreshDiarySurfaceAsync();
            };
            BookSetupWizard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(BookSetupWizardViewModel.IsOpen)
                    && !BookSetupWizard.IsOpen)
                {
                    IsBookSetupWizardOpen = false;
                }
            };
        }

        EntryInfo.ToastRequested += message => _ = ShowToastAsync(message);
        EntryInfo.ReadingRequested += viewModel =>
        {
            EntryReading = viewModel;
            IsEntryReadingOpen = true;
            viewModel.DayCardLedgerRequested += async (_, _) =>
            {
                CloseEntryReading();
                await OpenAccountingAsync();
            };
            _ = LoadReadingDayCardAsync(viewModel);
        };
        Vault.ToastRequested += message => _ = ShowToastAsync(message);
        Vault.SshHostEditRequested += OnVaultSshHostEditRequested;
        Vault.SyncCenterRequested += (_, _) => OpenSyncCenter();
        if (Accounting is not null)
        {
            Accounting.SyncCenterRequested += (_, _) => OpenSyncCenter();
            Accounting.ReportRequested += (_, month) => _ = OpenReportAsync(month);
        }
        if (Report is not null)
        {
            Report.EntryOpenRequested += OnReportEntryOpenRequested;
        }
        if (AiChat is not null)
        {
            AiChat.EntryOpenRequested += OnAiChatEntryOpenRequested;
        }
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
        Diary.ExcerptActions.Mutated += async () => await RefreshDiarySurfaceAsync();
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
        if (Diary.Directories is { } directories)
        {
            directories.EntryOpenRequested += async (_, entryId) =>
                await Editor.OpenEntryAsync(entryId);
            directories.CreateEntryRequested += async (_, directoryId) =>
                await Editor.CreateEntryForDateAsync(
                    DateOnly.FromDateTime(DateTime.Now), directoryId: directoryId);
        }

        DiaryEditor.EntrySaved += OnEntrySavedAsync;
        DiaryEditor.EntryAutoSaved += OnEntryAutoSavedAsync;
        DiaryEditor.StatusChanged += OnEditorStatusChanged;
        DiaryEditor.DayCardLedgerRequested += async (_, _) => await OpenAccountingAsync();
        DiaryEditor.DayCardLoadRequested += async (_, _) =>
        {
            if (Accounting is not null && DiaryEditor.CurrentEntry is { } e)
                DiaryEditor.SetDayCard(await Accounting.DayCardAsync(e.DiaryDate));
        };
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

    /// <summary>记账 surface (expanding主按钮 / 我页磁贴); null in hand-built test graphs.</summary>
    public AccountingViewModel? Accounting { get; }

    /// <summary>P0 本地年报/月报 overlay （我页磁贴 / 记账统计页按钮）; null in hand-built test graphs.</summary>
    public LocalReportViewModel? Report { get; }

    /// <summary>AI 问答+整理 overlay （我页磁贴）; null in hand-built test graphs.</summary>
    public AiChatViewModel? AiChat { get; }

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

    /// <summary>WebDAV sync settings/wizard (B3), hosted in the profile tab.</summary>
    public SyncSettingsViewModel? SyncSettings { get; }

    /// <summary>Top-bar sync button (left of 日记）: tap = manual sync now.</summary>
    public SyncButtonViewModel SyncButton { get; }

    /// <summary>
    /// The diary-book management page (C1, replacing the Phase 3 B4
    /// diary-encryption sub-page), hosted by the mobile shell inside
    /// the 我的 tab's book page — book card, set / unlock / change
    /// password, close, plaintext backup. Null in hand-built test
    /// graphs without the encryption view-model.
    /// </summary>
    public DiaryEncryptionViewModel? DiaryEncryption { get; }

    /// <summary>The whole-book login page's view-model (C2); null in graphs without an encryption session.</summary>
    public BookLoginViewModel? BookLogin { get; }

    /// <summary>The shell's book gate: state machine + single pending intent (C2 R1–R3).</summary>
    public BookGateCoordinator BookGate => _bookGate;

    public BookGateState BookGateState => _bookGate.State;

    /// <summary>
    /// The login page shows exactly while a round is presenting and
    /// the book is locked (R3.2: never during Locking/Deferred,
    /// never before initialization). The PIN overlay sits above it,
    /// so a queued round reveals nothing until the PIN passes (R7).
    /// </summary>
    public bool IsBookLoginVisible =>
        _bookGate.IsPresenting && _bookGate.State == BookGateState.Locked;

    /// <summary>Fail-closed loading state for book tabs before PIN/session initialization finishes (R3.3).</summary>
    public bool ShowBookLoading =>
        _bookGate.State == BookGateState.Unknown && SelectedTab != ProfileTabIndex;

    /// <summary>Book content may render (no encryption, unlocked, or lock deferred/locking with content still legitimately in memory).</summary>
    public bool ShowBookContent => _bookGate.State is
        BookGateState.NoEncryption or BookGateState.Unlocked
        or BookGateState.Deferred or BookGateState.Locking;

    public bool ShowDiaryTabContent => IsDiaryTab && ShowBookContent;

    public bool ShowFavoritesTabContent => IsFavoritesTab && ShowBookContent;

    public bool ShowSearchTabContent => IsSearchTab && ShowBookContent;

    /// <summary>Diary surfaces may (re)load decrypted data right now.</summary>
    private bool CanLoadBookSurfaces => _bookGate.State is
        BookGateState.NoEncryption or BookGateState.Unlocked or BookGateState.Deferred;

    private void NotifyBookGateChanged()
    {
        OnPropertyChanged(nameof(BookGateState));
        OnPropertyChanged(nameof(IsBookLoginVisible));
        OnPropertyChanged(nameof(ShowBookLoading));
        OnPropertyChanged(nameof(ShowBookContent));
        OnPropertyChanged(nameof(ShowDiaryTabContent));
        OnPropertyChanged(nameof(ShowFavoritesTabContent));
        OnPropertyChanged(nameof(ShowSearchTabContent));
        OnPropertyChanged(nameof(ShowQuickActions));
    }

    /// <summary>
    /// The first-use book-creation wizard (C1), hosted as a full-screen
    /// overlay below the PIN lock. Null in hand-built test graphs.
    /// </summary>
    public BookSetupWizardViewModel? BookSetupWizard { get; }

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
    public IReadOnlyList<int> AutoSaveIntervalOptions { get; } = [5, 10, 30, 60];

    /// <summary>Raised when the diary stream should scroll the group of a month into view (calendar jump / archive jump).</summary>
    public event EventHandler<DateOnly>? ScrollToMonthRequested;

    /// <summary>Raised when the diary stream should scroll back to the very top （回到今天）.</summary>
    public event EventHandler? ScrollToTopRequested;

    public bool IsDiaryTab => SelectedTab == DiaryTabIndex;

    public bool IsFavoritesTab => SelectedTab == FavoritesTabIndex;

    public bool IsSearchTab => SelectedTab == SearchTabIndex;

    public bool IsProfileTab => SelectedTab == ProfileTabIndex;

    /// <summary>
    /// The always-visible quick actions （记一笔 over 写日记， mockup B
    /// 2026-12-24) show only on the diary stream — the diary home.
    /// Favorites / search / profile and the 目录 / 回顾 segments are
    /// browse surfaces; the two create entries live one tap away on
    /// the stream and never cover those lists. Never over the editor
    /// or info pages either.
    /// </summary>
    public bool ShowQuickActions => !IsBookSetupWizardOpen && !IsBookLoginVisible && ShowBookContent && !Editor.IsEditorOpen && !IsEntryInfoOpen && !IsExcerptDetailOpen && !IsEntryReadingOpen && !IsVaultOpen && !IsAccountingOpen && !IsReportOpen && !IsAiChatOpen && !IsServersOpen && !IsTerminalOpen && !IsReaderOpen && !Profile.IsSubPageOpen && IsDiaryTab && Diary.IsStreamSegment;

    /// <summary>
    /// The bottom tab bar hides while the editor page is open (eDiary's editor
    /// is full-screen too). With adjustResize the keyboard would otherwise
    /// push the tab bar up above itself, stacked under the editor's insert
    /// bar. It comes back as soon as the editor closes. The entry info page
    /// is full-screen as well and hides it too.
    /// </summary>
    public bool ShowTabBar => !IsBookSetupWizardOpen && !Editor.IsEditorOpen && !IsEntryInfoOpen && !IsExcerptDetailOpen && !IsEntryReadingOpen && !IsVaultOpen && !IsAccountingOpen && !IsReportOpen && !IsAiChatOpen && !IsServersOpen && !IsTerminalOpen && !IsReaderOpen;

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
        OnPropertyChanged(nameof(ShowQuickActions));
        GuardSelectedTab(value);
        NotifyBookGateChanged();
        if (value == DiaryTabIndex
            && _bookGate.State != BookGateState.Locked)
        {
            _ = Diary.RefreshDirectoryBuiltinStateAsync();
        }
    }

    /// <summary>
    /// The central route guard (C2 R5.1): every path that lands on
    /// a tab — tab commands, direct SelectedTab assignment, deep
    /// links, statistics jumps — funnels through the property
    /// change, so the guard lives here and nowhere else. Entering a
    /// book tab while locked presents the login page (every locked
    /// entry, not just the first); switching between book tabs only
    /// retargets the desired tab; switching to the profile tab
    /// cancels the pending intent (R5.2). The desired tab is the
    /// navigation intent itself — the login page is shell state,
    /// not a fifth tab.
    /// </summary>
    private void GuardSelectedTab(int value)
    {
        if (value == ProfileTabIndex)
        {
            if (_bookGate.IsPresenting)
            {
                _bookGate.Cancel();
                BookLogin?.CancelRound();
            }

            return;
        }

        _encryptionSession?.Touch();
        if (_bookGate.State != BookGateState.Locked)
        {
            return;
        }

        if (_bookGate.IsPresenting)
        {
            _bookGate.UpdateDesiredTab(value);
        }
        else
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.ShowBookTab, SourceForTab(value), TargetTab: value));
        }
    }

    private static BookUnlockSource SourceForTab(int tab) => tab switch
    {
        FavoritesTabIndex => BookUnlockSource.FavoritesTab,
        SearchTabIndex => BookUnlockSource.SearchTab,
        ProfileTabIndex => BookUnlockSource.ProfileTab,
        _ => BookUnlockSource.DiaryTab,
    };

    partial void OnIsEntryInfoOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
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

    [RelayCommand]
    private void HideEditorKeyboard() => _softKeyboardService.HideKeyboard();

    partial void OnToastMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasToast));
    }

    partial void OnIsVaultOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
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
        OnPropertyChanged(nameof(ShowQuickActions));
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

    partial void OnIsReportOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
        OnPropertyChanged(nameof(ShowTabBar));
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsAiChatOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
        OnPropertyChanged(nameof(ShowTabBar));
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsReaderOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
        OnPropertyChanged(nameof(ShowTabBar));
    }

    partial void OnIsExcerptDetailOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
        OnPropertyChanged(nameof(ShowTabBar));
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsEntryReadingOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
        OnPropertyChanged(nameof(ShowTabBar));
    }

    [RelayCommand]
    private void CloseEntryReading()
    {
        IsEntryReadingOpen = false;
    }

    partial void OnIsBookSetupWizardOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
        OnPropertyChanged(nameof(ShowTabBar));
        if (value)
        {
            _softKeyboardService.HideKeyboard();
        }
    }

    partial void OnIsTerminalOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowQuickActions));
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

    // ---- Accounting overlay （记账 MVP) ----

    [RelayCommand]
    private Task OpenAccountingAsync()
    {
        if (Accounting is null)
        {
            return Task.CompletedTask;
        }

        if (!ShowBookContent)
        {
            // 快记先解锁 / 锁定零金额: route through the book gate;
            // the intent replays after unlock.
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenAccounting, BookUnlockSource.ProfileTab));
            return Task.CompletedTask;
        }

        IsAccountingOpen = true;
        // Show the page immediately and prepare in the background:
        // PrepareAsync's reload queues on the accounting gate
        // behind any running sync merge, and awaiting it here kept
        // this command executing (tile grey, reopen blocked) for
        // the whole merge. A still-running prepare is reused — it
        // loads the latest state when the gate frees.
        if (_accountingPrepareTask is not { IsCompleted: false })
        {
            _accountingPrepareTask = PrepareAccountingInBackgroundAsync();
        }

        RefreshAccountingSubtitleFromSnapshot();
        return Task.CompletedTask;
    }

    private async Task PrepareAccountingInBackgroundAsync()
    {
        try
        {
            await Accounting!.PrepareAsync();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.PrepareAccounting", ex);
        }
        finally
        {
            // The snapshot just landed (or the book locked): the
            // tile subtitle follows it without another load.
            PostToUiThread(RefreshAccountingSubtitleFromSnapshot);
        }
    }

    /// <summary>
    /// Subtitle from the loaded snapshot only — never a store load.
    /// No snapshot yet: refresh in the background so the subtitle
    /// still lands eventually, without blocking open/close/tab.
    /// </summary>
    private void RefreshAccountingSubtitleFromSnapshot()
    {
        if (Accounting is null)
        {
            return;
        }

        if (Accounting.TryProfileSubtitleFromSnapshot() is { } subtitle)
        {
            AccountingSubtitle = subtitle;
        }
        else if (_accountingSubtitleTask is not { IsCompleted: false })
        {
            _accountingSubtitleTask = RefreshAccountingSubtitleInBackgroundAsync();
        }
    }

    private async Task RefreshAccountingSubtitleInBackgroundAsync()
    {
        try
        {
            var subtitle = await Accounting!.ProfileSubtitleAsync();
            PostToUiThread(() => AccountingSubtitle = subtitle);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.RefreshAccountingSubtitle", ex);
        }
    }

    [RelayCommand]
    private Task OpenAccountingQuickAsync()
    {
        if (Accounting is null)
        {
            return Task.CompletedTask;
        }

        if (!ShowBookContent)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenAccountingQuick, SourceForTab(SelectedTab),
                TargetTab: SelectedTab));
            return Task.CompletedTask;
        }

        IsAccountingOpen = true;
        // Same gate reasoning as OpenAccountingAsync: the sheet
        // shows now, its prepare loads in the background.
        _ = OpenAccountingQuickInBackgroundAsync();
        return Task.CompletedTask;
    }

    private async Task OpenAccountingQuickInBackgroundAsync()
    {
        try
        {
            await Accounting!.OpenQuickAsync();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.OpenAccountingQuick", ex);
        }
    }

    /// <summary>
    /// Marshals service-event handlers onto the UI context
    /// captured at construction (sync events fire off-thread;
    /// PR #71 pattern). Inline when no context was captured
    /// (unit tests).
    /// </summary>
    private void PostToUiThread(Action action)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => action(), null);
        }
        else if (_uiContext is null
                 && Avalonia.Application.Current is not null
                 && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            // Android resolves MobileMainViewModel off the UI thread to
            // avoid blocking/black-screening startup; fall back to the
            // Avalonia UI dispatcher when no sync context was captured.
            Avalonia.Threading.Dispatcher.UIThread.Post(action);
        }
        else
        {
            action();
        }
    }

    /// <summary>Accounting/vault panels jump here: close overlays, land on 我 → 同步 (the single entry).</summary>
    private void OpenSyncCenter()
    {
        IsReportOpen = false;
        IsAiChatOpen = false;
        IsAccountingOpen = false;
        IsVaultOpen = false;
        SelectedTab = ProfileTabIndex;
        Profile.OpenSyncCenter();
    }

    private async Task InitializeSyncAsync()
    {
        if (_unifiedSync is not null)
        {
            await _unifiedSync.InitializeAsync();
        }

        if (_syncCoordinator is not null)
        {
            await _syncCoordinator.InitializeAsync();
        }
    }

    // Synchronous on purpose: leaving must complete immediately
    // even while a sync merge holds the accounting gate — the
    // old awaited subtitle load was the exit freeze itself.
    [RelayCommand]
    private void CloseAccounting()
    {
        IsAccountingOpen = false;
        RefreshAccountingSubtitleFromSnapshot();
    }

    // ---- Local report overlay (P0 年报/月报) ----

    [RelayCommand]
    private async Task OpenReportAsync() => await OpenReportAsync(null);

    private async Task OpenReportAsync(string? presetMonth)
    {
        if (Report is null)
        {
            return;
        }

        if (!ShowBookContent)
        {
            // Locked = zero amounts / no diary facts: route
            // through the book gate; the intent replays after unlock.
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenReport, BookUnlockSource.ProfileTab));
            return;
        }

        IsReportOpen = true;
        await Report.PrepareAsync(presetMonth);
    }

    [RelayCommand]
    private void CloseReport() => IsReportOpen = false;

    private async void OnReportEntryOpenRequested(object? sender, Guid entryId)
    {
        // 大事记 tap: leave the report (and accounting under it)
        // and open the entry in the editor, the statistics
        // on-this-day path.
        IsReportOpen = false;
        IsAccountingOpen = false;
        SelectedTab = DiaryTabIndex;
        await Editor.OpenEntryAsync(entryId);
    }

    // ---- AI Q&A + organize overlay ----

    [RelayCommand]
    private async Task OpenAiChatAsync()
    {
        if (AiChat is null)
        {
            return;
        }

        if (!ShowBookContent)
        {
            // Locked = AI unavailable: route through the book
            // gate; the intent replays after unlock.
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenAiChat, BookUnlockSource.ProfileTab));
            return;
        }

        IsAiChatOpen = true;
        await AiChat.PrepareAsync();
    }

    [RelayCommand]
    private void CloseAiChat() => IsAiChatOpen = false;

    private async void OnAiChatEntryOpenRequested(object? sender, Guid entryId)
    {
        IsAiChatOpen = false;
        SelectedTab = DiaryTabIndex;
        await Editor.OpenEntryAsync(entryId);
    }

    /// <summary>
    /// Non-blocking subtitle refresh: snapshot value immediately,
    /// full load only in the background when nothing is loaded
    /// yet. Never queues the caller behind the accounting gate.
    /// </summary>
    public Task RefreshAccountingSubtitleAsync()
    {
        RefreshAccountingSubtitleFromSnapshot();
        return Task.CompletedTask;
    }

    private async Task LoadReadingDayCardAsync(ReadingViewModel viewModel)
    {
        if (Accounting is not null)
        {
            viewModel.SetDayCard(await Accounting.DayCardAsync(viewModel.DiaryDate));
        }
    }

    /// <summary>日记「这一天」消费卡 refresh for the entry-info date.</summary>
    public async Task RefreshAccountingDayCardAsync(DateOnly date)
    {
        AccountingDayCardText = Accounting is null
            ? string.Empty
            : await Accounting.DayCardTextAsync(date) ?? string.Empty;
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
        if (!CanLoadBookSurfaces)
        {
            return;
        }

        ExcerptDetail.Load(card.Excerpt);
        IsExcerptDetailOpen = true;
    }

    [RelayCommand]
    private async Task CloseExcerptDetailAsync()
    {
        await CloseExcerptDetailCoreAsync();
        await RefreshDiarySurfaceAsync();
    }

    private async Task CloseExcerptDetailCoreAsync()
    {
        await ExcerptDetail.FlushNoteAsync();
        IsExcerptDetailOpen = false;
    }

    private async Task OnExcerptDetailDeletedAsync()
    {
        IsExcerptDetailOpen = false;
        await RefreshDiarySurfaceAsync();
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
            _ = Reader.LoadAsync();
            IsReadingOpen = true;
            await ReaderSession.OpenBookAsync(excerpt.BookId);
            await ReaderSession.JumpToExcerptAsync(excerpt);
            await RefreshDiarySurfaceAsync();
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
    /// Returns false only on a top-level tab with nothing open,
    /// leaving the platform default (leaving the app) untouched.
    /// Every second/third-level page is in this walk (2026-12-20
    /// ruling): inner sheets/sub-pages first, then the page
    /// itself, including the diary editor (its Back command, the
    /// same path as ✓) and the 我的 sub-pages.
    /// </summary>
    public bool HandleBackRequested()
    {
        // Exit-chain markers (B2 fix round 4, CrashLog → startup.log,
        // mirrored into Downloads/ShiguangLogs): entry state and the
        // handled result, so a device log can separate "the press
        // never reached the shell" from "the shell declined".
        CrashLog.Step(
            $"shell-back: dispatch entered (terminal={IsTerminalOpen}, reading={IsReadingOpen}, reader={IsReaderOpen}, servers={IsServersOpen}, vault={IsVaultOpen}, accounting={IsAccountingOpen}, entryInfo={IsEntryInfoOpen}, editor={Editor.IsEditorOpen}, profilePage={Profile.CurrentPage}, tab={SelectedTab})");
        var handled = HandleBackRequestedCore();
        if (!handled && !IsBookSetupWizardOpen
            && ShouldConsumeRepeatBack(_lastHandledBackTick, Environment.TickCount64))
        {
            // Anti-double-exit (2026-12-24 device): the swipe
            // that closed the editor was followed immediately by
            // another — queued behind the old blocking discard —
            // which landed on the top-level tab and left the
            // app. A decline within 600 ms of a handled back is
            // consumed once; a deliberate later back still exits.
            handled = true;
            CrashLog.Step("shell-back: repeat-back consumed (anti-double-exit)");
        }

        if (handled)
        {
            _lastHandledBackTick = Environment.TickCount64;
        }

        CrashLog.Step($"shell-back: dispatch handled={handled}");
        return handled;
    }

    private long _lastHandledBackTick;

    /// <summary>Repeat-back window: a declining press this soon after a handled one is consumed.</summary>
    internal const long RepeatBackConsumeWindowMs = 600;

    internal static bool ShouldConsumeRepeatBack(long lastHandledTick, long nowTick) =>
        lastHandledTick != 0
        && nowTick - lastHandledTick >= 0
        && nowTick - lastHandledTick < RepeatBackConsumeWindowMs;

    /// <summary>Test hook: age the last-handled-back stamp past the consume window.</summary>
    public void AgeLastHandledBackForTests(long milliseconds) =>
        _lastHandledBackTick -= milliseconds;

    private bool HandleBackRequestedCore()
    {
        // PIN overlay is topmost (R5.2/R7): back never dismisses it
        // and never reveals what is underneath.
        if (AppLock.IsLocked)
        {
            return true;
        }

        if (IsBookSetupWizardOpen)
        {
            // Step back inside the wizard first (join sub-pages,
            // then create/join back to the choice). On the choice
            // step there is no skip and no guest mode: decline the
            // press so the system leaves the app, with the wizard
            // still open for the next launch.
            return BookSetupWizard is not null && BookSetupWizard.TryHandleBack();
        }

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

        // Feature overlays: inner sub-pages first (edit/detail/
        // generator, quick entry, stats), then the overlay itself.
        if (IsServersOpen)
        {
            if (!Servers.TryHandleBack())
            {
                CloseServers();
            }

            return true;
        }

        if (IsVaultOpen)
        {
            if (!Vault.TryHandleBack())
            {
                CloseVault();
            }

            return true;
        }

        if (IsAiChatOpen)
        {
            // AI root page: back first dismisses the L2 send
            // preview, then closes the page to the profile tab.
            if (AiChat is null || !AiChat.TryHandleBack())
            {
                IsAiChatOpen = false;
            }

            return true;
        }

        if (IsReportOpen)
        {
            // Report root page: back closes it, landing back on
            // accounting when it was opened from there, else on
            // the profile tab.
            IsReportOpen = false;
            return true;
        }

        if (IsAccountingOpen)
        {
            if (Accounting is null || !Accounting.TryHandleBack())
            {
                CloseAccounting();
            }

            return true;
        }

        if (IsEntryReadingOpen)
        {
            CloseEntryReading();
            return true;
        }

        if (IsExcerptDetailOpen)
        {
            if (!ExcerptDetail.TryHandleBack())
            {
                // Same close path as the page's own 返回 button
                // (note flush included).
                _ = CloseExcerptDetailAsync();
            }

            return true;
        }

        if (IsEntryInfoOpen)
        {
            // Selection sheets first, then the info page itself —
            // which lands back on the editor when it was opened
            // from there (ShowEditorPage), else on the list.
            if (!EntryInfo.TryHandleBack())
            {
                CloseEntryInfo();
            }

            return true;
        }

        // Editor page already closing (blank-draft discard still
        // landing behind the list): consume — a repeat swipe in
        // this window is the same gesture intent, not an exit.
        if (Editor.IsClosing)
        {
            return true;
        }

        // Editor inner layers (meta sheet / history / template
        // sheet), then the editor page through the same Back
        // command as its ✓ button — auto-save has already run,
        // so system back must not exit the app from here.
        if (Editor.TryHandleBack())
        {
            return true;
        }

        if (Editor.IsEditorOpen)
        {
            Editor.BackCommand.Execute(null);
            return true;
        }

        // Sheets over the tab surfaces.
        if (CardActions.TryHandleBack() || Diary.TryHandleBack())
        {
            return true;
        }

        if (IsCalendarOpen)
        {
            IsCalendarOpen = false;
            return true;
        }

        if (IsMoreSheetOpen)
        {
            IsMoreSheetOpen = false;
            return true;
        }

        // Whole-book login page (R5.2): back cancels the pending
        // intent and lands on the profile tab (or stays there when
        // the round started from profile) — it never reveals the
        // desired book tab's content.
        if (IsBookLoginVisible)
        {
            _bookGate.Cancel();
            BookLogin?.CancelRound();
            if (SelectedTab != ProfileTabIndex)
            {
                SelectedTab = ProfileTabIndex;
            }

            return true;
        }

        // 我的 tab sub-pages （设置/日记本/备份/应用锁/外观/关于/
        // 同步中心/昵称/回收站）: inner layers first, then back to
        // the profile home. Guarded to the profile tab so a stale
        // sub-page state never swallows back on another tab.
        if (IsProfileTab && Profile.IsSubPageOpen)
        {
            var innerHandled = Profile.CurrentPage switch
            {
                MobileProfilePage.Settings => Settings.TryHandleBack(),
                MobileProfilePage.Book => DiaryEncryption?.TryHandleBack() ?? false,
                MobileProfilePage.AppLock => AppLock.TryHandleBack(),
                // Factory reset lives at the About page foot now
                // (settings is one screen, mockup v2), so its
                // confirm state also gets first claim on back here.
                MobileProfilePage.About => About.TryHandleBack() || Settings.TryHandleBack(),
                MobileProfilePage.SyncInfo => SyncSettings?.TryHandleBack() ?? false,
                MobileProfilePage.RecycleBin => RecycleBin.TryHandleBack(),
                _ => false,
            };
            if (!innerHandled)
            {
                Profile.BackCommand.Execute(null);
            }

            return true;
        }

        // A top-level tab with nothing open: decline, so the
        // platform default (leaving the app) applies.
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
        if (e.PropertyName == nameof(MobileEditorSessionViewModel.IsTemplateSheetOpen)
            && Editor.IsTemplateSheetOpen)
        {
            // The sheet is the reaction to the FAB tap; the
            // expanded 写日记/记一笔 buttons must not stay up
            // behind it (they also read as "tap did nothing"
            // when the sheet was slow to appear).
            }

        if (e.PropertyName == nameof(MobileEditorSessionViewModel.IsEditorOpen))
        {
            OnPropertyChanged(nameof(ShowQuickActions));
            OnPropertyChanged(nameof(ShowTabBar));
            OnPropertyChanged(nameof(ShowEditorPage));
            if (Editor.IsEditorOpen)
            {
                // Editing session: sync stays silent until exit.
                _syncCoordinator?.SetEditingSession(true);
            }
            else
            {
                // Leaving the editor: if the keyboard is still up (the
                // user never tapped into the text, or a sheet flow closed
                // the page), it would linger over the list underneath.
                _softKeyboardService.HideKeyboard();
                if (_syncCoordinator is not null)
                {
                    _ = WaitForSaveThenNotifyEditorExitedAsync();
                }
            }
        }
    }

    // ---- Book gate (C2) ----

    /// <summary>
    /// Single entry for every typed unlock intent (R1). Intents
    /// arriving before initialization finishes (deep link) queue in
    /// the pending slot; intents arriving while readable are stale
    /// and dropped. The source tab is stamped here, by the shell
    /// that knows it, when the submitter could not.
    /// </summary>
    public void SubmitBookIntent(BookUnlockIntent intent)
    {
        if (_bookGate.State is BookGateState.NoEncryption or BookGateState.Unlocked
            or BookGateState.Deferred or BookGateState.Locking)
        {
            return;
        }

        if (intent.TargetTab is null && intent.Source != BookUnlockSource.ProfileTab)
        {
            intent = intent with { TargetTab = SelectedTab };
        }

        _bookGate.Submit(intent);
    }

    /// <summary>Backgrounding cancels the pending intent (R2.3); the session's own background clock runs in App.</summary>
    public void NotifyBackgrounded()
    {
        _bookGate.Cancel();
        BookLogin?.CancelRound();
        // App-close sync trigger (best effort before the
        // background lock clock runs out).
        if (_syncCoordinator is not null)
        {
            _syncCoordinator.NotifyBackgrounded();
            _ = WaitForSaveThenNotifyAppCloseAsync();
        }
    }

    private async Task WaitForSaveThenNotifyEditorExitedAsync()
    {
        try
        {
            await Editor.DiaryEditor.WaitForPendingSavesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash("MobileMainViewModel.WaitForSaveThenNotifyEditorExitedAsync", ex);
        }

        if (_syncCoordinator is not null)
        {
            await _syncCoordinator.NotifyEditorExitedAsync().ConfigureAwait(false);
        }
    }

    private async Task WaitForSaveThenNotifyAppCloseAsync()
    {
        try
        {
            await Editor.DiaryEditor.WaitForPendingSavesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash("MobileMainViewModel.WaitForSaveThenNotifyAppCloseAsync", ex);
        }

        if (_syncCoordinator is not null)
        {
            await _syncCoordinator.NotifyAppCloseAsync().ConfigureAwait(false);
        }
    }

    private void OnEncryptionStateChanged(object? sender, EventArgs e)
    {
        PostToUiThread(() =>
        {
            if (_encryptionSession is null)
            {
                return;
            }

            if (_encryptionSession.IsUnlocked)
            {
                Profile.RefreshStatisticsVisibility();
                NotifyBookGateChanged();
                return;
            }

            if (!_encryptionSession.HasEncryption)
            {
                // Encryption was closed: pending dies, surfaces refresh
                // through the management page's explicit signal.
                _bookGate.Cancel();
                BookLogin?.CancelRound();
                Profile.RefreshStatisticsVisibility();
                NotifyBookGateChanged();
                return;
            }

            // The book just locked (R2.3/R4): any pending intent dies
            // with the round, every diary-derived surface is cleared
            // from memory, and a user standing on a book tab gets the
            // login page. A deferred lock never reaches here — the
            // session is still unlocked then (R6.1).
            _bookGate.Cancel();
            BookLogin?.CancelRound();
            ClearDiaryDerivedState();
            Profile.RefreshStatisticsVisibility();
            NotifyBookGateChanged();
            if (_bookGate.State == BookGateState.Locked && SelectedTab != ProfileTabIndex)
            {
                SubmitBookIntent(new BookUnlockIntent(
                    BookUnlockIntentKind.ShowBookTab, SourceForTab(SelectedTab),
                    TargetTab: SelectedTab));
            }
        });
    }

    /// <summary>
    /// R4 cleanup清单： diary stream / archive / review / excerpt
    /// cards, favorites, search keyword+results, statistics and
    /// on-this-day, excerpt detail, entry info, card-action sheet,
    /// calendar/more sheets, editor page and sheets, recycle-bin
    /// items and profile statistics — cleared or closed, never
    /// merely covered by the login page.
    /// </summary>
    private void ClearDiaryDerivedState()
    {
        Diary.ClearForLock();
        Favorites.ClearForLock();
        Search.ClearForLock();
        Statistics.ClearForLock();
        Calendar.ClearForLock();
        CardActions.ClearForLock();
        EntryInfo.ClearForLock();
        ExcerptDetail.ClearForLock();
        RecycleBin.ClearForLock();
        Editor.ClearForLock();
        EntryReading = null;
        IsEntryInfoOpen = false;
        IsEntryReadingOpen = false;
        IsExcerptDetailOpen = false;
        IsCalendarOpen = false;
        IsMoreSheetOpen = false;
        Profile.ClearDiaryStatistics();
        Accounting?.ClearForLock();
        IsAccountingOpen = false;
        Report?.ClearForLock();
        IsReportOpen = false;
        AiChat?.ClearForLock();
        IsAiChatOpen = false;
        AccountingDayCardText = string.Empty;
        _ = RefreshAccountingSubtitleAsync();
        if (Profile.CurrentPage == MobileProfilePage.RecycleBin)
        {
            Profile.GoToPage(MobileProfilePage.Home);
        }
    }

    /// <summary>
    /// Explicit login success (R2.5): consume the pending intent
    /// first, refresh every diary surface to its decrypted state,
    /// only then reveal content and execute the intent. A refresh
    /// or execution failure reports and stops — no re-lock, no
    /// automatic retry (R2.3).
    /// </summary>
    private async Task OnBookLoginSucceededAsync()
    {
        var pending = _bookGate.ConsumePending();
        // FTS rebuild / bulk job wait for the reveal.
        DiaryEncryption?.NotifyUnlockedFromBookLogin(deferBackgroundJobs: true);
        try
        {
            // First screen only: the diary stream from one metadata
            // snapshot (first-screen snippets hydrated, the rest
            // lazy). The login page closes on this, not on every
            // surface (unlock-performance fix).
            var snapshot = await Diary.FetchSnapshotAsync();
            await Diary.RefreshDiaryAsync(snapshot);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.OnBookLoginSucceededAsync refresh", ex);
            NotifyBookGateChanged();
            ReleaseAfterUnlockReveal();
            await ShowToastAsync(LocalizationService.Instance.GetString("Book.Login.RefreshFailed"));
            return;
        }

        NotifyBookGateChanged();
        ReleaseAfterUnlockReveal();
        QueueSurfaceRefresh(full: false);
        if (pending is null)
        {
            return;
        }

        try
        {
            await ExecutePendingIntentAsync(pending);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.ExecutePendingIntentAsync", ex);
            await ShowToastAsync(LocalizationService.Instance.GetString("Book.Login.RefreshFailed"));
        }
    }

    /// <summary>Management-page unlock / setup / close made the book readable: refresh, no pending to execute.</summary>
    private async Task RefreshAfterBookReadableAsync()
    {
        try
        {
            var snapshot = await Diary.FetchSnapshotAsync();
            await Diary.RefreshDiaryAsync(snapshot);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.RefreshAfterBookReadableAsync", ex);
        }

        NotifyBookGateChanged();
        ReleaseAfterUnlockReveal();
        QueueSurfaceRefresh(full: false);
    }

    /// <summary>
    /// First screen revealed: start what unlock deferred — FTS
    /// rebuild and the unlock-resume sync round.
    /// </summary>
    private void ReleaseAfterUnlockReveal()
    {
        DiaryEncryption?.ReleaseDeferredBackgroundJobs();
        _syncCoordinator?.ReleaseUnlockSyncGate();
    }

    /// <summary>
    /// Remaining surfaces from one shared metadata snapshot; the
    /// diary stream itself only reloads on a full (sync-triggered)
    /// refresh so the post-unlock backfill never rebuilds the stream
    /// under the user's finger.
    /// </summary>
    private async Task RefreshBookSurfacesAsync(bool includeStream = true)
    {
        var snapshot = await Diary.FetchSnapshotAsync();
        if (includeStream)
        {
            await Diary.RefreshDiaryAsync(snapshot);
        }

        await Favorites.RefreshFavoritesAsync();
        if (Diary.IsReviewSegment)
        {
            await Diary.LoadReviewAsync();
        }

        await Statistics.LoadAsync(snapshot);
        await Categories.LoadAsync();
        await Profile.RefreshAsync(snapshot);
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private bool _surfaceRefreshRunning;
    private bool _surfaceRefreshQueued;
    private bool _surfaceRefreshQueuedFull;

    /// <summary>
    /// A sync round / join applied remote changes locally: reload
    /// diary surfaces (stream, statistics, category counts,
    /// profile totals) instead of leaving pre-sync values.
    /// Fires off the UI thread; coalesced with the post-unlock
    /// background backfill like the desktop shell, so a pull landing
    /// during backfill queues at most one extra full refresh instead
    /// of starting a competing one.
    /// </summary>
    private void OnSyncLocalDataChanged(object? sender, EventArgs e)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => OnSyncLocalDataChanged(sender, e), null);
            return;
        }

        if (_uiContext is null
            && Avalonia.Application.Current is not null
            && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OnSyncLocalDataChanged(sender, e));
            return;
        }

        if (!CanLoadBookSurfaces)
        {
            return;
        }

        QueueSurfaceRefresh(full: true);
    }

    private void QueueSurfaceRefresh(bool full)
    {
        if (_surfaceRefreshRunning)
        {
            _surfaceRefreshQueued = true;
            _surfaceRefreshQueuedFull |= full;
            return;
        }

        _ = RunSurfaceRefreshLoopAsync(full);
    }

    private async Task RunSurfaceRefreshLoopAsync(bool full)
    {
        _surfaceRefreshRunning = true;
        try
        {
            while (true)
            {
                _surfaceRefreshQueued = false;
                _surfaceRefreshQueuedFull = false;
                if (CanLoadBookSurfaces)
                {
                    await RefreshBookSurfacesAsync(includeStream: full);
                }

                if (!_surfaceRefreshQueued)
                {
                    break;
                }

                full = _surfaceRefreshQueuedFull;
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.RunSurfaceRefreshLoopAsync", ex);
        }
        finally
        {
            _surfaceRefreshRunning = false;
        }
    }

    private async Task ExecutePendingIntentAsync(BookUnlockIntent intent)
    {
        switch (intent.Kind)
        {
            case BookUnlockIntentKind.ShowBookTab:
                if (intent.TargetTab is { } tab && tab != ProfileTabIndex)
                {
                    SelectedTab = tab;
                }

                break;
            case BookUnlockIntentKind.OpenEntry when intent.EntryId is { } openId:
                SelectedTab = intent.TargetTab ?? DiaryTabIndex;
                await Editor.OpenEntryAsync(openId);
                break;
            case BookUnlockIntentKind.OpenEntryInfo when intent.EntryId is { } infoId:
                SelectedTab = intent.TargetTab ?? DiaryTabIndex;
                await OpenEntryInfoAsync(infoId, viaEditor: false);
                break;
            case BookUnlockIntentKind.ReadEntry when intent.EntryId is { } readId:
                SelectedTab = DiaryTabIndex;
                await OpenEntryInfoAsync(readId, viaEditor: false);
                if (IsEntryInfoOpen)
                {
                    EntryInfo.OpenReadingCommand.Execute(null);
                }

                break;
            case BookUnlockIntentKind.CreateEntry when intent.Date is { } date:
                SelectedTab = intent.TargetTab ?? DiaryTabIndex;
                if (intent.TemplateContent is null)
                {
                    // Direct create (default template or blank) —
                    // no template picker page before the editor.
                    await Editor.CreateDirectEntryForDateAsync(date);
                }
                else
                {
                    await Editor.CreateEntryForDateAsync(date, intent.TemplateContent, intent.EditorMode);
                }

                break;
            case BookUnlockIntentKind.DeepLinkReview:
                SelectedTab = DiaryTabIndex;
                await Diary.GoToReviewSegmentAsync();
                break;
            case BookUnlockIntentKind.OpenAccounting:
                await OpenAccountingAsync();
                break;
            case BookUnlockIntentKind.OpenAccountingQuick:
                await OpenAccountingQuickAsync();
                break;
            case BookUnlockIntentKind.OpenReport:
                await OpenReportAsync();
                break;
            case BookUnlockIntentKind.OpenAiChat:
                await OpenAiChatAsync();
                break;
            case BookUnlockIntentKind.OpenRecycleBin:
                SelectedTab = ProfileTabIndex;
                Profile.GoToPage(MobileProfilePage.RecycleBin);
                await RecycleBin.RefreshAsync();
                break;
            case BookUnlockIntentKind.ReturnToBookManagement:
            case BookUnlockIntentKind.ChangePassword:
            case BookUnlockIntentKind.CloseEncryption:
                // R2.2: management actions never auto-execute; the
                // user lands on the management page and acts there.
                SelectedTab = ProfileTabIndex;
                Profile.GoToPage(MobileProfilePage.Book);
                if (DiaryEncryption is not null)
                {
                    await DiaryEncryption.PrepareAsync();
                }

                break;
            case BookUnlockIntentKind.WholeBookBackup:
                SelectedTab = ProfileTabIndex;
                Profile.GoToPage(MobileProfilePage.Backup);
                await ShowToastAsync(LocalizationService.Instance.GetString("Book.Login.Reconfirm"));
                break;
            case BookUnlockIntentKind.ExportEntry:
            case BookUnlockIntentKind.ShareEntry when intent.Source == BookUnlockSource.EntryInfo:
                // External side effect: back to the source context,
                // the user confirms again (R2.2).
                if (intent.EntryId is { } exportId)
                {
                    SelectedTab = DiaryTabIndex;
                    await OpenEntryInfoAsync(exportId, viaEditor: false);
                }

                await ShowToastAsync(LocalizationService.Instance.GetString("Book.Login.Reconfirm"));
                break;
            case BookUnlockIntentKind.CopyEntry:
            case BookUnlockIntentKind.ShareEntry:
                SelectedTab = intent.TargetTab ?? DiaryTabIndex;
                await ShowToastAsync(LocalizationService.Instance.GetString("Book.Login.Reconfirm"));
                break;
        }
    }

    // Refresh helpers: diary surfaces never (re)load while the book
    // is locked or initialization is unfinished — a stray refresh
    // must not repopulate plaintext under the login page (R4/R5).
    private async Task RefreshDiarySurfaceAsync()
    {
        if (CanLoadBookSurfaces)
        {
            await Diary.RefreshDiaryAsync();
        }
    }

    private async Task RefreshFavoritesSurfaceAsync()
    {
        if (CanLoadBookSurfaces)
        {
            await Favorites.RefreshFavoritesAsync();
        }
    }

    private async Task LoadReviewSurfaceAsync()
    {
        if (CanLoadBookSurfaces)
        {
            await Diary.LoadReviewAsync();
        }
    }

    private async Task LoadStatisticsSurfaceAsync()
    {
        if (CanLoadBookSurfaces)
        {
            await Statistics.LoadAsync();
        }
    }

    /// <summary>
    /// The one cold-start remembered attempt: it only changes the
    /// session lock state, and the caller's locked/unlocked
    /// branches load or present accordingly. The gate reads
    /// Unknown throughout, so nothing flashes.
    /// </summary>
    private async Task<bool> RunColdAttemptThenCheckLockedAsync()
    {
        await _bookGate.TryColdStartRememberedUnlockAsync();
        NotifyBookGateChanged();
        return _bookGate.State == BookGateState.Locked;
    }

    /// <summary>
    /// After the cold attempt and the surface loads: a queued
    /// pending intent executes on success (fixed order ends with
    /// pending), and a login round that was presented before the
    /// attempt refreshes its remembered state / expiry line.
    /// </summary>
    private async Task CompleteColdAttemptPresentationAsync()
    {
        // Cold remembered unlock succeeds with no pending intent;
        // the success path must still run — it resumes the FTS
        // index rebuild (lock cleared the plaintext index rows).
        if (_bookGate.State == BookGateState.Unlocked)
        {
            await OnBookLoginSucceededAsync();
        }
        else if (_bookGate.State == BookGateState.Locked && _bookGate.IsPresenting && BookLogin is not null)
        {
            await BookLogin.BeginRoundAsync();
        }

        NotifyBookGateChanged();
    }

    /// <summary>
    /// PIN passed after a deferred cold attempt: run the attempt
    /// now (gate Unknown throughout, no login flash), then load or
    /// present exactly like the non-PIN startup path.
    /// </summary>
    private async Task RunDeferredColdAttemptAsync()
    {
        try
        {
            await RunColdAttemptThenCheckLockedAsync();
            if (_bookGate.State == BookGateState.Locked)
            {
                ClearDiaryDerivedState();
                if (SelectedTab != ProfileTabIndex && !_bookGate.IsPresenting)
                {
                    SubmitBookIntent(new BookUnlockIntent(
                        BookUnlockIntentKind.ShowBookTab, SourceForTab(SelectedTab),
                        TargetTab: SelectedTab));
                }

                await Profile.RefreshAsync();
            }
            else
            {
                await RefreshDiarySurfaceAsync();
                await RefreshFavoritesSurfaceAsync();
                if (Diary.IsReviewSegment)
                {
                    await LoadReviewSurfaceAsync();
                }

                await LoadStatisticsSurfaceAsync();
                await Profile.RefreshAsync();
            }

            await CompleteColdAttemptPresentationAsync();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.RunDeferredColdAttemptAsync", ex);
            NotifyBookGateChanged();
        }
    }

    private async Task LoadSecondarySurfacesDeferredAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1000));
            await Task.WhenAll(
                RefreshFavoritesSurfaceAsync(),
                Diary.IsReviewSegment
                    ? LoadReviewSurfaceAsync() : Task.CompletedTask,
                LoadStatisticsSurfaceAsync(),
                Categories.LoadAsync(),
                Profile.RefreshAsync(),
                Reminders.LoadAsync());
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.LoadSecondarySurfacesDeferredAsync", ex);
        }
    }

    private async Task InitializeAsync()
    {
        // Same contract as the desktop shell: startup data-load failures are
        // captured in the crash log and surfaced, never lost.
        CrashLog.Step("MobileMainViewModel.InitializeAsync begin");
        try
        {
            // Fixed double-lock order (R7.1): initialization
            // (blank/loading, fail-closed) -> PIN -> book gate ->
            // pending. Both lock states are read before any diary
            // surface loads, so content never flashes first.
            await AppLock.InitializeAsync();
            if (AppLock.IsLocked)
            {
                _firstScreen.TrySetResult();
            }

            if (_encryptionSession is not null)
            {
                await _encryptionSession.InitializeAsync();
            }

            _bookGate.MarkInitialized();
            NotifyBookGateChanged();
            // C1 first-use wizard: fail-safe check (existing users are
            // never intercepted); the overlay sits below the PIN lock.
            if (BookSetupWizard is not null && await BookSetupWizard.TryOpenAsync())
            {
                IsBookSetupWizardOpen = true;
                _firstScreen.TrySetResult();
            }

            // Remembered unlock (plan §2.3/§七 fixed order):
            // initialization blank -> PIN -> one cold-start attempt
            // -> success straight in / failure to the login page ->
            // pending. While the PIN is up the gate stays Unknown
            // and the attempt is deferred to the PIN-pass moment;
            // only non-book surfaces load underneath.
            if (AppLock.IsLocked && _bookGate.IsColdRememberedAttemptPending)
            {
                _coldAttemptDeferredForPin = true;
                await Task.WhenAll(
                    Categories.LoadAsync(), Profile.RefreshAsync(),
                    Reminders.LoadAsync());
            }
            else if (await RunColdAttemptThenCheckLockedAsync())
            {
                // Whole-book login (D1): no diary surface loads at
                // all; the profile loads nickname/book name only.
                ClearDiaryDerivedState();
                if (SelectedTab != ProfileTabIndex && !_bookGate.IsPresenting)
                {
                    SubmitBookIntent(new BookUnlockIntent(
                        BookUnlockIntentKind.ShowBookTab, SourceForTab(SelectedTab),
                        TargetTab: SelectedTab));
                }

                _firstScreen.TrySetResult();
                await Task.WhenAll(
                    Categories.LoadAsync(), Profile.RefreshAsync(),
                    Reminders.LoadAsync());
            }
            else
            {
                // Diary surface first (what the user sees). The
                // secondary surfaces (favorites/statistics/
                // categories/profile/reminders) are not on the
                // first screen, so they load after a short idle
                // delay instead of competing with the diary list
                // for database and CPU during the first second
                // (2026-12-23 startup regression: restore the
                // pre-refactor direct-open feel).
                await RefreshDiarySurfaceAsync();
                _firstScreen.TrySetResult();
                _ = LoadSecondarySurfacesDeferredAsync();
            }

            if (!_coldAttemptDeferredForPin)
            {
                await CompleteColdAttemptPresentationAsync();
            }

            // Unified sync first (migration reconciles line flags),
            // then the diary coordinator's app-open round.
            _ = InitializeSyncAsync();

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
        finally
        {
            _firstScreen.TrySetResult();
        }
    }

    // ---- Tabs ----

    [RelayCommand]
    private async Task ShowDiaryTabAsync()
    {
        SelectedTab = DiaryTabIndex;
        await RefreshDiarySurfaceAsync();
    }

    [RelayCommand]
    private async Task ShowFavoritesTabAsync()
    {
        SelectedTab = FavoritesTabIndex;
        await RefreshFavoritesSurfaceAsync();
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
        await RefreshAccountingSubtitleAsync();
        await LoadStatisticsSurfaceAsync();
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
        // Deep link (R5/R7): while locked (or still initializing)
        // the intent queues behind PIN + book gate and replays
        // after unlock; it never reveals the review segment early.
        if (_bookGate.State is BookGateState.Locked or BookGateState.Unknown)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.DeepLinkReview, BookUnlockSource.Notification,
                TargetTab: DiaryTabIndex));
            SelectedTab = DiaryTabIndex;
            return;
        }

        SelectedTab = DiaryTabIndex;
        _ = Diary.GoToReviewSegmentAsync();
    }

    /// <summary>Statistics row 统计 ›: jump to the diary tab's 回顾 segment (statistics + on-this-day).</summary>
    [RelayCommand]
    private async Task OpenStatisticsReviewAsync()
    {
        // Statistics jump is a book surface (R5.4): locked, it queues
        // as a review deep link instead of opening over the login page.
        if (_bookGate.State is BookGateState.Locked or BookGateState.Unknown)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.DeepLinkReview, BookUnlockSource.ProfileTab,
                TargetTab: DiaryTabIndex));
            SelectedTab = DiaryTabIndex;
            return;
        }

        SelectedTab = DiaryTabIndex;
        await Diary.GoToReviewSegmentAsync();
    }

    /// <summary>Shortcut tile 回收站： open the bin page inside the 我的 tab, freshly loaded.</summary>
    [RelayCommand]
    private async Task OpenRecycleBinAsync()
    {
        // Recycle bin is a book surface (R5.3): deleted titles and
        // restore actions wait behind the book gate.
        if (_bookGate.State is BookGateState.Locked or BookGateState.Unknown)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenRecycleBin, BookUnlockSource.ProfileTab));
            return;
        }

        Profile.GoToPage(MobileProfilePage.RecycleBin);
        await RecycleBin.RefreshAsync();
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileProfileViewModel.IsSubPageOpen))
        {
            OnPropertyChanged(nameof(ShowQuickActions));
        }

        if (e.PropertyName == nameof(MobileProfileViewModel.CurrentPage)
            && Profile.CurrentPage == MobileProfilePage.Book
            && DiaryEncryption is not null)
        {
            // Opening diary-book management (re)prepares its view-model:
            // book card, page routing, background-job resume.
            _ = DiaryEncryption.PrepareAsync();
        }
    }

    private async void OnRecycleBinMutated(object? sender, EventArgs e)
    {
        // A restore brings an entry back to the lists; a purge changes the
        // totals. Refresh the same surfaces entry deletions refresh.
        await RefreshDiarySurfaceAsync();
        await RefreshFavoritesSurfaceAsync();
        await LoadStatisticsSurfaceAsync();
        await Profile.RefreshAsync();
    }

    // ---- More sheet (diary top-bar ⋮) ----

    [RelayCommand]
    private void OpenMoreSheet()
    {
        if (!CanLoadBookSurfaces)
        {
            return;
        }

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
        // Calendar marks which days hold entries — a book surface
        // (R5.4), never an entry point over the login page.
        if (!CanLoadBookSurfaces)
        {
            return;
        }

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
                await RefreshDiarySurfaceAsync();
            }

            ScrollToMonthRequested?.Invoke(this, date);
        }
        else
        {
            await Editor.CreateDirectEntryForDateAsync(date);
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
        // Gate before load (C2 R4): the info page holds decrypted
        // content, so a locked book submits the intent without the
        // entry ever entering memory.
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenEntryInfo, BookUnlockSource.DiaryTab,
                EntryId: entryId, TargetTab: SelectedTab));
            return;
        }

        _infoViaEditor = viaEditor;
        await EntryInfo.LoadAsync(entryId, viaEditor);

        if (EntryInfo.HasEntry)
        {
            IsEntryInfoOpen = true;
            if (EntryInfo.CurrentEntry is { } entry)
            {
                await RefreshAccountingDayCardAsync(entry.DiaryDate);
            }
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
        await RefreshDiarySurfaceAsync();
        await RefreshFavoritesSurfaceAsync();
        if (Diary.IsReviewSegment)
        {
            await LoadReviewSurfaceAsync();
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

        await RefreshDiarySurfaceAsync();
        await RefreshFavoritesSurfaceAsync();
        if (Diary.IsReviewSegment)
        {
            await LoadReviewSurfaceAsync();
        }

        await LoadStatisticsSurfaceAsync();
        await Profile.RefreshAsync();
        await ShowToastAsync(LocalizationService.Instance.GetString("Mobile.Card.Deleted"));
    }

    // ---- Cross-feature coordination ----

    private async Task OnCardActionsMutatedAsync(CardMutatedEventArgs e)
    {
        await RefreshDiarySurfaceAsync();
        await RefreshFavoritesSurfaceAsync();
        if (Diary.IsReviewSegment)
        {
            await LoadReviewSurfaceAsync();
        }

        if (e.EntryDeleted)
        {
            await LoadStatisticsSurfaceAsync();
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
                await RefreshDiarySurfaceAsync();
                break;
            case FavoritesTabIndex:
                await RefreshFavoritesSurfaceAsync();
                break;
            case ProfileTabIndex:
                await LoadStatisticsSurfaceAsync();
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
        await RefreshDiarySurfaceAsync();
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
        await RefreshDiarySurfaceAsync();
        await RefreshFavoritesSurfaceAsync();
        await LoadStatisticsSurfaceAsync();
        await Categories.LoadAsync();
        StatusMessage = LocalizationService.Instance.GetString("Shell.Status.Saved");
    }

    private async Task OnEntryAutoSavedAsync(Core.Entities.DiaryEntry entry)
    {
        // Quiet refresh only: the editor page is on top, so rebuilding the
        // (invisible) lists cannot disturb typing.
        await RefreshDiarySurfaceAsync();
        await RefreshFavoritesSurfaceAsync();
        await LoadStatisticsSurfaceAsync();
        await Categories.LoadAsync();
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private void OnEditorStatusChanged(object? sender, EventArgs e)
    {
        EditorStatus.Update(DiaryEditor.GetStatus());
    }
}
