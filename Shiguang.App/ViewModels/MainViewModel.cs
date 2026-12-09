using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.App.Views;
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
    private readonly IFuXLocalizer _localizer;
    private readonly IFilePickerService _filePickerService;
    private readonly ITemplateService _templateService;

    [ObservableProperty]
    private string _statusMessage = string.Empty;
    private string _statusKey = "Shell.Status.Loading";
    private object?[] _statusArgs = [];

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _isSearchActive;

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

    [ObservableProperty]
    private bool _isArchiveMode = true;

    [ObservableProperty]
    private bool _isTimelineMode;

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
        Theming.AppThemeService? themeService = null)
        : base(localizer)
    {
        _documentService = documentService;
        _markdownRenderer = markdownRenderer;
        _themeService = themeService;
        diaryEditor.ReadingRequested += OnEditorReadingRequested;
        Servers = servers;
        Reader = reader;
        ReaderSession = readerSession;
        Reader.ReadRequested += bookId => ReadingRequested?.Invoke(this, bookId);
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

        NavigationItems =
        [
            new("Nav.Account", "Account", "A"),
            new("Nav.Home", "Home", "H", true),
            new("Nav.Diary", "Diary", "D"),
            new("Nav.Favorites", "Favorites", "★"),
            new("Nav.Documents", "Documents", "F"),
            new("Nav.Calendar", "Calendar", "C"),
            new("Nav.Sync", "Sync", "S"),
            new("Nav.Settings", "Settings", "G"),
            new("Nav.More", "More", "M")
        ];
        foreach (var item in NavigationItems)
        {
            item.ApplyTitle(Localizer.GetString(item.TitleKey));
        }

        RebuildSearchMoodOptions();
        SetStatus("Shell.Status.Loading");

        DiaryList.EntrySelected += OnEntrySelected;
        DiaryList.EntryDeleted += OnEntriesChanged;
        DiaryList.EntryCreated += OnEntriesChanged;
        DiaryEditor.EntrySaved += OnEntrySavedAsync;
        DiaryEditor.EntryAutoSaved += OnEntryAutoSavedAsync;
        DiaryEditor.StatusChanged += OnEditorStatusChanged;
        Calendar.DateSelected += OnCalendarDateSelected;
        Categories.FilterChanged += OnCategoryFilterChanged;
        Categories.CategoriesChanged += OnCategoriesChanged;
        Timeline.EntryOpenRequested += OnPanelEntryOpenRequested;
        Statistics.EntryOpenRequested += OnPanelEntryOpenRequested;
        Servers.ConnectRequested += host => TerminalRequested?.Invoke(this, host);
        Terminal.CloseRequested += OnTerminalCloseRequested;
        Terminal.UnlockRequested += OnTerminalCloseRequested;
        _navigationService.Navigated += OnNavigated;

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

    public IReadOnlyList<EntryMetaOption> SearchMoodOptions { get; private set; } = [];

    /// <summary>View should move keyboard focus to the search box (View menu / Ctrl+F).</summary>
    public event EventHandler? FocusSearchRequested;

    /// <summary>View should open the Settings dialog with the supplied view-model.</summary>
    public event EventHandler<SettingsViewModel>? SettingsRequested;

    /// <summary>View should open the reading window (Phase 2 package F) with the supplied view-model.</summary>
    public event EventHandler<ReadingViewModel>? EntryReadingRequested;

    /// <summary>View should open the Servers (SSH hosts) dialog with the shell's servers view-model.</summary>
    public event EventHandler<SshServersViewModel>? ServersRequested;

    /// <summary>View should open the novel reader dialog with the shell's reader view-model.</summary>
    public event EventHandler<ReaderShelfViewModel>? ReaderRequested;

    /// <summary>
    /// View should open the reading window (B2) for the given book and
    /// start the session. Re-published from the shelf's ReadRequested
    /// so the view can stack the reading window over the shelf dialog,
    /// the same z-order contract as the SSH terminal over the servers
    /// dialog.
    /// </summary>
    public event EventHandler<Guid>? ReadingRequested;

    /// <summary>View should open the SSH terminal window for the given
    /// host and start connecting. Raised from the servers surface's
    /// connect action, re-published here so the view can stack the
    /// terminal window over the servers dialog.</summary>
    public event EventHandler<SshHostItemViewModel>? TerminalRequested;

    /// <summary>View should close the SSH terminal window (the
    /// terminal view-model's own Close was invoked).</summary>
    public event EventHandler? TerminalCloseRequested;

    private void OnTerminalCloseRequested()
    {
        TerminalCloseRequested?.Invoke(this, EventArgs.Empty);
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
    public event EventHandler? AboutRequested;

    /// <summary>View should close the host window.</summary>
    public event EventHandler? ExitRequested;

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
            await DiaryList.LoadAsync();
            await Calendar.LoadAsync();
            await Tags.LoadAsync();
            await Archive.LoadAsync();
            await Categories.LoadAsync();
            await Timeline.LoadAsync();
            await Statistics.LoadAsync();
            await RefreshSearchFilterOptionsAsync();
            EditorStatus.Update(DiaryEditor.GetStatus());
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

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = new DiarySearchQuery(
            Keyword: SearchKeyword.Trim(),
            CategoryId: SelectedSearchCategory?.IsUncategorized == true ? null : SelectedSearchCategory?.CategoryId,
            UncategorizedOnly: SelectedSearchCategory?.IsUncategorized ?? false,
            TagId: SelectedSearchTag?.TagId,
            Mood: SelectedSearchMood?.Value,
            DateFrom: SearchFromDate is { } from ? DateOnly.FromDateTime(from.DateTime) : null,
            DateTo: SearchToDate is { } to ? DateOnly.FromDateTime(to.DateTime) : null);

        var hasFilters = query.UncategorizedOnly || query.CategoryId is not null || query.TagId is not null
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

        IsSearchActive = true;
        SetStatus("Shell.Status.SearchResults", results.Count);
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
        await DiaryList.LoadAsync();
        SetStatus("Shell.Status.ShowingAll");
    }

    // ---- Archive / Timeline panel mode ----

    [RelayCommand]
    private void ShowArchiveMode()
    {
        IsArchiveMode = true;
        IsTimelineMode = false;
    }

    [RelayCommand]
    private void ShowTimelineMode()
    {
        IsArchiveMode = false;
        IsTimelineMode = true;
    }

    // ---- File menu ----

    [RelayCommand]
    private async Task NewDiaryAsync()
    {
        // The plain New action applies the default template when one
        // is marked (Phase 2 package B); otherwise the entry is blank.
        var defaultTemplate = await _templateService.GetDefaultAsync();
        var entry = await DiaryList.CreateNewEntryAsync(defaultTemplate?.Content);
        SetStatus("Shell.Status.NewDiary", UiFormat.Date(Localizer, entry.DiaryDate));
    }

    [RelayCommand]
    private async Task NewFromTemplateAsync()
    {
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
        if (!DiaryEditor.HasEntry)
        {
            SetStatus("Shell.Status.OpenEntryFirst");
            return;
        }

        await Templates.LoadAsync();
        SaveAsTemplateRequested?.Invoke(this, Templates);
    }

    /// <summary>Completes the picker dialog: create an entry from the picked template (null = blank).</summary>
    public async Task CreateEntryFromTemplateAsync(DiaryTemplate? template)
    {
        var entry = await DiaryList.CreateNewEntryAsync(template?.Content);
        SetStatus("Shell.Status.NewDiary", UiFormat.Date(Localizer, entry.DiaryDate));
    }

    /// <summary>Status update after the save-as-template dialog captured the open entry.</summary>
    public void NotifyTemplateSaved() => SetStatus("Templates.SavedStatus");

    [RelayCommand]
    private void Save()
    {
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
        FocusSearchRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task GoToTodayAsync()
    {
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
        await Calendar.LoadAsync(today);
        DiaryList.CurrentDate = today;
        var defaultTemplate = await _templateService.GetDefaultAsync();
        var entry = await DiaryList.CreateNewEntryAsync(defaultTemplate?.Content);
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

    [RelayCommand]
    private void OpenSettings()
    {
        SettingsRequested?.Invoke(this, new SettingsViewModel(_settingsService, _localizer, _themeService));
    }

    private void OnEditorReadingRequested(object? sender, EventArgs e)
    {
        if (DiaryEditor.CurrentEntry is not { } entry || _documentService is null || _markdownRenderer is null)
        {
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
        EntryReadingRequested?.Invoke(this, viewModel);
    }

    [RelayCommand]
    private void OpenServers()
    {
        ServersRequested?.Invoke(this, Servers);
    }

    [RelayCommand]
    private void OpenReader()
    {
        ReaderRequested?.Invoke(this, Reader);
    }

    // ---- Help menu ----

    [RelayCommand]
    private void About()
    {
        AboutRequested?.Invoke(this, EventArgs.Empty);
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

        if (item.Route == "Diary")
        {
            await WriteTodaysDiaryAsync();
            return;
        }

        if (item.Route == "Favorites")
        {
            await ShowFavoritesAsync();
            return;
        }

        if (item.Route == "Settings")
        {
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
    /// </summary>
    private async Task OpenEntryByIdAsync(Guid entryId, DateOnly? preferredDate = null)
    {
        var entry = await _diaryRepository.GetByIdAsync(entryId);
        if (entry is null)
        {
            SetStatus("Shell.Status.EntryNotFound");
            return;
        }

        var entryDate = preferredDate ?? entry.DiaryDate;
        await Calendar.LoadAsync(entryDate);
        await DiaryList.LoadByDateAsync(entryDate, entry.Id);
        _navigationService.NavigateTo(NavigationRoutes.DiaryEditor, entry);
        SetStatus("Shell.Status.Opened", UiFormat.Title(Localizer, entry.Title));
    }

    private void OnEntrySelected(object? sender, DiaryEntry? entry)
    {
        _navigationService.NavigateTo(NavigationRoutes.DiaryEditor, entry);
    }

    private async void OnEntriesChanged(object? sender, EventArgs e)
    {
        await Calendar.LoadAsync();
        await Tags.LoadAsync();
        await Archive.LoadAsync();
        await Categories.LoadAsync();
        await Timeline.LoadAsync();
        await Statistics.LoadAsync();
        await RefreshSearchFilterOptionsAsync();
        SetStatus("Shell.Status.Updated");
    }

    private async void OnCategoryFilterChanged(object? sender, DiaryListFilter? filter)
    {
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

        var selectedTagId = SelectedSearchTag?.TagId;
        SearchTagOptions.Clear();
        SearchTagOptions.Add(new TagChoice(null, Localizer.GetString("Search.AllTags")));
        foreach (var item in Tags.Tags.Skip(1))
        {
            SearchTagOptions.Add(new TagChoice(item.Id, item.Name));
        }

        SelectedSearchTag = SearchTagOptions.FirstOrDefault(option => option.TagId == selectedTagId)
            ?? SearchTagOptions[0];
    }

    private async void OnCalendarDateSelected(object? sender, DateOnly date)
    {
        await DiaryList.LoadByDateAsync(date);
        SetStatus("Shell.Status.SelectedDate", UiFormat.Date(Localizer, date));
    }

    private async Task OnEntrySavedAsync(DiaryEntry entry)
    {
        await DiaryList.RefreshAsync(entry.Id);
        await Calendar.LoadAsync(entry.DiaryDate);
        await Archive.LoadAsync();
        await Categories.LoadAsync();
        await Timeline.LoadAsync();
        await Statistics.LoadAsync();
        SetStatus("Shell.Status.Saved");
    }

    private async Task OnEntryAutoSavedAsync(DiaryEntry entry)
    {
        // Quiet refresh only: never reload the list selection or the editor
        // document, so auto-save cannot disturb typing.
        await DiaryList.UpdateEntryInPlaceAsync(entry.Id);
        await Categories.LoadAsync();
        await Timeline.LoadAsync();
        await Statistics.LoadAsync();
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
    }
}
