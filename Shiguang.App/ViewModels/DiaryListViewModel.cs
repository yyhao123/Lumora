using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

public sealed partial class DiaryListViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private DiaryEntry? _selectedEntry;

    [ObservableProperty]
    private bool _isBusy;

    public DiaryListViewModel(IDiaryRepository diaryRepository)
    {
        _diaryRepository = diaryRepository;
    }

    public ObservableCollection<DiaryEntry> Entries { get; } = [];

    public event EventHandler<DiaryEntry?>? EntrySelected;

    public event EventHandler? EntryDeleted;

    public event EventHandler? EntryCreated;

    public async Task LoadAsync(Guid? selectedEntryId = null)
    {
        IsBusy = true;
        try
        {
            var entries = await _diaryRepository.ListAsync();
            Entries.Clear();
            foreach (var entry in entries)
            {
                Entries.Add(entry);
            }

            SelectedEntry = selectedEntryId is { } id
                ? Entries.FirstOrDefault(entry => entry.Id == id)
                : Entries.FirstOrDefault();
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadByDateAsync(DateOnly date, Guid? selectedEntryId = null)
    {
        IsBusy = true;
        try
        {
            var entries = await _diaryRepository.ListByDateAsync(date);
            Entries.Clear();
            foreach (var entry in entries)
            {
                Entries.Add(entry);
            }

            SelectedEntry = selectedEntryId is { } id
                ? Entries.FirstOrDefault(entry => entry.Id == id)
                : Entries.FirstOrDefault();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task NewAsync()
    {
        var entry = await CreateEntryAsync(DateTimeOffset.Now, "Untitled");
        await LoadAsync(entry.Id);
        EntryCreated?.Invoke(this, EventArgs.Empty);
    }

    public async Task<DiaryEntry> CreateTodayEntryAsync()
    {
        return await CreateEntryAsync(DateTimeOffset.Now, $"Daily note {DateTime.Now:yyyy-MM-dd}");
    }

    public async Task<DiaryEntry> GetOrCreateTodayEntryAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var entries = await _diaryRepository.ListByDateAsync(today);
        var existingEntry = entries
            .OrderByDescending(entry => entry.UpdatedAt)
            .FirstOrDefault();

        return existingEntry ?? await CreateTodayEntryAsync();
    }

    private async Task<DiaryEntry> CreateEntryAsync(DateTimeOffset createdAt, string title)
    {
        var entry = new DiaryEntry
        {
            Title = title,
            Content = $"# {title}{Environment.NewLine}{Environment.NewLine}",
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };

        await _diaryRepository.SaveAsync(entry);
        return entry;
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (SelectedEntry is null)
        {
            return;
        }

        await _diaryRepository.DeleteAsync(SelectedEntry.Id);
        await LoadAsync();
        EntryDeleted?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedEntryChanged(DiaryEntry? value)
    {
        EntrySelected?.Invoke(this, value);
    }
}
