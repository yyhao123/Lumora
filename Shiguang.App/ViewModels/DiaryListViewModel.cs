using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

public sealed partial class DiaryListViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;
    private bool _suppressEntrySelected;

    [ObservableProperty]
    private string _searchKeyword = string.Empty;

    [ObservableProperty]
    private DiaryEntry? _selectedEntry;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private DateOnly _currentDate = DateOnly.FromDateTime(DateTime.Now);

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
        CurrentDate = date;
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

    /// <summary>
    /// Refreshes one entry inside the current list (used after auto-save)
    /// without changing the selection or notifying the editor.
    /// </summary>
    public async Task UpdateEntryInPlaceAsync(Guid entryId)
    {
        var index = -1;
        for (var i = 0; i < Entries.Count; i++)
        {
            if (Entries[i].Id == entryId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        var fresh = await _diaryRepository.GetByIdAsync(entryId);
        if (fresh is null)
        {
            return;
        }

        Entries[index] = fresh;
        if (SelectedEntry?.Id == entryId)
        {
            _suppressEntrySelected = true;
            SelectedEntry = fresh;
            _suppressEntrySelected = false;
        }
    }

    [RelayCommand]
    private async Task NewAsync()
    {
        await CreateNewEntryAsync();
    }

    /// <summary>
    /// Always creates a NEW entry for <see cref="CurrentDate"/> (one day can
    /// hold many entries; there is no get-or-create semantics anymore),
    /// selects it in the date's list and raises <see cref="EntryCreated"/>.
    /// </summary>
    public async Task<DiaryEntry> CreateNewEntryAsync()
    {
        var now = DateTimeOffset.Now;
        var entry = new DiaryEntry
        {
            Title = "Untitled",
            Content = $"# Untitled{Environment.NewLine}{Environment.NewLine}",
            DiaryDate = CurrentDate,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _diaryRepository.SaveAsync(entry);
        await LoadByDateAsync(CurrentDate, entry.Id);
        EntryCreated?.Invoke(this, EventArgs.Empty);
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
        if (_suppressEntrySelected)
        {
            return;
        }

        EntrySelected?.Invoke(this, value);
    }
}
