using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.App.Views;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Navigation;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class MainViewModel : LocalizedViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiarySearchService _searchService;
    private readonly INavigationService _navigationService;
    private readonly ISettingsService _settingsService;
    private readonly IEditorDocumentService? _documentService;
    private readonly IMarkdownRenderService? _markdownRenderer;
    private readonly Theming.AppThemeService? _themeService;
    private readonly Services.IFactoryResetService? _factoryReset;
    private readonly ReminderSettingsViewModel? _reminders;
    private readonly IFuXLocalizer _localizer;
    private readonly IFilePickerService _filePickerService;
    private readonly ITemplateService _templateService;
    private readonly IDiaryEncryptionSession? _encryptionSession;
    private readonly DiarySearchIndexRebuildJob? _rebuildJob;
    private readonly IExportFileService? _exportFileService;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private readonly BookGateCoordinator _bookGate;

    [ObservableProperty]
    private string _statusMessage = string.Empty;
    private string _statusKey = "Shell.Status.Loading";
    private object?[] _statusArgs = [];

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _isSearchActive;

    /// <summary>
    /// The 「索引重建中」 notice (Phase 3 B4, plan §六.3/L4): while
    /// unlocked with encryption on and the rebuild incomplete,
    /// content search of encrypted rows yields no results yet.
    /// </summary>
    [ObservableProperty]
    private bool _isSearchIndexRebuilding;

    public string SearchIndexRebuildingNotice => IsSearchIndexRebuilding
        ? Localizer.GetString("Search.IndexRebuilding")
        : string.Empty;

    [ObservableProperty]
    private CategoryChoice? _selectedSearchCategory;

    [ObservableProperty]
    private TagChoice? _selectedSearchTag;

    [ObservableProperty]
    private EntryMetaOption? _selectedSearchMood;

    [ObservableProperty]
    private DateTimeOffset? _searchFromDate;

    [ObservableProperty]
    private DateTimeOffset? _searchToDate;

    // Middle-column modes (desktop redesign): the grouped entry list
    // is the default; archive tree and timeline remain one click away
    // via the mode switch above the list region.
    [ObservableProperty]
    private bool _isEntryListMode = true;

    [ObservableProperty]
    private bool _isArchiveMode;

    [ObservableProperty]
    private bool _isTimelineMode;

    /// <summary>
    /// Writing-first: the resident calendar is a week strip; this
    /// flag is the full-month flyout's open state (bound two-way in
    /// the view). The Calendar nav destination raises it. It is a
    /// transient presentation state, not a persisted preference —
    /// a flyout reopening itself on launch would be a surprise.
    /// </summary>
    [ObservableProperty]
    private bool _isCalendarExpanded;

    /// <summary>
    /// Writing-first layout preference: icon rail + entry column
    /// shown or hidden (title-bar sidebar toggle). Persisted via
    /// <see cref="SettingKeys.DesktopSidebarVisible"/>; the view
    /// mirrors it onto the panes. The month flyout's open state is
    /// deliberately NOT persisted (see IsCalendarExpanded).
    /// </summary>
    [ObservableProperty]
    private bool _isSidebarVisible = SettingKeys.DefaultDesktopSidebarVisible;

    // Layout preferences load once during initialization; writes
    // before that (defaults, mode commands racing init) must not
    // overwrite the stored values they have not read yet.
    private bool _layoutPreferencesLoaded;

    partial void OnIsSidebarVisibleChanged(bool value) =>
        PersistLayoutPreference(SettingKeys.DesktopSidebarVisible, value);

    private void PersistLayoutPreference<T>(string key, T value)
    {
        if (!_layoutPreferencesLoaded)
        {
            return;
        }

        _ = PersistLayoutPreferenceAsync(key, value);
    }

    private async Task PersistLayoutPreferenceAsync<T>(string key, T value)
    {
        try
        {
            await _settingsService.SetAsync(key, value);
        }
        catch (Exception ex)
        {
            // A layout preference must never take the shell down.
            CrashLog.WriteCrash($"MainViewModel.PersistLayoutPreference {key}", ex);
        }
    }

    /// <summary>
    /// Reads the persisted desktop layout (sidebar visibility +
    /// middle-column mode) and applies it. Runs at the head of
    /// initialization: these are presentation preferences, not
    /// diary metadata, so they apply before the book gate resolves.
    /// Unknown mode names fall back to the entry list.
    /// </summary>
    private async Task LoadLayoutPreferencesAsync()
    {
        IsSidebarVisible = await _settingsService.GetAsync(
            SettingKeys.DesktopSidebarVisible, SettingKeys.DefaultDesktopSidebarVisible);
        var mode = await _settingsService.GetAsync(
            SettingKeys.DesktopListMode, SettingKeys.DefaultDesktopListMode);
        IsDiaryOnly = await _settingsService.GetAsync(
            SettingKeys.DesktopDiaryOnly, SettingKeys.DefaultDesktopDiaryOnly);
        var startPage = await _settingsService.GetAsync(
            SettingKeys.DesktopStartPage, "Last");
        // Apply the saved preference even if settings is never opened.
        DesktopWindowBehavior.CloseToTray = await DesktopWindowBehavior.ReadCloseToTrayAsync(_settingsService);
        ApplyListMode(startPage == "Home"
            ? SettingKeys.DefaultDesktopListMode
            : mode);
        _layoutPreferencesLoaded = true;
    }

    private void ApplyListMode(string mode)
    {
        IsEntryListMode = mode is not ("Archive" or "Timeline" or "Directories");
        IsArchiveMode = mode == "Archive";
        IsTimelineMode = mode == "Timeline";
        IsDirectoriesMode = mode == "Directories";
        if (IsDirectoriesMode && Directories is not null)
        {
            Directories.DesktopActive = true;
        }
    }

    public MainViewModel(
        DiaryListViewModel diaryList,
        DiaryEditorViewModel diaryEditor,
        CalendarPanelViewModel calendar,
        TagPanelViewModel tags,
        ArchivePanelViewModel archive,
        EditorStatusViewModel editorStatus,
        CategoryPanelViewModel categories,
        TimelinePanelViewModel timeline,
        StatisticsPanelViewModel statistics,
        IDiaryRepository diaryRepository,
        IDiarySearchService searchService,
        INavigationService navigationService,
        ISettingsService settingsService,
        IFilePickerService filePickerService,
        ITemplateService templateService,
        SshServersViewModel servers,
        SshTerminalViewModel terminal,
        AboutViewModel about,
        ReaderShelfViewModel reader,
        ReaderSessionViewModel readerSession,
        IFuXLocalizer localizer,
        IEditorDocumentService? documentService = null,
        IMarkdownRenderService? markdownRenderer = null,
        Theming.AppThemeService? themeService = null,
        IDiaryEncryptionSession? encryptionSession = null,
        DiarySearchIndexRebuildJob? rebuildJob = null,
        DiaryEncryptionViewModel? diaryEncryption = null,
        IExportFileService? exportFileService = null,
        BookSetupWizardViewModel? bookSetupWizard = null,
        IDiaryLockCoordinator? lockCoordinator = null,
        BookLoginViewModel? bookLogin = null,
        SyncSettingsViewModel? syncSettings = null,
        Services.SyncCoordinator? syncCoordinator = null,
        VaultViewModel? vault = null,
        AccountingViewModel? accounting = null,
        Services.UnifiedSyncCoordinator? unifiedSync = null,
        LocalReportViewModel? report = null,
        AiChatViewModel? aiChat = null,
        Services.IFactoryResetService? factoryReset = null,
        ReminderSettingsViewModel? reminders = null,
        DirectoriesViewModel? directories = null)
        : base(localizer)
    {
        _documentService = documentService;
        _markdownRenderer = markdownRenderer;
        _themeService = themeService;
        _factoryReset = factoryReset;
        _reminders = reminders;
        Directories = directories;
        if (Directories is not null)
        {
            Directories.EntryOpenRequested += (_, entryId) =>
                _ = OpenDirectoryEntryAsync(entryId);
            Directories.CreateEntryRequested += (_, directoryId) =>
                _ = CreateEntryInDirectoryAsync(directoryId);
            Directories.DirectoryListRequested += (_, _) =>
                Directories.BackToDirectoryList();
            Directories.PairingGoDirectoriesRequested += (_, _) =>
            {
                // Pairing success banner: close settings, land on
                // the diary page 目录 tab to open grants.
                DesktopSettings?.CloseCommand.Execute(null);
                _ = ShowDirectoriesModeCommand.ExecuteAsync(null);
            };
        }
        _encryptionSession = encryptionSession;
        _rebuildJob = rebuildJob;
        _exportFileService = exportFileService;
        SyncSettings = syncSettings;
        _syncCoordinator = syncCoordinator;
        _unifiedSync = unifiedSync;
        // Refresh-style sync button left of the title-bar
        // capsule: manual three-line round, badge + spin, and
        // the sync settings dialog when sync is not set up /
        // switched off. Outcomes the icon cannot explain
        // (backoff, failure) land on the status line.
        SyncButton = new SyncButtonViewModel(
            syncCoordinator,
            unifiedSync,
            localizer,
            OpenSync,
            message => StatusMessage = message,
            PostToUiThread);
        if (_syncCoordinator is not null)
        {
            // Fires off the UI thread after sync chains;
            // capsule bindings must update on the UI thread.
            _syncCoordinator.StateChanged += (_, _) => PostToUiThread(() =>
            {
                OnPropertyChanged(nameof(SyncCapsuleText));
                OnPropertyChanged(nameof(IsSyncCapsuleOn));
                OnPropertyChanged(nameof(IsSyncCapsuleSyncing));
            });
            _syncCoordinator.LocalDataChanged += OnSyncLocalDataChanged;
        }

        DiaryEncryption = diaryEncryption;
        BookSetupWizard = bookSetupWizard;
        if (_rebuildJob is not null)
        {
            _rebuildJob.ProgressChanged += (_, _) => RefreshRebuildingFlag();
        }

        // C2 book gate (R1.3): the desktop shell shares the mobile
        // shell's typed pending-intent contract; only the
        // presentation differs (login dialog instead of a whole
        // page). One gate = one presentation round = no stacked
        // dialogs on repeat triggers.
        _bookGate = new BookGateCoordinator(_encryptionSession, lockCoordinator);
        BookLogin = bookLogin
            ?? (_encryptionSession is null ? null : new BookLoginViewModel(_encryptionSession));
        _bookGate.PresentationRequested += () =>
        {
            if (BookLogin is not null)
            {
                _ = BookLogin.BeginRoundAsync();
                BookLoginRequested?.Invoke(this, BookLogin);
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

        if (DiaryEncryption is not null)
        {
            DiaryEncryption.PlaintextBackupReady += async (fileName, content) => await SavePlaintextBackupAsync(fileName, content);
            // The encryption page raises already-localized messages;
            // they go straight onto the status line (SetStatus takes a
            // resource key, so it cannot carry them).
            DiaryEncryption.ToastRequested += message => StatusMessage = message;
            DiaryEncryption.BookBecameReadable += () => _ = RefreshAfterBookReadableAsync();
        }

        if (BookSetupWizard is not null)
        {
            BookSetupWizard.ToastRequested += message => StatusMessage = message;
            BookSetupWizard.Completed += async (_, _) =>
            {
                OnPropertyChanged(nameof(ShowVaultJoinPendingBanner));
                await diaryList.LoadAsync();
            };
            BookSetupWizard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(BookSetupWizardViewModel.IsOpen))
                {
                    OnPropertyChanged(nameof(IsBookSetupWizardOpen));
                    OnPropertyChanged(nameof(ShowVaultJoinPendingBanner));
                }
            };
        }

        if (SyncSettings is not null)
        {
            // The main-window vault-join banner follows the sync
            // center's pending flag (skip in the wizard, join
            // later from settings, unified state refreshes).
            SyncSettings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(SyncSettingsViewModel.ShowVaultJoinPending)
                    or "" or null)
                {
                    OnPropertyChanged(nameof(ShowVaultJoinPendingBanner));
                }
            };
        }
        diaryEditor.ReadingRequested += OnEditorReadingRequested;
        Servers = servers;
        Reader = reader;
        ReaderSession = readerSession;
        Reader.ReadRequested += bookId => _ = OpenReadingPageAsync(bookId);
        ReaderSession.SessionClosed += () =>
        {
            IsReaderReadingPage = false;
            _ = Reader.LoadAsync();
        };
        Terminal = terminal;
        AboutPage = about;
        DiaryList = diaryList;
        DiaryEditor = diaryEditor;
        Calendar = calendar;
        Tags = tags;
        Archive = archive;
        EditorStatus = editorStatus;
        Categories = categories;
        Timeline = timeline;
        Statistics = statistics;
        _diaryRepository = diaryRepository;
        _searchService = searchService;
        _navigationService = navigationService;
        _settingsService = settingsService;
        _localizer = localizer;
        _filePickerService = filePickerService;
        _templateService = templateService;
        Templates = new TemplateLibraryViewModel(templateService, localizer);

        // Desktop redesign: the rail's placeholder destinations
        // (account / documents / sync / more — each only ever raised a
        // "not implemented" status) are folded away per the approved
        // mockup. Writing lives on the left column's CTA, sync on the
        // title bar's WebDAV capsule; the six real destinations stay.
        // Diary-internal navigation, now resident in the diary
        // list column's header (PC 五模块入主窗）: the 62px rail
        // belongs to the five modules. 首页/全部日记 were the same
        // destination twice, so they merge into one 全部 chip;
        // 设置 lives at the rail's bottom. 分类/标签/统计 chips
        // (flyouts) and the 写今天 button sit beside these in axaml.
        NavigationItems =
        [
            new("Desktop.DiaryNav.All", "Home", "≡", true),
            new("Nav.Favorites", "Favorites", "★"),
            new("Nav.Calendar", "Calendar", "▦"),
            new("Nav.Timeline", "Timeline", "◷")
        ];
        foreach (var item in NavigationItems)
        {
            item.ApplyTitle(Localizer.GetString(item.TitleKey));
        }

        RebuildSearchMoodOptions();
        SetStatus("Shell.Status.Loading");

        DiaryList.DiaryOnly = IsDiaryOnly;
        DiaryList.EntrySelected += OnEntrySelected;
        DiaryList.EntryDeleted += OnEntriesChanged;
        DiaryList.EntryCreated += OnEntriesChanged;
        DiaryList.Entries.CollectionChanged += (_, _) => RebuildEntryGroups();
        DiaryList.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DiaryListViewModel.SelectedEntry))
            {
                // Only a real switch (different Id) ends the
                // editing session. Autosave refreshes the list
                // row by replacing SelectedEntry with a fresh
                // instance of the SAME entry
                // (UpdateEntryInPlaceAsync suppresses
                // EntrySelected but not PropertyChanged);
                // treating that as a switch ended the session
                // on every autosave and fired an EditorExit
                // round mid-writing — the desktop kept syncing
                // in real time despite the edit-silent rule
                // (2026-12-20 user report).
                var selectedId = DiaryList.SelectedEntry?.Id;
                var switched = selectedId != _lastSelectedEntryId;
                _lastSelectedEntryId = selectedId;
                SyncEntrySelection();
                NotifyCurrentEntryDirectory();
                if (switched
                    && _syncCoordinator is not null
                    && _syncCoordinator.IsEditingSession)
                {
                    _ = WaitForSaveThenNotifyEditorExitedAsync();
                }
            }
        };
        DiaryEditor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DiaryEditorViewModel.IsDirty))
            {
                OnPropertyChanged(nameof(HasUnsavedDiaryDraft));
                if (DiaryEditor.IsDirty)
                {
                    _syncCoordinator?.SetEditingSession(true);
                }
            }
        };
        diaryEditor.SaveAsTemplateRequested += async (_, _) => await SaveAsTemplateCoreAsync();
        diaryEditor.DeleteEntryRequested += async (_, _) => await DeleteCurrentEntryAsync();
        DiaryEditor.EntrySaved += OnEntrySavedAsync;
        DiaryEditor.EntryAutoSaved += OnEntryAutoSavedAsync;
        DiaryEditor.StatusChanged += OnEditorStatusChanged;
        DiaryEditor.DayCardLedgerRequested += (_, _) => OpenAccounting();
        DiaryEditor.DayCardLoadRequested += async (_, _) =>
        {
            if (Accounting is not null && DiaryEditor.CurrentEntry is { } e)
                DiaryEditor.SetDayCard(await Accounting.DayCardAsync(e.DiaryDate));
        };
        Calendar.DateSelected += OnCalendarDateSelected;
        Categories.FilterChanged += OnCategoryFilterChanged;
        Categories.CategoriesChanged += OnCategoriesChanged;
        Timeline.EntryOpenRequested += OnPanelEntryOpenRequested;
        Statistics.EntryOpenRequested += OnPanelEntryOpenRequested;
        Vault = vault;
        Accounting = accounting;
        Report = report;
        AiChat = aiChat;
        if (Accounting is not null)
        {
            Accounting.ReportRequested += (_, month) => OpenReport(month);
        }
        if (Vault is not null)
        {
            // Same toast contract as the mobile shell, on the desktop
            // status line (the DiaryEncryption precedent): copy/create/
            // change-master confirmations must be visible, not silent.
            Vault.ToastRequested += message => StatusMessage = message;
            // 编辑 on an ssh-host row inside the vault lands on that
            // host's edit form in the SSH page, carrying the unlock
            // (see EditSshHostFromVaultAsync).
            Vault.SshHostEditRequested += hostId =>
                _ = EditSshHostFromVaultAsync(hostId);
            Vault.SyncCenterRequested += (_, _) => OpenSync();
        }
        if (Accounting is not null)
        {
            Accounting.SyncCenterRequested += (_, _) => OpenSync();
        }
        if (Report is not null)
        {
            Report.CloseRequested += (_, _) => _ = ReturnFromOverlayPageAsync();
            Report.EntryOpenRequested += (_, entryId) => _ = OpenEntryInDiaryAsync(entryId);
        }
        if (AiChat is not null)
        {
            AiChat.CloseRequested += (_, _) => _ = ReturnFromOverlayPageAsync();
            AiChat.EntryOpenRequested += (_, entryId) => _ = OpenEntryInDiaryAsync(entryId);
        }
        Servers.ConnectRequested += host => _ = OpenTerminalPageAsync(host);
        Terminal.CloseRequested += CloseTerminalPage;
        // 去解锁 from the terminal's locked-reconnect state: switch
        // to the vault page; the terminal page stays resident behind
        // it, so reconnect works after unlocking.
        Terminal.UnlockRequested += () => _ = SwitchToModuleAsync(DesktopModule.Vault);
        Terminal.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SshTerminalViewModel.IsConnected))
            {
                OnPropertyChanged(nameof(IsSshConnected));
            }
        };
        _navigationService.Navigated += OnNavigated;

        RefreshRebuildingFlag();
        _ = InitializeAsync();
    }

    public ObservableCollection<ShellNavigationItemViewModel> NavigationItems { get; }

    /// <summary>
    /// SSH host management (SSH MVP B2), hosted by the desktop shell in
    /// a dialog from the Tools menu — the same SshServersViewModel (and
    /// view) the mobile shell hosts in its overlay (plan D6). Gated on
    /// the shared vault session like everything vault-shaped.
    /// </summary>
    public SshServersViewModel Servers { get; }

    /// <summary>
    /// The password vault (desktop entry, Tools menu / Ctrl+Shift+P),
    /// hosted by the desktop shell in a dialog window — the same
    /// VaultViewModel (and VaultView) the mobile shell hosts in its
    /// overlay. Null in hand-built test graphs that do not wire it;
    /// production DI always supplies it (registered transient, the
    /// vault session underneath is the shared singleton).
    /// </summary>
    public VaultViewModel? Vault { get; }

    /// <summary>记账 (Tools menu, independent window); null in hand-built test graphs.</summary>
    public AccountingViewModel? Accounting { get; }

    /// <summary>P0 本地年报/月报 (Tools menu / accounting statistics button, independent window).</summary>
    public LocalReportViewModel? Report { get; }

    /// <summary>AI 问答+整理 window surface （工具菜单）; null in hand-built test graphs.</summary>
    public AiChatViewModel? AiChat { get; }

    /// <summary>
    /// Novel reader B1: bookshelf + import + book detail, hosted by
    /// the desktop shell in a dialog from the Tools menu — the same
    /// ReaderShelfViewModel (and view) the mobile shell hosts in its
    /// overlay (plan D6).
    /// </summary>
    public ReaderShelfViewModel Reader { get; }

    /// <summary>
    /// Novel reader B2: the reading session behind the desktop
    /// reading window (scoped — shared with the app-level
    /// backgrounding hook). Same session view and view-model as the
    /// mobile shell (D6); the desktop window adds hardware-keyboard
    /// page turning, handled inside the shared ReaderView.
    /// </summary>
    public ReaderSessionViewModel ReaderSession { get; }

    /// <summary>
    /// The SSH terminal (B3): one view-model for the single-session
    /// terminal window, shared with the mobile shell (D6). The connect
    /// request originates in the servers surface; the view opens the
    /// terminal window (stacked over the servers dialog) and starts
    /// the connection.
    /// </summary>
    public SshTerminalViewModel Terminal { get; }

    /// <summary>The About page （关于时光）, hosted by the desktop shell in a dialog window.</summary>
    public AboutViewModel AboutPage { get; }

    /// <summary>
    /// The diary-book management page (C1, replacing the Phase 3 B4
    /// diary-encryption dialog), hosted by the desktop shell in a
    /// dialog window — book card, set / unlock / change password,
    /// close, plaintext backup. Null in hand-built test graphs
    /// without the encryption view-model.
    /// </summary>
    public DiaryEncryptionViewModel? DiaryEncryption { get; }

    /// <summary>
    /// The first-use book-creation wizard (C1), hosted by the desktop
    /// shell as a whole-window overlay when the fail-safe first-use
    /// check passes (no dialog, no skip: closing the window quits).
    /// Null in hand-built test graphs.
    /// </summary>
    public BookSetupWizardViewModel? BookSetupWizard { get; }

    /// <summary>Whole-window onboarding overlay visibility (bound in MainView).</summary>
    public bool IsBookSetupWizardOpen => BookSetupWizard?.IsOpen == true;

    /// <summary>
    /// Main-window reminder after the vault step was skipped during
    /// join: visible and clickable on the main UI (not only inside
    /// settings → sync), opens settings at sync and routes into
    /// the master-password vault-join step. Hidden while the
    /// onboarding overlay itself is up.
    /// </summary>
    public bool ShowVaultJoinPendingBanner =>
        !IsBookSetupWizardOpen && SyncSettings?.ShowVaultJoinPending == true;

    public DiaryListViewModel DiaryList { get; }

    public DiaryEditorViewModel DiaryEditor { get; }

    public CalendarPanelViewModel Calendar { get; }

    public TagPanelViewModel Tags { get; }

    public ArchivePanelViewModel Archive { get; }

    public EditorStatusViewModel EditorStatus { get; }

    public CategoryPanelViewModel Categories { get; }

    public TimelinePanelViewModel Timeline { get; }

    public StatisticsPanelViewModel Statistics { get; }

    public ObservableCollection<SearchResultViewModel> SearchResults { get; } = [];

    public ObservableCollection<CategoryChoice> SearchCategoryOptions { get; } = [];

    public ObservableCollection<TagChoice> SearchTagOptions { get; } = [];

    // Filter flyout chips (沈清和 redesign): category/mood single-select,
    // tags multi-select. Rebuilt whenever the option lists refresh.
    public ObservableCollection<FilterChipViewModel> CategoryFilterChips { get; } = [];

    public ObservableCollection<FilterChipViewModel> TagFilterChips { get; } = [];

    public ObservableCollection<FilterChipViewModel> MoodFilterChips { get; } = [];

    public ObservableCollection<FilterChipViewModel> DatePresetChips { get; } = [];

    private readonly HashSet<Guid> _selectedTagIds = [];

    private string _selectedDatePreset = "all";

    [ObservableProperty]
    private string _filterPreviewText = string.Empty;

    public IReadOnlyList<EntryMetaOption> SearchMoodOptions { get; private set; } = [];

    /// <summary>View should move keyboard focus to the search box (View menu / Ctrl+F).</summary>
    public event EventHandler? FocusSearchRequested;

    /// <summary>View should open the Settings dialog with the supplied view-model.</summary>

    /// <summary>View should open the WebDAV sync dialog (B3).</summary>

    /// <summary>The sync settings/wizard view-model (singleton, shared with mobile shell).</summary>
    public SyncSettingsViewModel? SyncSettings { get; }

    /// <summary>Title-bar sync button (left of the capsule): click = manual sync now.</summary>
    public SyncButtonViewModel SyncButton { get; }

    private readonly Services.SyncCoordinator? _syncCoordinator;
    private readonly Services.UnifiedSyncCoordinator? _unifiedSync;

    /// <summary>
    /// Id of the last SelectedEntry seen by the shell, so a
    /// same-entry instance refresh (autosave) is not mistaken
    /// for switching entries (see the DiaryList handler).
    /// </summary>
    private Guid? _lastSelectedEntryId;

    /// <summary>Title-bar WebDAV capsule line: live coordinator state.</summary>
    public string SyncCapsuleText => _syncCoordinator switch
    {
        null or { IsConfigured: false } =>
            Localizer.GetString("Shell.WebDav.NotConfigured"),
        { IsEnabled: false } => Localizer.GetString("Sync.Status.Disabled"),
        { IsSyncing: true } => Localizer.GetString("Sync.Status.Syncing"),
        // A deferred/backoff round is waiting for its automatic
        // retry; showing plain "已开启" hid that state.
        { LastResult.Outcome: Shiguang.Core.Sync.SyncOutcome.Deferred
            or Shiguang.Core.Sync.SyncOutcome.Backoff
            or Shiguang.Core.Sync.SyncOutcome.RateLimited } =>
            Localizer.GetString("Sync.Status.Waiting"),
        _ => Localizer.GetString("Shell.WebDav.On"),
    };

    /// <summary>Capsule status dot: green when sync is configured and enabled.</summary>
    public bool IsSyncCapsuleOn =>
        _syncCoordinator is { IsConfigured: true, IsEnabled: true, IsSyncing: false };

    /// <summary>Capsule status dot: amber while a sync round is running.</summary>
    public bool IsSyncCapsuleSyncing => _syncCoordinator is { IsSyncing: true };

    /// <summary>View should open the reading window (Phase 2 package F) with the supplied view-model.</summary>
    public event EventHandler<ReadingViewModel>? EntryReadingRequested;

    /// <summary>
    /// View should present the whole-book login dialog (C2 R1.3)
    /// with the shell's login view-model. Raised once per login
    /// round; repeat gated actions merge into the pending intent
    /// instead of stacking dialogs. Closing the dialog without
    /// unlocking calls <see cref="CancelBookLogin"/>.
    /// </summary>
    public event EventHandler<BookLoginViewModel>? BookLoginRequested;

    /// <summary>The whole-book login dialog's view-model; null without an encryption session.</summary>
    public BookLoginViewModel? BookLogin { get; }

    /// <summary>The shell's book gate: state machine + single pending intent (C2 R1–R3).</summary>
    public BookGateCoordinator BookGate => _bookGate;

    public BookGateState BookGateState => _bookGate.State;

    public bool IsBookLoginVisible =>
        _bookGate.IsPresenting && _bookGate.State == BookGateState.Locked;

    /// <summary>Fail-closed loading state before session initialization finishes (R3.3).</summary>
    public bool ShowBookLoading => _bookGate.State == BookGateState.Unknown;

    private bool CanLoadBookSurfaces => _bookGate.State is
        BookGateState.NoEncryption or BookGateState.Unlocked or BookGateState.Deferred;

    private void NotifyBookGateChanged()
    {
        OnPropertyChanged(nameof(BookGateState));
        OnPropertyChanged(nameof(IsBookLoginVisible));
        OnPropertyChanged(nameof(ShowBookLoading));
    }

    /// <summary>Single entry for typed unlock intents (R1); stale intents while readable are dropped.</summary>
    public void SubmitBookIntent(BookUnlockIntent intent)
    {
        if (_bookGate.State is BookGateState.NoEncryption or BookGateState.Unlocked
            or BookGateState.Deferred or BookGateState.Locking)
        {
            return;
        }

        _bookGate.Submit(intent);
    }

    /// <summary>The login dialog closed without unlocking: pending dies with the round (R2.3).</summary>
    public void CancelBookLogin()
    {
        _bookGate.Cancel();
        BookLogin?.CancelRound();
    }

    private void OnEncryptionStateChanged(object? sender, EventArgs e)
    {
        PostToUiThread(() =>
        {
            RefreshRebuildingFlag();
            if (_encryptionSession is null)
            {
                return;
            }

            if (_encryptionSession.IsUnlocked)
            {
                NotifyBookGateChanged();
                return;
            }

            if (!_encryptionSession.HasEncryption)
            {
                _bookGate.Cancel();
                BookLogin?.CancelRound();
                NotifyBookGateChanged();
                return;
            }

            // Locked (R4): pending dies, diary-derived surfaces clear,
            // and the login dialog presents over the emptied shell.
            _bookGate.Cancel();
            BookLogin?.CancelRound();
            ClearDiaryDerivedState();
            NotifyBookGateChanged();
            if (_bookGate.State == BookGateState.Locked)
            {
                SubmitBookIntent(new BookUnlockIntent(
                    BookUnlockIntentKind.ShowBookTab, BookUnlockSource.DesktopShell));
            }
        });
    }

    private void ClearDiaryDerivedState()
    {
        DiaryList.ClearForLock();
        SearchResults.Clear();
        SearchKeyword = string.Empty;
        IsSearchActive = false;
        Statistics.ClearForLock();
        Timeline.ClearForLock();
        Calendar.ClearForLock();
        Archive.ClearForLock();
        Tags.ClearForLock();
        Categories.ClearForLock();
        Accounting?.ClearForLock();
        Report?.ClearForLock();
        AiChat?.ClearForLock();
        // Directory tab: names/entries/audit/drafts leave memory
        // behind the login page; the tab itself may stay selected
        // (it renders empty until the unlock reload).
        if (Directories is not null)
        {
            Directories.DesktopActive = false;
            Directories.ClearForLock();
        }

        NotifyCurrentEntryDirectory();
    }

    private async Task OnBookLoginSucceededAsync()
    {
        var pending = _bookGate.ConsumePending();
        // FTS rebuild / bulk job wait for the reveal (see
        // DiaryEncryptionViewModel.NotifyUnlockedFromBookLogin).
        DiaryEncryption?.NotifyUnlockedFromBookLogin(deferBackgroundJobs: true);
        try
        {
            // First screen only: the entry list from one metadata
            // snapshot. The unlock dialog closes on this, not on
            // every panel (unlock-performance fix: the old sequence
            // decrypted the whole library 7 times before revealing).
            var snapshot = await FetchVisibleSnapshotAsync();
            await DiaryList.RefreshAsync(diarySnapshot: snapshot);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MainViewModel.OnBookLoginSucceededAsync refresh", ex);
            NotifyBookGateChanged();
            ReleaseAfterUnlockReveal();
            SetStatus("Book.Login.RefreshFailed");
            return;
        }

        NotifyBookGateChanged();
        ReleaseAfterUnlockReveal();
        // Remaining panels backfill in the background from a fresh
        // shared snapshot; a sync pull landing meanwhile coalesces
        // into at most one extra full refresh (see QueueSurfaceRefresh).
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
            CrashLog.WriteCrash("MainViewModel.ExecutePendingIntentAsync", ex);
            SetStatus("Book.Login.RefreshFailed");
        }
    }

    private async Task RefreshAfterBookReadableAsync()
    {
        try
        {
            var snapshot = await FetchVisibleSnapshotAsync();
            await DiaryList.RefreshAsync(diarySnapshot: snapshot);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MainViewModel.RefreshAfterBookReadableAsync", ex);
        }

        NotifyBookGateChanged();
        ReleaseAfterUnlockReveal();
        QueueSurfaceRefresh(full: false);
    }

    /// <summary>
    /// First screen is revealed: start what unlock deferred — the FTS
    /// rebuild and the unlock-resume sync round — so neither competes
    /// with the reveal for SQLite/CPU.
    /// </summary>
    private void ReleaseAfterUnlockReveal()
    {
        DiaryEncryption?.ReleaseDeferredBackgroundJobs();
        _syncCoordinator?.ReleaseUnlockSyncGate();
    }

    /// <summary>One metadata read of the diary-kind library (streak/report口径).</summary>
    private Task<IReadOnlyList<DiaryEntry>> FetchDiarySnapshotAsync() =>
        _diaryRepository.ListDiaryEntryMetadataAsync();

    /// <summary>
    /// The visible-scope snapshot for list/archive/timeline/
    /// calendar/counts: diary-kind only while 「只看日记」 is on,
    /// every directory while it is off.
    /// </summary>
    private async Task<IReadOnlyList<DiaryEntry>> FetchVisibleSnapshotAsync() =>
        IsDiaryOnly
            ? await FetchDiarySnapshotAsync()
            : await _diaryRepository.ListMetadataAsync();

    private async Task<(IReadOnlyList<DiaryEntry> All, IReadOnlyList<DiaryEntry> Diary, IReadOnlyList<DiaryEntry> Visible)>
        FetchSnapshotsAsync()
    {
        var (all, diary) = await _diaryRepository.ListMetadataSnapshotsAsync();
        return (all, diary, IsDiaryOnly ? diary : all);
    }

    /// <summary>Knowledge badge resolver for mixed lists; null while diary-only.</summary>
    private Func<Guid, string?>? DirectoryBadgeResolver =>
        IsDiaryOnly || Directories is null
            ? null
            : Directories.KnowledgeBadgeFor;

    private bool _surfaceRefreshRunning;
    private bool _surfaceRefreshQueued;
    private bool _surfaceRefreshQueuedFull;

    /// <summary>
    /// A sync round / join applied remote changes locally: reload
    /// every diary surface (list, statistics rail, category/tag
    /// counts) instead of leaving pre-sync values on screen.
    /// Fires off the UI thread; coalesced with the post-unlock
    /// background backfill so overlapping triggers queue at most one
    /// extra refresh — the pull that lands during backfill does not
    /// start a second competing full refresh.
    /// </summary>
    private void OnSyncLocalDataChanged(object? sender, EventArgs e)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => OnSyncLocalDataChanged(sender, e), null);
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
                    await RefreshBookSurfacesAsync(includeList: full);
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
            CrashLog.WriteCrash("MainViewModel.RunSurfaceRefreshLoopAsync", ex);
        }
        finally
        {
            _surfaceRefreshRunning = false;
        }
    }

    /// <summary>
    /// One shared metadata snapshot feeds every panel (calendar,
    /// archive, timeline, statistics) plus the all-directories
    /// snapshot for category counts — two metadata reads total, zero
    /// body decryption, however large the library grows.
    /// </summary>
    private async Task RefreshBookSurfacesAsync(bool includeList = true)
    {
        var (allSnapshot, diarySnapshot, visibleSnapshot) =
            await FetchSnapshotsAsync();
        if (includeList)
        {
            await DiaryList.RefreshAsync(diarySnapshot: visibleSnapshot);
        }

        if (Directories is not null)
        {
            // RefreshBookSurfaces only runs while readable, so this
            // is the unlock reload that may repopulate after lock.
            // It runs first so knowledge badges resolve against
            // fresh directory data.
            await Directories.UnlockReloadAsync();
        }

        await Calendar.LoadAsync(snapshot: visibleSnapshot);
        await Tags.LoadAsync();
        await Archive.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        await Categories.LoadAsync(allEntriesSnapshot: allSnapshot);
        await Timeline.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        // Streak/on-this-day stay diary-kind; totals follow the switch.
        await Statistics.LoadAsync(diarySnapshot, visibleSnapshot);
        NotifyCurrentEntryDirectory();

        await RefreshSearchFilterOptionsAsync();
        await DiaryEditor.RefreshStatusCountsAsync();
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private async Task ExecutePendingIntentAsync(BookUnlockIntent intent)
    {
        switch (intent.Kind)
        {
            case BookUnlockIntentKind.OpenEntry when intent.EntryId is { } openId:
                await OpenEntryByIdAsync(openId);
                break;
            case BookUnlockIntentKind.ReadEntry when intent.EntryId is { } readId:
                await OpenEntryByIdAsync(readId);
                OnEditorReadingRequested(this, EventArgs.Empty);
                break;
            case BookUnlockIntentKind.CreateEntry when intent.Date is { } date:
                if (intent.NeedsTemplateChoice)
                {
                    await Templates.LoadAsync();
                    TemplatePickerRequested?.Invoke(this, Templates);
                }
                else
                {
                    DiaryList.CurrentDate = date;
                    var entry = await DiaryList.CreateNewEntryAsync(intent.TemplateContent, intent.EditorMode);
                    if (entry is not null)
                    {
                        SetStatus("Shell.Status.NewDiary", UiFormat.Date(Localizer, entry.DiaryDate));
                    }
                }

                break;
            case BookUnlockIntentKind.ReturnToBookManagement:
            case BookUnlockIntentKind.ChangePassword:
            case BookUnlockIntentKind.CloseEncryption:
                // Management actions never auto-execute (R2.2); the
                // user opens diary-book management from Settings.
                SetStatus("Shell.Status.Ready");
                break;
            case BookUnlockIntentKind.OpenAccounting:
            case BookUnlockIntentKind.OpenAccountingQuick:
                OpenAccounting();
                break;
            case BookUnlockIntentKind.OpenReport:
                OpenReport(null);
                break;
            case BookUnlockIntentKind.OpenAiChat:
                OpenAiChat();
                break;
            case BookUnlockIntentKind.CopyEntry:
            case BookUnlockIntentKind.ShareEntry:
            case BookUnlockIntentKind.ExportEntry:
            case BookUnlockIntentKind.WholeBookBackup:
                SetStatus("Book.Login.Reconfirm");
                break;
        }
    }

    /// <summary>The template library (Phase 2 package B), shared by the picker / manager / save-as dialogs.</summary>
    public TemplateLibraryViewModel Templates { get; }

    /// <summary>View should show the template picker dialog; afterwards it calls <see cref="CreateEntryFromTemplateAsync"/> when a pick was made.</summary>
    public event EventHandler<TemplateLibraryViewModel>? TemplatePickerRequested;

    /// <summary>View should show the template manager dialog.</summary>
    public event EventHandler<TemplateLibraryViewModel>? TemplateManagerRequested;

    /// <summary>View should show the save-as-template name prompt for the open entry.</summary>
    public event EventHandler<TemplateLibraryViewModel>? SaveAsTemplateRequested;

    /// <summary>View should show the About dialog.</summary>

    /// <summary>View should close the host window.</summary>
    public event EventHandler? ExitRequested;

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

    private async Task InitializeAsync()
    {
        // Fire-and-forget from the constructor: a failure here (e.g. the
        // database layer on a new platform) must be captured in the crash
        // log and surfaced in the status bar, not vanish into an unobserved
        // task exception.
        CrashLog.Step("MainViewModel.InitializeAsync begin");
        try
        {
            SelectedSearchMood = SearchMoodOptions[0];
            await LoadLayoutPreferencesAsync();
            // Fail-closed init (R3.3/R7): session state is known
            // before any diary surface loads; locked means the
            // login dialog over emptied surfaces, no title list.
            if (_encryptionSession is not null)
            {
                await _encryptionSession.InitializeAsync();
            }

            _bookGate.MarkInitialized();
            NotifyBookGateChanged();
            // Remembered unlock (plan §2.3): the one cold-start
            // attempt runs before any surface loads or the login
            // dialog presents; the gate reads Unknown throughout.
            // Desktop custody is unsupported in F1 (DPAPI is F2),
            // so this is inert there today.
            await _bookGate.TryColdStartRememberedUnlockAsync();
            NotifyBookGateChanged();
            if (_bookGate.State == BookGateState.Locked)
            {
                ClearDiaryDerivedState();
                if (!_bookGate.IsPresenting)
                {
                    SubmitBookIntent(new BookUnlockIntent(
                        BookUnlockIntentKind.ShowBookTab, BookUnlockSource.DesktopShell));
                }
            }
            else
            {
                await RefreshBookSurfacesAsync();
            }

            // Cold remembered unlock succeeds with no pending intent;
            // the success path must still run — it resumes the FTS
            // index rebuild (lock cleared the plaintext index rows).
            // Gating on Pending left the job NotStarted and the
            // 「索引重建中」 notice stuck for the whole session.
            if (_bookGate.State == BookGateState.Unlocked)
            {
                await OnBookLoginSucceededAsync();
            }
            else if (_bookGate.State == BookGateState.Locked && _bookGate.IsPresenting && BookLogin is not null)
            {
                await BookLogin.BeginRoundAsync();
            }

            EditorStatus.Update(DiaryEditor.GetStatus());
            // Unified sync first (migration reconciles line flags),
            // then the diary coordinator's app-open round.
            _ = InitializeSyncAsync();

            // C1 first-use wizard: fail-safe check — existing users
            // are never intercepted; a genuine new user gets the
            // whole-window onboarding overlay (IsOpen drives it).
            if (BookSetupWizard is not null)
            {
                await BookSetupWizard.TryOpenAsync();
            }

            SetStatus("Shell.Status.Ready");
            CrashLog.Step("MainViewModel.InitializeAsync completed");
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MainViewModel.InitializeAsync", ex);
            CrashLog.Step("MainViewModel.InitializeAsync FAILED");
            SetStatus("Shell.Status.LoadFailed", ex.Message);
        }
    }

    private void RefreshRebuildingFlag()
    {
        // Same rule as the mobile search tab: the job's state, not a
        // live count. The job publishes from its background thread,
        // so the flag update is posted to the UI context.
        var rebuilding = _encryptionSession is { HasEncryption: true, IsUnlocked: true }
            && _rebuildJob is not null
            && _rebuildJob.State != DiaryBulkJobState.Completed;
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ =>
            {
                IsSearchIndexRebuilding = rebuilding;
                OnPropertyChanged(nameof(SearchIndexRebuildingNotice));
            }, null);
            return;
        }

        IsSearchIndexRebuilding = rebuilding;
        OnPropertyChanged(nameof(SearchIndexRebuildingNotice));
    }

    partial void OnIsSearchIndexRebuildingChanged(bool value)
    {
        OnPropertyChanged(nameof(SearchIndexRebuildingNotice));
    }

    /// <summary>
    /// Saves the encryption page's plaintext backup (Phase 3 B4): the
    /// page builds the document, the shell owns the file. The desktop
    /// export service writes into the app data directory; a null
    /// service (hand-built graphs) reports the failure on the status
    /// line instead of throwing.
    /// </summary>
    private async Task SavePlaintextBackupAsync(string fileName, string content)
    {
        if (_exportFileService is null)
        {
            SetStatus("Shell.Status.BackupFailed");
            return;
        }

        try
        {
            var path = await _exportFileService.SaveTextFileAsync(fileName, content);
            if (path is null)
            {
                SetStatus("Shell.Status.BackupFailed");
            }
            else
            {
                SetStatus("Shell.Status.BackupSaved", path);
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MainViewModel.SavePlaintextBackupAsync", ex);
            SetStatus("Shell.Status.BackupFailed");
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (!CanLoadBookSurfaces)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.ShowBookTab, BookUnlockSource.DesktopShell));
            return;
        }

        _encryptionSession?.Touch();
        var query = new DiarySearchQuery(
            Keyword: SearchKeyword.Trim(),
            CategoryId: SelectedSearchCategory?.IsUncategorized == true ? null : SelectedSearchCategory?.CategoryId,
            UncategorizedOnly: SelectedSearchCategory?.IsUncategorized ?? false,
            TagIds: _selectedTagIds.Count > 0 ? _selectedTagIds.ToList() : null,
            Mood: SelectedSearchMood?.Value,
            DateFrom: SearchFromDate is { } from ? DateOnly.FromDateTime(from.DateTime) : null,
            DateTo: SearchToDate is { } to ? DateOnly.FromDateTime(to.DateTime) : null);

        var hasFilters = query.UncategorizedOnly || query.CategoryId is not null || query.TagIds is { Count: > 0 }
            || query.Mood is not null || query.DateFrom is not null || query.DateTo is not null;
        if (query.Keyword.Length == 0 && !hasFilters)
        {
            await ClearSearchAsync();
            return;
        }

        var results = await _searchService.SearchAsync(query);
        SearchResults.Clear();
        foreach (var result in results)
        {
            SearchResults.Add(new SearchResultViewModel(result, query.Keyword, Localizer));
        }

        // Search results live in the entry-list mode only (see the
        // Show* surface flags): searching from the archive tree or
        // timeline switches the middle column back to the list so
        // the results are what the user sees. Session-only — the
        // persisted layout preference is not overwritten.
        ApplyListMode(SettingKeys.DefaultDesktopListMode);
        ExitDirectoryTab();
        IsSearchActive = true;
        SetStatus("Shell.Status.SearchResults", results.Count);
        RefreshRebuildingFlag();
    }

    [RelayCommand]
    private async Task ClearSearchAsync()
    {
        SearchKeyword = string.Empty;
        SearchResults.Clear();
        IsSearchActive = false;
        await DiaryList.LoadAsync();
        SetStatus("Shell.Status.Ready");
    }

    [RelayCommand]
    private async Task OpenSearchResultAsync(SearchResultViewModel? result)
    {
        if (result is not null)
        {
            await OpenEntryByIdAsync(result.EntryId);
        }
    }

    // ---- Favorites ----

    [RelayCommand]
    private async Task ShowFavoritesAsync()
    {
        ExitDirectoryTab();
        if (!CanLoadBookSurfaces)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.ShowBookTab, BookUnlockSource.DesktopShell));
            return;
        }

        await DiaryList.ApplyFilterAsync(new DiaryListFilter(FavoritesOnly: true));
        if (DiaryList.Entries.Count == 0)
        {
            SetStatus("Shell.Status.NoFavorites");
        }
        else
        {
            SetStatus("Shell.Status.Favorites", DiaryList.Entries.Count);
        }
    }

    [RelayCommand]
    private async Task ShowAllEntriesAsync()
    {
        ExitDirectoryTab();
        if (!CanLoadBookSurfaces)
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.ShowBookTab, BookUnlockSource.DesktopShell));
            return;
        }

        await DiaryList.LoadAsync();
        SetStatus("Shell.Status.ShowingAll");
    }

    // ---- Middle-column modes (entry list / archive / timeline) ----

    [RelayCommand]
    private void ShowEntryListMode()
    {
        ExitDirectoryTab();
        SetListMode(SettingKeys.DefaultDesktopListMode);
    }

    [RelayCommand]
    private void ShowArchiveMode()
    {
        ExitDirectoryTab();
        SetListMode("Archive");
    }

    [RelayCommand]
    private void ShowTimelineMode()
    {
        ExitDirectoryTab();
        SetListMode("Timeline");
    }

    private void SetListMode(string mode)
    {
        ApplyListMode(mode);
        PersistLayoutPreference(SettingKeys.DesktopListMode, mode);
    }

    // ---- Entry list groups (desktop redesign) ----

    public ObservableCollection<DiaryEntryGroupViewModel> EntryGroups { get; } = [];

    private void RebuildEntryGroups()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var buckets = new[]
        {
            (Key: "today", Title: Localizer.GetString("Panel.Today")),
            (Key: "yesterday", Title: Localizer.GetString("Panel.Yesterday")),
            (Key: "earlier", Title: Localizer.GetString("Panel.Earlier"))
        };
        var grouped = buckets.ToDictionary(bucket => bucket.Key, _ => new List<DiaryEntryListItemViewModel>());
        foreach (var entry in DiaryList.Entries)
        {
            var key = entry.DiaryDate >= today
                ? "today"
                : entry.DiaryDate == today.AddDays(-1)
                    ? "yesterday"
                    : "earlier";
            grouped[key].Add(new DiaryEntryListItemViewModel(
                entry, Localizer, ResolveCategoryName,
                clientId => Directories?.ClientDisplayName(clientId),
                DirectoryBadgeResolver)
            {
                IsSelected = DiaryList.SelectedEntry?.Id == entry.Id
            });
        }

        EntryGroups.Clear();
        var first = true;
        foreach (var bucket in buckets)
        {
            var items = grouped[bucket.Key];
            if (items.Count == 0)
            {
                continue;
            }

            // The mockup hangs the list-wide total on the first group
            // header only.
            EntryGroups.Add(new DiaryEntryGroupViewModel(
                bucket.Title,
                first ? Localizer.GetFormatString("List.TotalFormat", DiaryList.Entries.Count) : string.Empty,
                items));
            first = false;
        }
    }

    private string? ResolveCategoryName(Guid? categoryId)
    {
        return categoryId is null
            ? null
            : Categories.Items.FirstOrDefault(item => item.CategoryId == categoryId)?.Name;
    }

    private void SyncEntrySelection()
    {
        foreach (var group in EntryGroups)
        {
            foreach (var item in group.Items)
            {
                item.IsSelected = DiaryList.SelectedEntry?.Id == item.Entry.Id;
            }
        }
    }

    private async Task WaitForSaveThenNotifyEditorExitedAsync()
    {
        // Await the real in-flight local save task(s) (including
        // any save started for the previous entry before switching)
        // so EditorExit observes the committed PendingCount instead
        // of racing ahead and skipping the upload.
        try
        {
            await DiaryEditor.WaitForPendingSavesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash("MainViewModel.WaitForSaveThenNotifyEditorExitedAsync", ex);
        }

        if (_syncCoordinator is not null)
        {
            await _syncCoordinator.NotifyEditorExitedAsync().ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenEntryListItem(DiaryEntryListItemViewModel? item)
    {
        if (item is not null)
        {
            DiaryList.SelectedEntry = item.Entry;
        }
    }

    // ---- Filter chips (desktop redesign) ----
    // The structured search selections surface as removable amber
    // chips beside the filter button; the selections themselves stay
    // the single source of truth, the chips are projections.

    public bool HasCategoryFilter => SelectedSearchCategory is { } choice && (choice.CategoryId is not null || choice.IsUncategorized);

    public string CategoryFilterText => SelectedSearchCategory?.Name ?? string.Empty;

    public bool HasTagFilter => _selectedTagIds.Count > 0;

    public string TagFilterText => string.Join("、",
        SearchTagOptions.Where(o => o.TagId is { } id && _selectedTagIds.Contains(id)).Select(o => o.Name));

    public bool HasMoodFilter => SelectedSearchMood?.Value is not null;

    public string MoodFilterText => SelectedSearchMood?.Display ?? string.Empty;

    public bool HasDateFilter => SearchFromDate is not null || SearchToDate is not null;

    public string DateFilterText
    {
        get
        {
            var from = SearchFromDate is { } f ? UiFormat.Date(Localizer, DateOnly.FromDateTime(f.DateTime)) : "…";
            var to = SearchToDate is { } t ? UiFormat.Date(Localizer, DateOnly.FromDateTime(t.DateTime)) : "…";
            return $"{from} – {to}";
        }
    }

    public bool HasAnyFilter => HasCategoryFilter || HasTagFilter || HasMoodFilter || HasDateFilter;

    /// <summary>Badge on the filter button: active condition count.</summary>
    public int ActiveFilterCount =>
        (HasCategoryFilter ? 1 : 0) + _selectedTagIds.Count
        + (HasMoodFilter ? 1 : 0) + (HasDateFilter ? 1 : 0);

    public bool HasActiveFilterBadge => ActiveFilterCount > 0;

    public string ActiveFilterBadgeText => ActiveFilterCount.ToString();

    private void RefreshFilterChips()
    {
        OnPropertyChanged(nameof(HasCategoryFilter));
        OnPropertyChanged(nameof(CategoryFilterText));
        OnPropertyChanged(nameof(HasTagFilter));
        OnPropertyChanged(nameof(TagFilterText));
        OnPropertyChanged(nameof(HasMoodFilter));
        OnPropertyChanged(nameof(MoodFilterText));
        OnPropertyChanged(nameof(HasDateFilter));
        OnPropertyChanged(nameof(DateFilterText));
        OnPropertyChanged(nameof(HasAnyFilter));
        OnPropertyChanged(nameof(ActiveFilterCount));
        OnPropertyChanged(nameof(HasActiveFilterBadge));
        OnPropertyChanged(nameof(ActiveFilterBadgeText));
        SyncFilterChipStates();
        _ = UpdateFilterPreviewAsync();
    }

    private void SyncFilterChipStates()
    {
        foreach (var chip in CategoryFilterChips)
        {
            chip.IsSelected = Equals(chip.Choice, SelectedSearchCategory);
        }

        foreach (var chip in TagFilterChips)
        {
            chip.IsSelected = chip.Choice is TagChoice { TagId: { } id }
                ? _selectedTagIds.Contains(id)
                : _selectedTagIds.Count == 0;
        }

        foreach (var cloudTag in Tags.CloudTags)
        {
            cloudTag.IsSelected = _selectedTagIds.Contains(cloudTag.Id);
        }

        foreach (var chip in MoodFilterChips)
        {
            chip.IsSelected = Equals(chip.Choice, SelectedSearchMood);
        }

        foreach (var chip in DatePresetChips)
        {
            chip.IsSelected = chip.Choice is string preset && preset == _selectedDatePreset;
        }
    }

    private void RebuildFilterChips()
    {
        CategoryFilterChips.Clear();
        foreach (var option in SearchCategoryOptions)
        {
            CategoryFilterChips.Add(new FilterChipViewModel(option, option.Name));
        }

        TagFilterChips.Clear();
        foreach (var option in SearchTagOptions)
        {
            TagFilterChips.Add(new FilterChipViewModel(option, option.Name));
        }

        MoodFilterChips.Clear();
        foreach (var option in SearchMoodOptions)
        {
            MoodFilterChips.Add(new FilterChipViewModel(option, option.Display));
        }

        if (DatePresetChips.Count == 0)
        {
            DatePresetChips.Add(new FilterChipViewModel("all", Localizer.GetString("Search.DateAll")));
            DatePresetChips.Add(new FilterChipViewModel("month", Localizer.GetString("Search.DateThisMonth")));
            DatePresetChips.Add(new FilterChipViewModel("30d", Localizer.GetString("Search.DateLast30")));
            DatePresetChips.Add(new FilterChipViewModel("year", Localizer.GetString("Search.DateThisYear")));
        }

        SyncFilterChipStates();
    }

    [RelayCommand]
    private void SelectCategoryChip(FilterChipViewModel? chip)
    {
        if (chip is not null)
        {
            SelectedSearchCategory = chip.Choice as CategoryChoice;
        }
    }

    [RelayCommand]
    private void ToggleTagChip(FilterChipViewModel? chip)
    {
        if (chip is null)
        {
            return;
        }

        if (chip.Choice is TagChoice { TagId: { } id })
        {
            if (!_selectedTagIds.Remove(id))
            {
                _selectedTagIds.Add(id);
            }
        }
        else
        {
            _selectedTagIds.Clear();
        }

        RefreshFilterChips();
    }

    /// <summary>
    /// Left-rail tag cloud: clicking a tag filters the entry list
    /// by it immediately (same _selectedTagIds state as the filter
    /// flyout chips, so both surfaces stay in sync); clicking again
    /// removes it. The cloud used to be static text — visible but
    /// not clickable (2026-12-21 user report).
    /// </summary>
    [RelayCommand]
    private async Task ToggleCloudTagAsync(TagItemViewModel? tag)
    {
        if (tag is null || !CanLoadBookSurfaces)
        {
            return;
        }

        if (!_selectedTagIds.Remove(tag.Id))
        {
            _selectedTagIds.Add(tag.Id);
        }

        RefreshFilterChips();
        await ReapplySearchAsync();
    }

    [RelayCommand]
    private void SelectMoodChip(FilterChipViewModel? chip)
    {
        if (chip is not null)
        {
            SelectedSearchMood = chip.Choice as EntryMetaOption;
        }
    }

    [RelayCommand]
    private void SelectDatePreset(FilterChipViewModel? chip)
    {
        if (chip is null)
        {
            return;
        }

        _selectedDatePreset = chip.Choice as string ?? "all";
        var today = DateOnly.FromDateTime(DateTime.Now);
        (SearchFromDate, SearchToDate) = _selectedDatePreset switch
        {
            "month" => (ToOffset(new DateOnly(today.Year, today.Month, 1)), ToOffset(today)),
            "30d" => (ToOffset(today.AddDays(-29)), ToOffset(today)),
            "year" => (ToOffset(new DateOnly(today.Year, 1, 1)), ToOffset(today)),
            _ => ((DateTimeOffset?)null, (DateTimeOffset?)null),
        };
        RefreshFilterChips();

        static DateTimeOffset ToOffset(DateOnly date) =>
            new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    }

    /// <summary>Live count in the flyout footer: will-show N entries.</summary>
    private async Task UpdateFilterPreviewAsync()
    {
        if (!CanLoadBookSurfaces)
        {
            FilterPreviewText = string.Empty;
            return;
        }

        try
        {
            var query = new DiarySearchQuery(
                Keyword: SearchKeyword.Trim(),
                CategoryId: SelectedSearchCategory?.IsUncategorized == true ? null : SelectedSearchCategory?.CategoryId,
                UncategorizedOnly: SelectedSearchCategory?.IsUncategorized ?? false,
                TagIds: _selectedTagIds.Count > 0 ? _selectedTagIds.ToList() : null,
                Mood: SelectedSearchMood?.Value,
                DateFrom: SearchFromDate is { } from ? DateOnly.FromDateTime(from.DateTime) : null,
                DateTo: SearchToDate is { } to ? DateOnly.FromDateTime(to.DateTime) : null);
            if (query.Keyword.Length == 0 && !HasAnyFilter)
            {
                FilterPreviewText = Localizer.GetFormatString("Search.WillShowFormat", DiaryList.Entries.Count);
                return;
            }

            var results = await _searchService.SearchAsync(query);
            FilterPreviewText = Localizer.GetFormatString("Search.WillShowFormat", results.Count);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MainViewModel.UpdateFilterPreviewAsync", ex);
        }
    }

    partial void OnSelectedSearchCategoryChanged(CategoryChoice? value) => RefreshFilterChips();

    partial void OnSelectedSearchTagChanged(TagChoice? value) => RefreshFilterChips();

    partial void OnSelectedSearchMoodChanged(EntryMetaOption? value) => RefreshFilterChips();

    partial void OnSearchFromDateChanged(DateTimeOffset? value) => RefreshFilterChips();

    partial void OnSearchToDateChanged(DateTimeOffset? value) => RefreshFilterChips();

    private async Task ReapplySearchAsync()
    {
        if (SearchKeyword.Trim().Length == 0 && !HasAnyFilter)
        {
            await ClearSearchAsync();
        }
        else
        {
            await SearchAsync();
        }
    }

    [RelayCommand]
    private async Task ClearCategoryFilterAsync()
    {
        SelectedSearchCategory = SearchCategoryOptions.FirstOrDefault();
        await ReapplySearchAsync();
    }

    [RelayCommand]
    private async Task ClearTagFilterAsync()
    {
        _selectedTagIds.Clear();
        RefreshFilterChips();
        await ReapplySearchAsync();
    }

    [RelayCommand]
    private async Task ClearMoodFilterAsync()
    {
        SelectedSearchMood = SearchMoodOptions.FirstOrDefault();
        await ReapplySearchAsync();
    }

    [RelayCommand]
    private async Task ClearDateFilterAsync()
    {
        _selectedDatePreset = "all";
        SearchFromDate = null;
        SearchToDate = null;
        await ReapplySearchAsync();
    }

    [RelayCommand]
    private async Task ClearAllFiltersAsync()
    {
        SelectedSearchCategory = SearchCategoryOptions.FirstOrDefault();
        _selectedTagIds.Clear();
        SelectedSearchMood = SearchMoodOptions.FirstOrDefault();
        _selectedDatePreset = "all";
        SearchFromDate = null;
        SearchToDate = null;
        RefreshFilterChips();
        await ClearSearchAsync();
    }

    // ---- File menu ----

    [RelayCommand]
    private async Task NewDiaryAsync()
    {
        // Ctrl+N is diary-scoped: on other module pages it must not
        // silently create an entry behind the visible page.
        if (!IsDiaryModule)
        {
            return;
        }

        // The plain New action applies the default template when one
        // is marked (Phase 2 package B); otherwise the entry is blank.
        // C2 R1.2/R2.4: parameters are captured before the gate and
        // nothing mutates while login is pending or cancelled.
        var defaultTemplate = await _templateService.GetDefaultAsync();
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.CreateEntry, BookUnlockSource.DesktopShell,
                Date: DiaryList.CurrentDate, TemplateContent: defaultTemplate?.Content));
            return;
        }

        var entry = await DiaryList.CreateNewEntryAsync(defaultTemplate?.Content);
        if (entry is null)
        {
            return;
        }

        _encryptionSession?.Touch();
        SetStatus("Shell.Status.NewDiary", UiFormat.Date(Localizer, entry.DiaryDate));
    }

    [RelayCommand]
    private async Task NewFromTemplateAsync()
    {
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.CreateEntry, BookUnlockSource.DesktopShell,
                Date: DiaryList.CurrentDate, NeedsTemplateChoice: true));
            return;
        }

        await Templates.LoadAsync();
        TemplatePickerRequested?.Invoke(this, Templates);
    }

    [RelayCommand]
    private async Task ManageTemplatesAsync()
    {
        await Templates.LoadAsync();
        TemplateManagerRequested?.Invoke(this, Templates);
    }

    [RelayCommand]
    private async Task SaveAsTemplateAsync()
    {
        await SaveAsTemplateCoreAsync();
    }

    /// <summary>Shared by the Diary menu command and the editor header's "⋯" menu (redesign).</summary>
    private async Task SaveAsTemplateCoreAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            SetStatus("Shell.Status.OpenEntryFirst");
            return;
        }

        await Templates.LoadAsync();
        SaveAsTemplateRequested?.Invoke(this, Templates);
    }

    /// <summary>The editor header "⋯" menu's delete: removes the open entry through the diary list's own delete path.</summary>
    private async Task DeleteCurrentEntryAsync()
    {
        if (DiaryEditor.CurrentEntryId is not { } entryId)
        {
            return;
        }

        if (DiaryList.SelectedEntry?.Id != entryId)
        {
            var entry = DiaryList.Entries.FirstOrDefault(candidate => candidate.Id == entryId);
            if (entry is null)
            {
                return;
            }

            DiaryList.SelectedEntry = entry;
        }

        await DiaryList.DeleteCommand.ExecuteAsync(null);
    }

    /// <summary>Completes the picker dialog: create an entry from the picked template (null = blank).</summary>
    public async Task CreateEntryFromTemplateAsync(DiaryTemplate? template)
    {
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.CreateEntry, BookUnlockSource.DesktopShell,
                Date: DiaryList.CurrentDate, TemplateContent: template?.Content));
            return;
        }

        var entry = await DiaryList.CreateNewEntryAsync(template?.Content);
        if (entry is null)
        {
            return;
        }

        _encryptionSession?.Touch();
        SetStatus("Shell.Status.NewDiary", UiFormat.Date(Localizer, entry.DiaryDate));
    }

    /// <summary>Status update after the save-as-template dialog captured the open entry.</summary>
    public void NotifyTemplateSaved() => SetStatus("Templates.SavedStatus");

    [RelayCommand]
    private void Save()
    {
        if (!IsDiaryModule)
        {
            return;
        }

        DiaryEditor.RequestSave();
    }

    [RelayCommand]
    private void Exit()
    {
        ExitRequested?.Invoke(this, EventArgs.Empty);
    }

    // ---- Edit menu ----

    [RelayCommand]
    private void Undo()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.Undo);
    }

    [RelayCommand]
    private void Redo()
    {
        DiaryEditor.RequestEditorCommand(EditorCommands.Redo);
    }

    // ---- View menu ----

    [RelayCommand]
    private void FocusSearch()
    {
        // Ctrl+F / Ctrl+K are diary-scoped like Ctrl+N.
        if (IsDiaryModule)
        {
            FocusSearchRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    [RelayCommand]
    private async Task GoToTodayAsync()
    {
        ExitDirectoryTab();
        var today = DateOnly.FromDateTime(DateTime.Now);
        await Calendar.LoadAsync(today);
        await DiaryList.LoadByDateAsync(today);
        SetStatus("Shell.Status.SelectedDate", UiFormat.Date(Localizer, today));
    }

    // ---- Diary menu ----

    [RelayCommand]
    private async Task WriteTodaysDiaryAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var defaultTemplate = await _templateService.GetDefaultAsync();
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            // Gate before touching Calendar/CurrentDate (R2.4).
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.CreateEntry, BookUnlockSource.DesktopShell,
                Date: today, TemplateContent: defaultTemplate?.Content));
            return;
        }

        ExitDirectoryTab();
        ShowEntryListMode();
        await SwitchToModuleAsync(DesktopModule.Diary);
        await Calendar.LoadAsync(today);
        DiaryList.CurrentDate = today;
        var entry = await DiaryList.CreateNewEntryAsync(defaultTemplate?.Content);
        if (entry is null)
        {
            return;
        }

        _encryptionSession?.Touch();
        SetStatus("Shell.Status.NewDiary", UiFormat.Date(Localizer, entry.DiaryDate));
    }

    [RelayCommand]
    private async Task PreviousDayAsync()
    {
        await NavigateToDateAsync(Calendar.SelectedDate.AddDays(-1));
    }

    [RelayCommand]
    private async Task NextDayAsync()
    {
        await NavigateToDateAsync(Calendar.SelectedDate.AddDays(1));
    }

    private async Task NavigateToDateAsync(DateOnly date)
    {
        await Calendar.LoadAsync(date);
        await DiaryList.LoadByDateAsync(date);
        SetStatus("Shell.Status.SelectedDate", UiFormat.Date(Localizer, date));
    }

    // ---- Insert menu ----

    [RelayCommand]
    private async Task InsertImageAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            SetStatus("Shell.Status.OpenEntryFirst");
            return;
        }

        var files = await _filePickerService.PickFilesAsync(
            new FilePickerRequest(Localizer.GetString("Dialog.InsertImage"), ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp"]));
        var path = files.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            var result = await DiaryEditor.InsertImageFromFileAsync(bytes, Path.GetFileName(path));
            SetStatus(result is null ? "Shell.Status.InsertFailed" : "Shell.Status.ImageInserted");
        }
        catch (Exception ex)
        {
            SetStatus("Shell.Status.InsertFailedDetail", ex.Message);
        }
    }

    [RelayCommand]
    private async Task InsertAttachmentAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            SetStatus("Shell.Status.OpenEntryFirst");
            return;
        }

        var files = await _filePickerService.PickFilesAsync(
            new FilePickerRequest(Localizer.GetString("Dialog.InsertAttachment"), ["*.*"], Localizer.GetString("Dialog.FileTypeAllFiles")));
        var path = files.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            // Check the size before reading: the pick path is
            // whole-file-in-memory by design, valid only under the
            // attachment cap.
            if (new FileInfo(path).Length > Shiguang.Core.Attachments.AttachmentLimits.MaxFileSizeBytes)
            {
                SetStatus("Shell.Status.AttachmentTooLarge");
                return;
            }

            var bytes = await File.ReadAllBytesAsync(path);
            var result = await DiaryEditor.InsertAttachmentFromFileAsync(bytes, Path.GetFileName(path));
            SetStatus(result is null ? "Shell.Status.InsertFailed" : "Shell.Status.AttachmentInserted");
        }
        catch (Shiguang.Core.Attachments.AttachmentTooLargeException)
        {
            SetStatus("Shell.Status.AttachmentTooLarge");
        }
        catch (Exception ex)
        {
            SetStatus("Shell.Status.InsertFailedDetail", ex.Message);
        }
    }

    // ---- Insert menu: tables (phase 1) ----
    // The table commands run on the active document surface
    // through the one editor-command channel (rich: JS exec;
    // Vditor: insertValue / page tableOp; native: source
    // transform). The row/column/delete commands are no-ops
    // outside a table — the menu hides them there — so no guard
    // beyond an open entry is needed.

    [RelayCommand]
    private void InsertTable()
    {
        if (!DiaryEditor.HasEntry)
        {
            SetStatus("Shell.Status.OpenEntryFirst");
            return;
        }

        DiaryEditor.RequestEditorCommand(EditorCommands.TableInsert);
    }

    [RelayCommand]
    private void InsertTableRowAbove()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableRowAbove);
        }
    }

    [RelayCommand]
    private void InsertTableRowBelow()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableRowBelow);
        }
    }

    [RelayCommand]
    private void InsertTableColumnLeft()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableColumnLeft);
        }
    }

    [RelayCommand]
    private void InsertTableColumnRight()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableColumnRight);
        }
    }

    [RelayCommand]
    private void DeleteTableRow()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableRowDelete);
        }
    }

    [RelayCommand]
    private void DeleteTableColumn()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableColumnDelete);
        }
    }

    [RelayCommand]
    private void DeleteTable()
    {
        if (DiaryEditor.HasEntry)
        {
            DiaryEditor.RequestEditorCommand(EditorCommands.TableDelete);
        }
    }

    // ---- Format menu (font family / size are set directly on DiaryEditor) ----

    [RelayCommand]
    private void SetFontFamily(string? fontFamily)
    {
        if (!string.IsNullOrWhiteSpace(fontFamily))
        {
            DiaryEditor.SelectedFontFamily = fontFamily;
        }
    }

    [RelayCommand]
    private void SetFontSize(int fontSize)
    {
        if (fontSize > 0)
        {
            DiaryEditor.SelectedFontSize = fontSize;
        }
    }

    // ---- Tools menu ----

    /// <summary>
    /// Directories + AI access (desktop sidebar chips + settings AI
    /// page share this instance so badges/grants never drift).
    /// </summary>
    public DirectoriesViewModel? Directories { get; }

    /// <summary>"全部" navigation: back to the scoped list + editor.</summary>
    [RelayCommand]
    private async Task SelectAllDiaryChipAsync()
    {
        ExitDirectoryTab();
        ShowEntryListModeCommand.Execute(null);
        await DiaryList.LoadAsync();
    }

    private async Task OpenDirectoryEntryAsync(Guid entryId)
    {
        var entry = DiaryList.Entries.FirstOrDefault(e => e.Id == entryId);
        if (entry is null)
        {
            entry = await _diaryRepository.GetByIdAsync(entryId);
            if (entry is not null)
            {
                await DiaryList.LoadDirectoryAsync(entry.DirectoryId, entryId);
                entry = DiaryList.Entries.FirstOrDefault(e => e.Id == entryId) ?? entry;
            }
        }

        if (entry is not null)
        {
            DiaryList.SelectedEntry = entry;
            EnterDirectoryEditing(entry.Id);
        }
    }

    private async Task CreateEntryInDirectoryAsync(Guid directoryId)
    {
        await DiaryList.LoadDirectoryAsync(directoryId);
        var entry = await DiaryList.CreateNewEntryAsync(
            reloadList: false, directoryId: directoryId);
        if (entry is not null)
        {
            DiaryList.SelectedEntry = entry;
            EnterDirectoryEditing(entry.Id);
            // The middle column's direct list gains the new entry.
            if (Directories is not null)
            {
                await Directories.LoadAsync();
            }
        }
    }

    /// <summary>Whole-window desktop settings page VM (created on first open).</summary>
    public DesktopSettingsViewModel? DesktopSettings { get; private set; }

    /// <summary>Raised when the settings page should cover the shell.</summary>
    public event EventHandler? DesktopSettingsRequested;

    private DesktopSettingsViewModel EnsureDesktopSettings()
    {
        if (DesktopSettings is null)
        {
            DesktopSettings = new DesktopSettingsViewModel(
                new SettingsViewModel(_settingsService, _localizer, _themeService, _factoryReset),
                AboutPage,
                _settingsService,
                _localizer,
                sync: SyncSettings,
                reminders: _reminders,
                book: DiaryEncryption,
                accounting: Accounting,
                vault: Vault,
                ai: AiChat,
                directories: Directories,
                openAccounting: () => OpenAccountingCommand.Execute(null),
                openVault: () => OpenVaultCommand.Execute(null),
                uiFontChanged: font => UiFontFamily = font);
            OnPropertyChanged(nameof(DesktopSettings));
        }

        return DesktopSettings;
    }

    /// <summary>Interface font chosen in settings (applied by the shell view).</summary>
    [ObservableProperty]
    private string _uiFontFamily = "Default";

    [RelayCommand]
    private void OpenSettings()
    {
        EnsureDesktopSettings().OpenAt(fromSyncEntry: false);
        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The title bar's WebDAV capsule opens the settings page at 同步.</summary>
    [RelayCommand]
    private void OpenSync()
    {
        EnsureDesktopSettings().OpenAt(fromSyncEntry: true);
        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Main-window vault-join banner: open settings at 同步 and go
    /// straight into the vault-join verification (or the vault
    /// surface when a local vault already exists — the settings
    /// view-model owns that split).
    /// </summary>
    [RelayCommand]
    private void OpenVaultJoinFromBanner()
    {
        var settings = EnsureDesktopSettings();
        settings.OpenAt(fromSyncEntry: true);
        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
        settings.VaultConflictJoinCommand.Execute(null);
    }

    // The four middle-column surfaces share one grid cell, so
    // their visibility must be mutually exclusive by construction:
    // exactly one Show* flag is true at any time. Search results
    // belong to list mode — switching to archive/timeline hides
    // them (the search itself is kept and reappears on return to
    // the list) instead of stacking the tree over the results.
    /// <summary>Entry groups show only in list mode while no search is running.</summary>
    public bool ShowEntryGroups => IsEntryListMode && !IsSearchActive;

    /// <summary>Search results show only in list mode while a search is running.</summary>
    public bool ShowSearchResults => IsEntryListMode && IsSearchActive;

    /// <summary>The archive tree shows only in archive mode.</summary>
    public bool ShowArchiveTree => IsArchiveMode;

    /// <summary>The timeline shows only in timeline mode.</summary>
    public bool ShowTimelineDays => IsTimelineMode;

    partial void OnIsEntryListModeChanged(bool value) => NotifyListSurfacesChanged();

    partial void OnIsArchiveModeChanged(bool value) => NotifyListSurfacesChanged();

    partial void OnIsTimelineModeChanged(bool value) => NotifyListSurfacesChanged();

    partial void OnIsSearchActiveChanged(bool value) => NotifyListSurfacesChanged();

    private void NotifyListSurfacesChanged()
    {
        OnPropertyChanged(nameof(ShowEntryGroups));
        OnPropertyChanged(nameof(ShowSearchResults));
        OnPropertyChanged(nameof(ShowArchiveTree));
        OnPropertyChanged(nameof(ShowTimelineDays));
        OnPropertyChanged(nameof(ShowDirectories));
    }

    private void OnEditorReadingRequested(object? sender, EventArgs e)
    {
        if (DiaryEditor.CurrentEntry is not { } entry || _documentService is null || _markdownRenderer is null)
        {
            return;
        }

        // Phase 3 B4 (plan §六): reading mode opens the unlock page
        // first for a locked encrypted entry — the editor normally
        // holds no entry while locked (it empties on lock), so this
        // is the defensive arm of the gate.
        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.ReadEntry, BookUnlockSource.DesktopShell, EntryId: entry.Id));
            SetStatus("Shell.Status.EntryLocked");
            return;
        }

        var viewModel = ReadingViewModel.Create(
            entry,
            _documentService,
            _markdownRenderer,
            _themeService?.GetEditorPalette() ?? Theming.EditorPalette.Dark,
            DiaryEditor.SelectedFontFamily,
            DiaryEditor.SelectedFontSize,
            _localizer);
        viewModel.DayCardLedgerRequested += (_, _) => OpenAccounting();
        if (Accounting is not null)
        {
            _ = LoadReadingDayCardAsync(viewModel);
        }

        EntryReadingRequested?.Invoke(this, viewModel);
    }

    private async Task LoadReadingDayCardAsync(ReadingViewModel viewModel)
    {
        if (Accounting is not null)
        {
            viewModel.SetDayCard(await Accounting.DayCardAsync(viewModel.DiaryDate));
        }
    }

    [RelayCommand]
    private async Task OpenServers() => await SwitchToModuleAsync(DesktopModule.Ssh);

    [RelayCommand]
    private async Task OpenReader() => await SwitchToModuleAsync(DesktopModule.Reader);

    [RelayCommand]
    private async Task OpenVault()
    {
        if (Vault is not null)
        {
            await SwitchToModuleAsync(DesktopModule.Vault);
        }
    }

    [RelayCommand]
    private void OpenAccounting()
    {
        if (Accounting is null)
        {
            return;
        }

        if (_encryptionSession is { HasEncryption: true, IsUnlocked: false })
        {
            // 快记先解锁 / 锁定零金额.
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenAccounting, BookUnlockSource.DesktopShell));
            return;
        }

        _ = SwitchToModuleAsync(DesktopModule.Accounting);
    }

    [RelayCommand]
    private void OpenReport() => OpenReport(null);

    private void OpenReport(string? presetMonth)
    {
        if (Report is null)
        {
            return;
        }

        if (_encryptionSession is { HasEncryption: true, IsUnlocked: false })
        {
            // Locked = zero amounts / no diary facts.
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenReport, BookUnlockSource.DesktopShell));
            return;
        }

        _ = OpenReportPageAsync(presetMonth);
    }

    [RelayCommand]
    private void OpenAiChat()
    {
        if (AiChat is null)
        {
            return;
        }

        if (_encryptionSession is { HasEncryption: true, IsUnlocked: false })
        {
            // Locked = AI unavailable, memory cleared.
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenAiChat, BookUnlockSource.DesktopShell));
            return;
        }

        _ = SwitchToModuleAsync(DesktopModule.AiChat);
    }

    /// <summary>Source tap inside the AI window: open that entry in the editor.</summary>
    public async Task OpenAiChatEntryAsync(Guid entryId) =>
        await OpenEntryByIdAsync(entryId);

    /// <summary>大事记 tap inside the report window: open that entry in the editor.</summary>
    public async Task OpenReportEntryAsync(Guid entryId) =>
        await OpenEntryByIdAsync(entryId);

    // ---- Help menu ----

    [RelayCommand]
    private void About()
    {
        // About lives in the whole-window settings page now.
        EnsureDesktopSettings().SelectCategoryCommand.Execute(
            DesktopSettingsCategory.About);
        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task OpenNavigationAsync(ShellNavigationItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        foreach (var navigationItem in NavigationItems)
        {
            navigationItem.IsSelected = navigationItem == item;
        }

        switch (item.Route)
        {
            case "Home":
            case "All":
                ShowEntryListMode();
                await ShowAllEntriesAsync();
                return;
            case "Favorites":
                ShowEntryListMode();
                await ShowFavoritesAsync();
                return;
            case "Calendar":
                IsCalendarExpanded = true;
                await GoToTodayAsync();
                return;
            case "Timeline":
                ShowTimelineMode();
                return;
            case "Settings":
                OpenSettings();
                return;
        }

        SetStatus("Shell.Status.NotImplemented", item.Title);
    }

    [RelayCommand]
    private async Task OpenArchiveNodeAsync(ArchiveNodeViewModel? node)
    {
        if (node?.EntryId is not { } entryId)
        {
            return;
        }

        await OpenEntryByIdAsync(entryId, node.Date);
    }

    /// <summary>
    /// Shared "open this entry" path for archive nodes, timeline entries,
    /// on-this-day items and search results: select the entry's date in the
    /// calendar and list, then navigate the editor to it.
    ///
    /// Phase 3 B4 (plan §六): a locked encrypted entry opens the unlock
    /// page instead of an editor holding its empty placeholder.
    /// </summary>
    private async Task OpenEntryByIdAsync(Guid entryId, DateOnly? preferredDate = null)
    {
        var entry = await _diaryRepository.GetByIdAsync(entryId);
        if (entry is null)
        {
            SetStatus("Shell.Status.EntryNotFound");
            return;
        }

        if (DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenEntry, BookUnlockSource.DesktopShell, EntryId: entryId));
            SetStatus("Shell.Status.EntryLocked");
            return;
        }

        ExitDirectoryTab();
        _encryptionSession?.Touch();
        var entryDate = preferredDate ?? entry.DiaryDate;
        await Calendar.LoadAsync(entryDate);
        await DiaryList.LoadByDateAsync(entryDate, entry.Id);
        _navigationService.NavigateTo(NavigationRoutes.DiaryEditor, entry);
        SetStatus("Shell.Status.Opened", UiFormat.Title(Localizer, entry.Title));
    }

    private void OnEntrySelected(object? sender, DiaryEntry? entry)
    {
        // Same lock gate as OpenEntryByIdAsync: a list click on a
        // locked encrypted entry goes to the unlock page, not to an
        // editor holding the empty placeholder.
        if (entry is not null && DiaryEntryLockGate.IsBookLocked(_encryptionSession))
        {
            SubmitBookIntent(new BookUnlockIntent(
                BookUnlockIntentKind.OpenEntry, BookUnlockSource.DesktopShell, EntryId: entry.Id));
            SetStatus("Shell.Status.EntryLocked");
            return;
        }

        if (entry is not null)
        {
            _encryptionSession?.Touch();
        }

        if (entry is { ContentLoaded: false })
        {
            // Metadata-only list row (unlock-performance fix): hydrate
            // exactly this entry's body before the editor sees it —
            // the editor must never hold (or save) the empty
            // placeholder. Generation-guarded so fast clicking cannot
            // land a stale entry in the editor.
            var generation = ++_entryHydrationGeneration;
            _ = HydrateAndOpenAsync(entry.Id, generation);
            return;
        }

        _entryHydrationGeneration++;
        _navigationService.NavigateTo(NavigationRoutes.DiaryEditor, entry);
    }

    private int _entryHydrationGeneration;

    private async Task HydrateAndOpenAsync(Guid entryId, int generation)
    {
        try
        {
            var full = await _diaryRepository.GetByIdAsync(entryId);
            if (generation != _entryHydrationGeneration
                || DiaryList.SelectedEntry?.Id != entryId)
            {
                return;
            }

            if (full is null)
            {
                SetStatus("Shell.Status.EntryNotFound");
                return;
            }

            // Swap the hydrated instance into the list row (selection
            // event suppressed inside) so later saves/autosave work on
            // the full entry, then open it.
            await DiaryList.UpdateEntryInPlaceAsync(entryId);
            if (generation != _entryHydrationGeneration)
            {
                return;
            }

            _navigationService.NavigateTo(
                NavigationRoutes.DiaryEditor,
                DiaryList.SelectedEntry?.Id == entryId ? DiaryList.SelectedEntry : full);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MainViewModel.HydrateAndOpenAsync", ex);
        }
    }

    private async void OnEntriesChanged(object? sender, EventArgs e)
    {
        if (!CanLoadBookSurfaces)
        {
            return;
        }

        var (allSnapshot, diarySnapshot, visibleSnapshot) =
            await FetchSnapshotsAsync();
        await Calendar.LoadAsync(snapshot: visibleSnapshot);
        await Tags.LoadAsync();
        await Archive.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        await Categories.LoadAsync(allEntriesSnapshot: allSnapshot);
        await Timeline.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        await Statistics.LoadAsync(diarySnapshot, visibleSnapshot);
        await RefreshSearchFilterOptionsAsync();
        RebuildEntryGroups();
        SetStatus("Shell.Status.Updated");
    }

    private async void OnCategoryFilterChanged(object? sender, DiaryListFilter? filter)
    {
        ExitDirectoryTab();
        if (!CanLoadBookSurfaces)
        {
            return;
        }

        if (filter is null)
        {
            await DiaryList.LoadAsync();
            SetStatus("Shell.Status.ShowingAll");
        }
        else
        {
            await DiaryList.ApplyFilterAsync(filter);
            if (DiaryList.Entries.Count == 0)
            {
                SetStatus("Shell.Status.NoCategoryMatch");
            }
            else
            {
                SetStatus("Shell.Status.Filtered", DiaryList.Entries.Count);
            }
        }
    }

    private async void OnCategoriesChanged(object? sender, EventArgs e)
    {
        await DiaryEditor.RefreshCategoriesAsync();
        await RefreshSearchFilterOptionsAsync();
    }

    private async void OnPanelEntryOpenRequested(object? sender, Guid entryId)
    {
        // Opening an on-this-day entry from the month flyout closes
        // it (review must-fix 6); timeline opens are unaffected —
        // the flyout is already closed then.
        IsCalendarExpanded = false;
        await OpenEntryByIdAsync(entryId);
    }

    private async Task RefreshSearchFilterOptionsAsync()
    {
        var selectedCategoryId = SelectedSearchCategory?.CategoryId;
        var wasUncategorized = SelectedSearchCategory?.IsUncategorized ?? false;
        SearchCategoryOptions.Clear();
        SearchCategoryOptions.Add(new CategoryChoice(null, Localizer.GetString("Search.AllCategories")));
        SearchCategoryOptions.Add(new CategoryChoice(null, Localizer.GetString("Search.Uncategorized"), IsUncategorized: true));
        foreach (var item in Categories.Items.Where(item => item.IsRealCategory))
        {
            SearchCategoryOptions.Add(new CategoryChoice(item.CategoryId, item.Name));
        }

        SelectedSearchCategory = wasUncategorized
            ? SearchCategoryOptions[1]
            : SearchCategoryOptions.FirstOrDefault(option => !option.IsUncategorized && option.CategoryId == selectedCategoryId)
                ?? SearchCategoryOptions[0];

        SearchTagOptions.Clear();
        SearchTagOptions.Add(new TagChoice(null, Localizer.GetString("Search.AllTags")));
        foreach (var item in Tags.Tags.Skip(1))
        {
            SearchTagOptions.Add(new TagChoice(item.Id, item.Name));
        }

        _selectedTagIds.RemoveWhere(id => SearchTagOptions.All(option => option.TagId != id));
        RebuildFilterChips();
        RefreshFilterChips();
    }

    private async void OnCalendarDateSelected(object? sender, DateOnly date)
    {
        // Picking a day in the month flyout closes it (review
        // must-fix 6); week-strip picks find it already closed.
        IsCalendarExpanded = false;
        if (!CanLoadBookSurfaces)
        {
            return;
        }

        await DiaryList.LoadByDateAsync(date);
        SetStatus("Shell.Status.SelectedDate", UiFormat.Date(Localizer, date));
    }

    private async Task OnEntrySavedAsync(DiaryEntry entry)
    {
        if (!CanLoadBookSurfaces)
        {
            return;
        }

        var (allSnapshot, diarySnapshot, visibleSnapshot) =
            await FetchSnapshotsAsync();
        await DiaryList.RefreshAsync(entry.Id, visibleSnapshot);
        await Calendar.LoadAsync(entry.DiaryDate, visibleSnapshot);
        await Tags.LoadAsync();
        await Archive.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        await Categories.LoadAsync(allEntriesSnapshot: allSnapshot);
        await Timeline.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        await Statistics.LoadAsync(diarySnapshot, visibleSnapshot);
        await RefreshSearchFilterOptionsAsync();
        await DiaryEditor.RefreshStatusCountsAsync();
        EditorStatus.Update(DiaryEditor.GetStatus());
        SetStatus("Shell.Status.Saved");
    }

    private async Task OnEntryAutoSavedAsync(DiaryEntry entry)
    {
        if (!CanLoadBookSurfaces)
        {
            return;
        }

        // Quiet refresh only: never reload the list selection or the editor
        // document, so auto-save cannot disturb typing.
        await DiaryList.UpdateEntryInPlaceAsync(entry.Id);
        var (allSnapshot, diarySnapshot, visibleSnapshot) =
            await FetchSnapshotsAsync();
        await Categories.LoadAsync(allEntriesSnapshot: allSnapshot);
        await Timeline.LoadAsync(visibleSnapshot, DirectoryBadgeResolver);
        await Statistics.LoadAsync(diarySnapshot, visibleSnapshot);
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private void OnEditorStatusChanged(object? sender, EventArgs e)
    {
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private void OnNavigated(object? sender, NavigationRequest request)
    {
        if (request.Route == NavigationRoutes.DiaryEditor)
        {
            DiaryEditor.LoadEntry(request.Parameter as DiaryEntry);
        }
    }

    protected override void OnLanguageChanged()
    {
        SetStatus(_statusKey, _statusArgs);
        foreach (var item in NavigationItems)
        {
            item.ApplyTitle(Localizer.GetString(item.TitleKey));
        }

        RebuildEntryGroups();
        RefreshFilterChips();

        DatePresetChips.Clear();
        RebuildSearchMoodOptions();
        foreach (var result in SearchResults)
        {
            result.ApplyLanguage();
        }

        _ = RefreshSearchFilterOptionsAsync();
        base.OnLanguageChanged();
    }

    private void SetStatus(string key, params object?[] args)
    {
        _statusKey = key;
        _statusArgs = args;
        StatusMessage = args.Length == 0 ? Localizer.GetString(key) : Localizer.GetFormatString(key, args);
    }

    private void RebuildSearchMoodOptions()
    {
        var selected = SelectedSearchMood?.Value;
        SearchMoodOptions =
        [
            new EntryMetaOption(null, Localizer.GetString("Search.AllMoods")),
            .. DiaryMoods.All.Select(mood => new EntryMetaOption(mood, UiFormat.Mood(Localizer, mood))),
        ];
        OnPropertyChanged(nameof(SearchMoodOptions));
        SelectedSearchMood = SearchMoodOptions.FirstOrDefault(option => option.Value == selected) ?? SearchMoodOptions[0];
        RebuildFilterChips();
    }
}
