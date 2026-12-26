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

    [ObservableProperty]
    private bool _hasEntryToday;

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

    public string MobileEntriesText => Localizer.GetFormatString("Mobile.Stats.Entries", TotalEntries);

    public string MobileDaysText => Localizer.GetFormatString("Mobile.Stats.Days", TotalDays);

    public string MobileStreakText => Localizer.GetFormatString("Mobile.Stats.Streak", CurrentStreak);

    public string MobileLongestText => Localizer.GetFormatString("Mobile.Stats.Longest", LongestStreak);

    public string MobileWordsText => Localizer.GetFormatString("Mobile.Stats.Words", TotalWords);

    // ---- Streak banner (retention batch): the diary stream's dedicated
    // streak spot, separate from the statistics card's grid cell. It
    // appears once a streak is worth protecting (2+ days) and its hint
    // flips with today's state — praise when today is written, a nudge
    // while the streak is still only anchored at yesterday. ----

    public bool ShowStreakBanner => CurrentStreak >= 2;

    public string StreakBannerText => Localizer.GetFormatString("Mobile.Streak.Banner", CurrentStreak);

    public string StreakBannerHint => HasEntryToday
        ? Localizer.GetString("Mobile.Streak.TodayDone")
        : Localizer.GetString("Mobile.Streak.TodayPending");

    partial void OnHasEntryTodayChanged(bool value)
    {
        OnPropertyChanged(nameof(StreakBannerHint));
    }

    partial void OnTotalEntriesChanged(int value)
    {
        OnPropertyChanged(nameof(EntriesText));
        OnPropertyChanged(nameof(MobileEntriesText));
    }

    partial void OnTotalDaysChanged(int value)
    {
        OnPropertyChanged(nameof(DaysText));
        OnPropertyChanged(nameof(MobileDaysText));
    }

    partial void OnCurrentStreakChanged(int value)
    {
        OnPropertyChanged(nameof(StreakText));
        OnPropertyChanged(nameof(MobileStreakText));
        OnPropertyChanged(nameof(ShowStreakBanner));
        OnPropertyChanged(nameof(StreakBannerText));
    }

    partial void OnLongestStreakChanged(int value)
    {
        OnPropertyChanged(nameof(LongestText));
        OnPropertyChanged(nameof(MobileLongestText));
    }

    partial void OnTotalWordsChanged(int value)
    {
        OnPropertyChanged(nameof(WordsText));
        OnPropertyChanged(nameof(MobileWordsText));
    }

    public ObservableCollection<OnThisDayItemViewModel> OnThisDayItems { get; } = [];

    public bool HasOnThisDay => OnThisDayItems.Count > 0;

    public event EventHandler<Guid>? EntryOpenRequested;

    /// <summary>Lock cleanup (C2 R4): counts, streaks and on-this-day titles leave memory.</summary>
    public void ClearForLock()
    {
        TotalEntries = 0;
        TotalDays = 0;
        CurrentStreak = 0;
        LongestStreak = 0;
        TotalWords = 0;
        HasEntryToday = false;
        OnThisDayItems.Clear();
        OnPropertyChanged(nameof(HasOnThisDay));
    }

    /// <summary>
    /// <paramref name="snapshot"/> is the diary-kind snapshot: streak,
    /// has-entry-today and on-this-day always come from it, whatever
    /// the desktop 「只看日记」 switch says. <paramref name="countsSnapshot"/>,
    /// when given, only widens the totals （篇数/天数/字数） to the
    /// visible scope; mobile never passes it.
    /// </summary>
    public async Task LoadAsync(
        IReadOnlyList<DiaryEntry>? snapshot = null,
        IReadOnlyList<DiaryEntry>? countsSnapshot = null)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var statistics = await _statisticsService.GetStatisticsAsync(today, snapshot);
        var counts = countsSnapshot is null
            ? statistics
            : await _statisticsService.GetStatisticsAsync(today, countsSnapshot);
        TotalEntries = counts.TotalEntries;
        TotalDays = counts.TotalDays;
        CurrentStreak = statistics.CurrentStreak;
        LongestStreak = statistics.LongestStreak;
        TotalWords = counts.TotalWords;
        HasEntryToday = statistics.HasEntryToday;

        var onThisDay = await _statisticsService.GetOnThisDayAsync(today, snapshot);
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
