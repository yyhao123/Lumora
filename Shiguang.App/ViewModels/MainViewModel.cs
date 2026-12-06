using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Navigation;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class MainViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiarySearchService _searchService;
    private readonly INavigationService _navigationService;
    private readonly ISettingsService _settingsService;
    private readonly IFilePickerService _filePickerService;

    [ObservableProperty]
    private string _statusMessage = "Loading diaries...";

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    public MainViewModel(
        DiaryListViewModel diaryList,
        DiaryEditorViewModel diaryEditor,
        CalendarPanelViewModel calendar,
        TagPanelViewModel tags,
        ArchivePanelViewModel archive,
        EditorStatusViewModel editorStatus,
        IDiaryRepository diaryRepository,
        IDiarySearchService searchService,
        INavigationService navigationService,
        ISettingsService settingsService,
        IFilePickerService filePickerService)
    {
        DiaryList = diaryList;
        DiaryEditor = diaryEditor;
        Calendar = calendar;
        Tags = tags;
        Archive = archive;
        EditorStatus = editorStatus;
        _diaryRepository = diaryRepository;
        _searchService = searchService;
        _navigationService = navigationService;
        _settingsService = settingsService;
        _filePickerService = filePickerService;

        NavigationItems =
        [
            new("Account", "Account", "A"),
            new("Home", "Home", "H", true),
            new("Diary", "Diary", "D"),
            new("Documents", "Documents", "F"),
            new("Calendar", "Calendar", "C"),
            new("Sync", "Sync", "S"),
            new("Settings", "Settings", "G"),
            new("More", "More", "M")
        ];

        DiaryList.EntrySelected += OnEntrySelected;
        DiaryList.EntryDeleted += OnEntriesChanged;
        DiaryList.EntryCreated += OnEntriesChanged;
        DiaryEditor.EntrySaved += OnEntrySavedAsync;
        DiaryEditor.EntryAutoSaved += OnEntryAutoSavedAsync;
        DiaryEditor.StatusChanged += OnEditorStatusChanged;
        Calendar.DateSelected += OnCalendarDateSelected;
        _navigationService.Navigated += OnNavigated;

        _ = InitializeAsync();
    }

    public ObservableCollection<ShellNavigationItemViewModel> NavigationItems { get; }

    public DiaryListViewModel DiaryList { get; }

    public DiaryEditorViewModel DiaryEditor { get; }

    public CalendarPanelViewModel Calendar { get; }

    public TagPanelViewModel Tags { get; }

    public ArchivePanelViewModel Archive { get; }

    public EditorStatusViewModel EditorStatus { get; }

    /// <summary>View should move keyboard focus to the search box (View menu / Ctrl+F).</summary>
    public event EventHandler? FocusSearchRequested;

    /// <summary>View should open the Settings dialog with the supplied view-model.</summary>
    public event EventHandler<SettingsViewModel>? SettingsRequested;

    /// <summary>View should show the About dialog.</summary>
    public event EventHandler? AboutRequested;

    /// <summary>View should close the host window.</summary>
    public event EventHandler? ExitRequested;

    private async Task InitializeAsync()
    {
        await DiaryList.LoadAsync();
        await Calendar.LoadAsync();
        await Tags.LoadAsync();
        await Archive.LoadAsync();
        EditorStatus.Update(DiaryEditor.GetStatus());
        StatusMessage = "Ready";
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchKeyword))
        {
            await DiaryList.LoadAsync();
            StatusMessage = "Ready";
            return;
        }

        var results = await _searchService.SearchAsync(SearchKeyword);
        DiaryList.Entries.Clear();
        foreach (var result in results)
        {
            var entry = await _diaryRepository.GetByIdAsync(result.EntryId);
            if (entry is not null)
            {
                DiaryList.Entries.Add(entry);
            }
        }

        StatusMessage = $"{results.Count} result(s)";
    }

    // ---- File menu ----

    [RelayCommand]
    private async Task NewDiaryAsync()
    {
        var entry = await DiaryList.CreateNewEntryAsync();
        StatusMessage = $"New diary for {entry.DiaryDate:yyyy-MM-dd}";
    }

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
        DiaryEditor.RequestEditorCommand("undo");
    }

    [RelayCommand]
    private void Redo()
    {
        DiaryEditor.RequestEditorCommand("redo");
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
        StatusMessage = $"Selected {today:yyyy-MM-dd}";
    }

    // ---- Diary menu ----

    [RelayCommand]
    private async Task WriteTodaysDiaryAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        await Calendar.LoadAsync(today);
        DiaryList.CurrentDate = today;
        var entry = await DiaryList.CreateNewEntryAsync();
        StatusMessage = $"New diary for {entry.DiaryDate:yyyy-MM-dd}";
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
        StatusMessage = $"Selected {date:yyyy-MM-dd}";
    }

    // ---- Insert menu ----

    [RelayCommand]
    private async Task InsertImageAsync()
    {
        if (!DiaryEditor.HasEntry)
        {
            StatusMessage = "Open a diary entry first";
            return;
        }

        var files = await _filePickerService.PickFilesAsync(
            new FilePickerRequest("Insert Image", ["*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp"]));
        var path = files.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(path);
            var result = await DiaryEditor.InsertImageFromFileAsync(bytes, Path.GetFileName(path));
            StatusMessage = result is null ? "Insert image failed" : "Image inserted";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Insert image failed: {ex.Message}";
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
        SettingsRequested?.Invoke(this, new SettingsViewModel(_settingsService));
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

        if (item.Route == "Settings")
        {
            OpenSettings();
            return;
        }

        StatusMessage = $"{item.Title} is not implemented yet";
    }

    [RelayCommand]
    private async Task OpenArchiveNodeAsync(ArchiveNodeViewModel? node)
    {
        if (node?.EntryId is not { } entryId)
        {
            return;
        }

        var entry = await _diaryRepository.GetByIdAsync(entryId);
        if (entry is null)
        {
            StatusMessage = "Entry not found";
            return;
        }

        var entryDate = node.Date ?? entry.DiaryDate;
        await Calendar.LoadAsync(entryDate);
        await DiaryList.LoadByDateAsync(entryDate, entry.Id);
        _navigationService.NavigateTo(NavigationRoutes.DiaryEditor, entry);
        StatusMessage = $"Opened {entry.Title}";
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
        StatusMessage = "Updated";
    }

    private async void OnCalendarDateSelected(object? sender, DateOnly date)
    {
        await DiaryList.LoadByDateAsync(date);
        StatusMessage = $"Selected {date:yyyy-MM-dd}";
    }

    private async Task OnEntrySavedAsync(DiaryEntry entry)
    {
        await DiaryList.LoadAsync(entry.Id);
        await Calendar.LoadAsync(entry.DiaryDate);
        await Archive.LoadAsync();
        StatusMessage = "Saved";
    }

    private async Task OnEntryAutoSavedAsync(DiaryEntry entry)
    {
        // Quiet refresh only: never reload the list selection or the editor
        // document, so auto-save cannot disturb typing.
        await DiaryList.UpdateEntryInPlaceAsync(entry.Id);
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
}
