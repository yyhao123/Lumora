using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed class OnThisDayItemViewModel
{
    public OnThisDayItemViewModel(DiaryEntry entry, IFuXLocalizer localizer)
    {
        EntryId = entry.Id;
        Title = UiFormat.Title(localizer, entry.Title);
        DateText = UiFormat.Date(localizer, entry.DiaryDate);
    }

    public Guid EntryId { get; }

    public string Title { get; }

    public string DateText { get; }
}

/// <summary>
/// Statistics card: totals/streaks from <see cref="IDiaryStatisticsService"/>
/// plus the "On this day" memories from earlier years.
/// </summary>
public sealed partial class StatisticsPanelViewModel : LocalizedViewModelBase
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

    public StatisticsPanelViewModel(IDiaryStatisticsService statisticsService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _statisticsService = statisticsService;
    }

    public string EntriesText => Localizer.GetFormatString("Format.Entries", TotalEntries);

    public string DaysText => Localizer.GetFormatString("Format.Days", TotalDays);

    public string StreakText => Localizer.GetFormatString("Format.Streak", CurrentStreak);

    public string LongestText => Localizer.GetFormatString("Format.Longest", LongestStreak);

    public string WordsText => Localizer.GetFormatString("Format.Words", TotalWords);

    partial void OnTotalEntriesChanged(int value) => OnPropertyChanged(nameof(EntriesText));

    partial void OnTotalDaysChanged(int value) => OnPropertyChanged(nameof(DaysText));

    partial void OnCurrentStreakChanged(int value) => OnPropertyChanged(nameof(StreakText));

    partial void OnLongestStreakChanged(int value) => OnPropertyChanged(nameof(LongestText));

    partial void OnTotalWordsChanged(int value) => OnPropertyChanged(nameof(WordsText));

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
            OnThisDayItems.Add(new OnThisDayItemViewModel(entry, Localizer));
        }

        OnPropertyChanged(nameof(HasOnThisDay));
    }

    protected override void OnLanguageChanged()
    {
        _ = LoadAsync();
        base.OnLanguageChanged();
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
