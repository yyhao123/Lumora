using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Shell view-model for single-view platforms (Android / iOS), modeled on
/// eDiary's Android UI: a bottom tab bar （日记 / 收藏 / 搜索 / 我的）, card
/// streams instead of the desktop three-pane layout, a floating action
/// button for new entries, and the desktop editor hosted as a full-screen
/// page. All business logic is delegated to the same panel view-models and
/// services the desktop shell uses; this class only coordinates mobile
/// navigation state (selected tab, editor page open/closed).
/// </summary>
public sealed partial class MobileMainViewModel : ViewModelBase
{
    private const int DiaryTabIndex = 0;
    private const int FavoritesTabIndex = 1;
    private const int SearchTabIndex = 2;
    private const int ProfileTabIndex = 3;

    private readonly DiaryListViewModel _diaryList;
    private readonly TimelinePanelViewModel _timeline;
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiarySearchService _searchService;

    [ObservableProperty]
    private int _selectedTab;

    [ObservableProperty]
    private bool _isEditorOpen;

    [ObservableProperty]
    private string _statusMessage = "Loading diaries...";

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private bool _hasSearched;

    [ObservableProperty]
    private string _searchStatusText = string.Empty;

    [ObservableProperty]
    private bool _isCalendarOpen;

    [ObservableProperty]
    private bool _isMetaSheetOpen;

    [ObservableProperty]
    private string _metaSheetTitle = string.Empty;

    private string _activeMetaSheet = string.Empty;

    public MobileMainViewModel(
        DiaryListViewModel diaryList,
        DiaryEditorViewModel diaryEditor,
        TimelinePanelViewModel timeline,
        StatisticsPanelViewModel statistics,
        CategoryPanelViewModel categories,
        CalendarPanelViewModel calendar,
        EditorStatusViewModel editorStatus,
        IDiaryRepository diaryRepository,
        IDiarySearchService searchService,
        ISettingsService settingsService)
    {
        _diaryList = diaryList;
        DiaryEditor = diaryEditor;
        _timeline = timeline;
        Statistics = statistics;
        Categories = categories;
        Calendar = calendar;
        EditorStatus = editorStatus;
        _diaryRepository = diaryRepository;
        _searchService = searchService;
        Settings = new SettingsViewModel(settingsService);

        DiaryEditor.EntrySaved += OnEntrySavedAsync;
        DiaryEditor.EntryAutoSaved += OnEntryAutoSavedAsync;
        DiaryEditor.StatusChanged += OnEditorStatusChanged;
        DiaryEditor.PropertyChanged += OnDiaryEditorPropertyChanged;
        Statistics.EntryOpenRequested += OnPanelEntryOpenRequested;
        Categories.CategoriesChanged += OnCategoriesChanged;

        _ = InitializeAsync();
    }

    public DiaryEditorViewModel DiaryEditor { get; }

    public StatisticsPanelViewModel Statistics { get; }

    /// <summary>Month calendar behind the diary tab's 日历 sheet (same data path as the desktop panel).</summary>
    public CalendarPanelViewModel Calendar { get; }

    public CategoryPanelViewModel Categories { get; }

    public EditorStatusViewModel EditorStatus { get; }

    /// <summary>Inline settings for the 我的 tab; persists through ISettingsService like the desktop dialog.</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>Diary tab stream: day groups (newest date first) of entry cards.</summary>
    public ObservableCollection<MobileTimelineDayViewModel> DiaryDays { get; } = [];

    /// <summary>Favorites tab stream: favorite entry cards, newest activity first.</summary>
    public ObservableCollection<MobileEntryCardViewModel> FavoriteCards { get; } = [];

    public ObservableCollection<SearchResultViewModel> SearchResults { get; } = [];

    /// <summary>Rows of the currently open editor meta bottom sheet (category / mood / weather).</summary>
    public ObservableCollection<MetaSheetOptionViewModel> MetaSheetOptions { get; } = [];

    /// <summary>Raised when the diary stream should scroll a day group into view (calendar date jump).</summary>
    public event EventHandler<DateOnly>? ScrollToDateRequested;

    // ---- Editor meta chips (mobile replacement for the desktop meta bar) ----

    public string CategoryChipText => DiaryEditor.SelectedCategoryChoice is { IsUncategorized: false } choice
        ? $"分类：{choice.Name} ▾"
        : "分类：未分类 ▾";

    public string MoodChipText => $"心情：{DiaryEditor.SelectedMoodOption?.Value ?? "未设置"} ▾";

