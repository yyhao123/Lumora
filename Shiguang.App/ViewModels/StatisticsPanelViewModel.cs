using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed class OnThisDayItemViewModel
{
    public OnThisDayItemViewModel(DiaryEntry entry)
    {
        EntryId = entry.Id;
        Title = string.IsNullOrWhiteSpace(entry.Title) ? "Untitled" : entry.Title;
        DateText = $"{entry.DiaryDate:yyyy-MM-dd}";
    }

    public Guid EntryId { get; }

    public string Title { get; }

    public string DateText { get; }
}

/// <summary>
/// Statistics card: totals/streaks from <see cref="IDiaryStatisticsService"/>
/// plus the "On this day" memories from earlier years.
/// </summary>
public sealed partial class StatisticsPanelViewModel : ViewModelBase
{
    private readonly IDiaryStatisticsService _statisticsService;

    [ObservableProperty]
    private int _totalEntries;

    [ObservableProperty]
    private int _totalDays;

    [ObservableProperty]
    private int _currentStreak;

    [ObservableProperty]
    private int _longestStreak;

    [ObservableProperty]
    private int _totalWords;

    public StatisticsPanelViewModel(IDiaryStatisticsService statisticsService)
    {
        _statisticsService = statisticsService;
    }

    public ObservableCollection<OnThisDayItemViewModel> OnThisDayItems { get; } = [];

    public bool HasOnThisDay => OnThisDayItems.Count > 0;

    public event EventHandler<Guid>? EntryOpenRequested;

    public async Task LoadAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var statistics = await _statisticsService.GetStatisticsAsync(today);
        TotalEntries = statistics.TotalEntries;
        TotalDays = statistics.TotalDays;
        CurrentStreak = statistics.CurrentStreak;
        LongestStreak = statistics.LongestStreak;
        TotalWords = statistics.TotalWords;

        var onThisDay = await _statisticsService.GetOnThisDayAsync(today);
        OnThisDayItems.Clear();
        foreach (var entry in onThisDay)
        {
            OnThisDayItems.Add(new OnThisDayItemViewModel(entry));
        }

        OnPropertyChanged(nameof(HasOnThisDay));
    }

    [RelayCommand]
    private void OpenEntry(OnThisDayItemViewModel? item)
    {
        if (item is not null)
        {
            EntryOpenRequested?.Invoke(this, item.EntryId);
        }
    }
}
