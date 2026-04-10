using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Navigation;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class MainViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiarySearchService _searchService;
    private readonly INavigationService _navigationService;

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
        INavigationService navigationService)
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
            var entry = await DiaryList.GetOrCreateTodayEntryAsync();
            var entryDate = DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime);
            await Calendar.LoadAsync(entryDate);
            await DiaryList.LoadByDateAsync(entryDate, entry.Id);
            await Tags.LoadAsync();
            await Archive.LoadAsync();
            _navigationService.NavigateTo(NavigationRoutes.DiaryEditor, entry);
            StatusMessage = $"Opened {entry.Title}";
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

        var entryDate = node.Date ?? DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime);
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
        await Calendar.LoadAsync(DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime));
        await Archive.LoadAsync();
        StatusMessage = "Saved";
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