    public string WeatherChipText => $"天气：{DiaryEditor.SelectedWeatherOption?.Value ?? "未设置"} ▾";

    public string PinChipBackground => DiaryEditor.IsPinned ? "#D97706" : "#3A3F42";

    public string PinChipForeground => DiaryEditor.IsPinned ? "#FFF7ED" : "#E6E8EA";

    public string FavoriteChipBackground => DiaryEditor.IsFavorite ? "#D97706" : "#3A3F42";

    public string FavoriteChipForeground => DiaryEditor.IsFavorite ? "#FFF7ED" : "#E6E8EA";

    private void OnDiaryEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DiaryEditorViewModel.SelectedCategoryChoice):
                OnPropertyChanged(nameof(CategoryChipText));
                break;
            case nameof(DiaryEditorViewModel.SelectedMoodOption):
                OnPropertyChanged(nameof(MoodChipText));
                break;
            case nameof(DiaryEditorViewModel.SelectedWeatherOption):
                OnPropertyChanged(nameof(WeatherChipText));
                break;
            case nameof(DiaryEditorViewModel.IsPinned):
                OnPropertyChanged(nameof(PinChipBackground));
                OnPropertyChanged(nameof(PinChipForeground));
                break;
            case nameof(DiaryEditorViewModel.IsFavorite):
                OnPropertyChanged(nameof(FavoriteChipBackground));
                OnPropertyChanged(nameof(FavoriteChipForeground));
                break;
        }
    }

    /// <summary>Preset auto-save intervals (seconds) offered in the 我的 tab settings.</summary>
    public IReadOnlyList<int> AutoSaveIntervalOptions { get; } = [5, 10, 15, 30, 60, 120];

    public bool IsDiaryTab => SelectedTab == DiaryTabIndex;

    public bool IsFavoritesTab => SelectedTab == FavoritesTabIndex;

    public bool IsSearchTab => SelectedTab == SearchTabIndex;

    public bool IsProfileTab => SelectedTab == ProfileTabIndex;

    /// <summary>The floating action button shows on the two entry-list tabs, never over the editor page.</summary>
    public bool ShowFab => !IsEditorOpen && (IsDiaryTab || IsFavoritesTab);

    public bool HasSearchStatus => SearchStatusText.Length > 0;

    public bool HasNoDiaryDays => DiaryDays.Count == 0;

    public bool HasNoFavorites => FavoriteCards.Count == 0;

    public string DiaryTabBackground => IsDiaryTab ? "#3A3F42" : "Transparent";

    public string DiaryTabForeground => IsDiaryTab ? "#F59E0B" : "#9BA1A5";

    public string FavoritesTabBackground => IsFavoritesTab ? "#3A3F42" : "Transparent";

    public string FavoritesTabForeground => IsFavoritesTab ? "#F59E0B" : "#9BA1A5";

    public string SearchTabBackground => IsSearchTab ? "#3A3F42" : "Transparent";

    public string SearchTabForeground => IsSearchTab ? "#F59E0B" : "#9BA1A5";

    public string ProfileTabBackground => IsProfileTab ? "#3A3F42" : "Transparent";

    public string ProfileTabForeground => IsProfileTab ? "#F59E0B" : "#9BA1A5";

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsDiaryTab));
        OnPropertyChanged(nameof(IsFavoritesTab));
        OnPropertyChanged(nameof(IsSearchTab));
        OnPropertyChanged(nameof(IsProfileTab));
        OnPropertyChanged(nameof(ShowFab));
        OnPropertyChanged(nameof(DiaryTabBackground));
        OnPropertyChanged(nameof(DiaryTabForeground));
        OnPropertyChanged(nameof(FavoritesTabBackground));
        OnPropertyChanged(nameof(FavoritesTabForeground));
        OnPropertyChanged(nameof(SearchTabBackground));
        OnPropertyChanged(nameof(SearchTabForeground));
        OnPropertyChanged(nameof(ProfileTabBackground));
        OnPropertyChanged(nameof(ProfileTabForeground));
    }

    partial void OnIsEditorOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFab));
    }

    partial void OnSearchStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchStatus));
    }

    private async Task InitializeAsync()
    {
        // Same contract as the desktop shell: startup data-load failures are
        // captured in the crash log and surfaced, never lost.
        CrashLog.Step("MobileMainViewModel.InitializeAsync begin");
        try
        {
            await RefreshDiaryAsync();
            await RefreshFavoritesAsync();
            await Statistics.LoadAsync();
            await Categories.LoadAsync();
            EditorStatus.Update(DiaryEditor.GetStatus());
            StatusMessage = "Ready";
            CrashLog.Step("MobileMainViewModel.InitializeAsync completed");
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.InitializeAsync", ex);
            CrashLog.Step("MobileMainViewModel.InitializeAsync FAILED");
            StatusMessage = $"Failed to load data: {ex.Message}";
        }
    }

    // ---- Tabs ----

    [RelayCommand]
    private async Task ShowDiaryTabAsync()
    {
        SelectedTab = DiaryTabIndex;
        await RefreshDiaryAsync();
    }

    [RelayCommand]
    private async Task ShowFavoritesTabAsync()
    {
        SelectedTab = FavoritesTabIndex;
        await RefreshFavoritesAsync();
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
        await Statistics.LoadAsync();
        await Categories.LoadAsync();
    }

    // ---- Entry lists ----

    private async Task RefreshDiaryAsync()
    {
        await _timeline.LoadAsync();
        DiaryDays.Clear();
        foreach (var day in _timeline.Days)
        {
            DiaryDays.Add(new MobileTimelineDayViewModel(day));
        }

        OnPropertyChanged(nameof(HasNoDiaryDays));
    }

    private async Task RefreshFavoritesAsync()
    {
        await _diaryList.ApplyFilterAsync(new DiaryListFilter(FavoritesOnly: true));
        FavoriteCards.Clear();
        foreach (var entry in _diaryList.Entries)
        {
            FavoriteCards.Add(new MobileEntryCardViewModel(entry));
        }

        OnPropertyChanged(nameof(HasNoFavorites));
    }

    // ---- Editor page navigation ----

    /// <summary>FAB: new entry for today.</summary>
    [RelayCommand]
    private async Task NewEntryAsync()
    {
        await CreateEntryForDateAsync(DateOnly.FromDateTime(DateTime.Now));
    }

    /// <summary>Day-group header "+": another entry for that group's date （补记）.</summary>
    [RelayCommand]
    private async Task AddEntryForDateAsync(MobileTimelineDayViewModel? day)
    {
        if (day is not null)
        {
            await CreateEntryForDateAsync(day.Date);
        }
    }

    /// <summary>
    /// Creates a fresh entry for an arbitrary date and opens it in the
    /// editor. CreateNewEntryAsync always creates for the list's
    /// CurrentDate, so pin CurrentDate to the target date first — the same
    /// pattern the FAB path uses for today.
    /// </summary>
    private async Task CreateEntryForDateAsync(DateOnly date)
    {
        try
        {
            _diaryList.CurrentDate = date;
            var entry = await _diaryList.CreateNewEntryAsync();
            DiaryEditor.LoadEntry(entry);
            IsEditorOpen = true;
            await RefreshDiaryAsync();
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.CreateEntryForDateAsync", ex);
            StatusMessage = $"Could not create a new entry: {ex.Message}";
        }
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
            ScrollToDateRequested?.Invoke(this, date);
        }
        else
        {
            await CreateEntryForDateAsync(date);
        }
    }

    // ---- Editor meta sheets ----

    [RelayCommand]
    private void OpenCategorySheet()
    {
        _activeMetaSheet = "category";
        MetaSheetTitle = "选择分类";
        MetaSheetOptions.Clear();
        foreach (var choice in DiaryEditor.CategoryChoices)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                choice.IsUncategorized ? "未分类" : choice.Name,
                Equals(choice, DiaryEditor.SelectedCategoryChoice),
                choice));
        }

        IsMetaSheetOpen = true;
    }

    [RelayCommand]
    private void OpenMoodSheet()
    {
        _activeMetaSheet = "mood";
        MetaSheetTitle = "选择心情";
        MetaSheetOptions.Clear();
        foreach (var option in DiaryEditor.MoodOptions)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                option.Value ?? "未设置",
                Equals(option, DiaryEditor.SelectedMoodOption),
                option));
        }

        IsMetaSheetOpen = true;
    }

    [RelayCommand]
    private void OpenWeatherSheet()
    {
        _activeMetaSheet = "weather";
        MetaSheetTitle = "选择天气";
        MetaSheetOptions.Clear();
        foreach (var option in DiaryEditor.WeatherOptions)
        {
            MetaSheetOptions.Add(new MetaSheetOptionViewModel(
                option.Value ?? "未设置",
                Equals(option, DiaryEditor.SelectedWeatherOption),
                option));
        }

        IsMetaSheetOpen = true;
    }

    /// <summary>
    /// Applies the tapped sheet row to the editor view-model. Setting the
    /// Selected*/Is* properties writes onto the open entry and marks it
    /// dirty, so persistence flows through the existing save / auto-save
    /// path exactly like the desktop meta bar.
    /// </summary>
    [RelayCommand]
    private void SelectMetaOption(MetaSheetOptionViewModel? option)
    {
        if (option is null)
        {
            return;
        }

        switch (_activeMetaSheet)
        {
            case "category":
                DiaryEditor.SelectedCategoryChoice = option.Value as CategoryChoice;
                break;
            case "mood":
                DiaryEditor.SelectedMoodOption = option.Value as EntryMetaOption;
                break;
            case "weather":
                DiaryEditor.SelectedWeatherOption = option.Value as EntryMetaOption;
                break;
        }

        IsMetaSheetOpen = false;
    }

    [RelayCommand]
    private void CloseMetaSheet()
    {
        IsMetaSheetOpen = false;
    }

    [RelayCommand]
    private void TogglePin()
    {
        DiaryEditor.IsPinned = !DiaryEditor.IsPinned;
    }

    [RelayCommand]
    private void ToggleFavorite()
    {
        DiaryEditor.IsFavorite = !DiaryEditor.IsFavorite;
    }

    [RelayCommand]
    private async Task OpenCardAsync(MobileEntryCardViewModel? card)
    {
        if (card is not null)
        {
            await OpenEntryAsync(card.EntryId);
        }
    }

    [RelayCommand]
    private async Task OpenSearchResultAsync(SearchResultViewModel? result)
    {
        if (result is not null)
        {
            await OpenEntryAsync(result.EntryId);
        }
    }

    private async Task OpenEntryAsync(Guid entryId)
    {
        try
        {
            var entry = await _diaryRepository.GetByIdAsync(entryId);
            if (entry is null)
            {
                StatusMessage = "Entry not found";
                return;
            }

            DiaryEditor.LoadEntry(entry);
            IsEditorOpen = true;
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileMainViewModel.OpenEntryAsync", ex);
            StatusMessage = $"Could not open the entry: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task BackAsync()
    {
        IsEditorOpen = false;

        // The list the user returns to must reflect any edits (including
        // auto-saves that landed while the editor page was open).
        switch (SelectedTab)
        {
            case DiaryTabIndex:
                await RefreshDiaryAsync();
                break;
            case FavoritesTabIndex:
                await RefreshFavoritesAsync();
                break;
            case ProfileTabIndex:
                await Statistics.LoadAsync();
                await Categories.LoadAsync();
                break;
            case SearchTabIndex when HasSearched && !string.IsNullOrWhiteSpace(SearchKeyword):
                await SearchAsync();
                break;
        }
    }

    // ---- Search tab ----

    [RelayCommand]
    private async Task SearchAsync()
    {
        var keyword = SearchKeyword.Trim();
        SearchResults.Clear();
        if (keyword.Length == 0)
        {
            HasSearched = false;
            SearchStatusText = string.Empty;
            return;
        }

        var results = await _searchService.SearchAsync(new DiarySearchQuery(keyword));
        foreach (var result in results)
        {
            SearchResults.Add(new SearchResultViewModel(result, keyword));
        }

        HasSearched = true;
        SearchStatusText = results.Count == 0 ? "没有找到匹配的日记" : $"共 {results.Count} 条结果";
    }

    // ---- Shared panel/editor events (mirroring the desktop shell) ----

    private async void OnPanelEntryOpenRequested(object? sender, Guid entryId)
    {
        await OpenEntryAsync(entryId);
    }

    private async void OnCategoriesChanged(object? sender, EventArgs e)
    {
        await DiaryEditor.RefreshCategoriesAsync();
    }

    private async Task OnEntrySavedAsync(Core.Entities.DiaryEntry entry)
    {
        await RefreshDiaryAsync();
        await RefreshFavoritesAsync();
        await Statistics.LoadAsync();
        await Categories.LoadAsync();
        StatusMessage = "Saved";
    }

    private async Task OnEntryAutoSavedAsync(Core.Entities.DiaryEntry entry)
    {
        // Quiet refresh only: the editor page is on top, so rebuilding the
        // (invisible) lists cannot disturb typing.
        await RefreshDiaryAsync();
        await RefreshFavoritesAsync();
        await Statistics.LoadAsync();
        await Categories.LoadAsync();
        EditorStatus.Update(DiaryEditor.GetStatus());
    }

    private void OnEditorStatusChanged(object? sender, EventArgs e)
    {
        EditorStatus.Update(DiaryEditor.GetStatus());
    }
}
