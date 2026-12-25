using Shiguang.Core.Entities;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class CalendarPanelViewModel : LocalizedViewModelBase
{
    private readonly IDiaryCalendarService _calendarService;
    private DateOnly _visibleMonth;

    [ObservableProperty]
    private string _monthTitle = string.Empty;

    /// <summary>
    /// The week strip's month title: follows the SELECTED date's
    /// month only. <see cref="MonthTitle"/> follows the visible
    /// (flyout-browsed) month; the two split so browsing the flyout
    /// never relabels the resident strip (review must-fix 6).
    /// </summary>
    [ObservableProperty]
    private string _stripMonthTitle = string.Empty;

    [ObservableProperty]
    private DateOnly _selectedDate;

    public CalendarPanelViewModel(IDiaryCalendarService calendarService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _calendarService = calendarService;
        SelectedDate = _calendarService.CurrentDate;
        _visibleMonth = new DateOnly(SelectedDate.Year, SelectedDate.Month, 1);
        MonthTitle = UiFormat.Month(Localizer, _visibleMonth);
        StripMonthTitle = MonthTitle;
    }

    public IReadOnlyList<string> WeekdayHeaders => UiFormat.WeekdayHeaders(Localizer);

    public ObservableCollection<CalendarDayViewModel> Days { get; } = [];

    /// <summary>
    /// Writing-first desktop (A 方案): the seven days of the week
    /// containing <see cref="SelectedDate"/> (Sunday-start, matching
    /// the month grid), projected for the middle column's week strip.
    /// The full month lives in a flyout now; the strip is the
    /// resident calendar. Rebuilt on every month load so selection
    /// and has-entry markers stay in step with <see cref="Days"/>;
    /// month navigation inside the flyout does not move the strip —
    /// it follows the selected date, not the visible month.
    /// </summary>
    public ObservableCollection<CalendarDayViewModel> WeekDays { get; } = [];

    /// <summary>Sunday of the week containing <paramref name="date"/>.</summary>
    public static DateOnly WeekStart(DateOnly date) => date.AddDays(-(int)date.DayOfWeek);

    /// <summary>Lock cleanup (C2 R4): which days hold entries is diary metadata.</summary>
    public void ClearForLock()
    {
        Days.Clear();
        WeekDays.Clear();
    }

    public event EventHandler<DateOnly>? DateSelected;

    public async Task LoadAsync(
        DateOnly? selectedDate = null,
        IReadOnlyList<DiaryEntry>? snapshot = null)
    {
        SelectedDate = selectedDate ?? SelectedDate;
        _visibleMonth = new DateOnly(SelectedDate.Year, SelectedDate.Month, 1);
        await LoadVisibleMonthAsync(snapshot);
    }

    [RelayCommand]
    private async Task PreviousMonthAsync()
    {
        _visibleMonth = _visibleMonth.AddMonths(-1);
        await LoadVisibleMonthAsync();
    }

    [RelayCommand]
    private async Task NextMonthAsync()
    {
        _visibleMonth = _visibleMonth.AddMonths(1);
        await LoadVisibleMonthAsync();
    }

    /// <summary>Week-strip steppers: move the selection a whole week.</summary>
    [RelayCommand]
    private async Task PreviousWeekAsync() =>
        await SelectDateAsync(new CalendarDayViewModel(SelectedDate.AddDays(-7), isInCurrentMonth: true));

    [RelayCommand]
    private async Task NextWeekAsync() =>
        await SelectDateAsync(new CalendarDayViewModel(SelectedDate.AddDays(7), isInCurrentMonth: true));

    [RelayCommand]
    private async Task SelectDateAsync(CalendarDayViewModel? day)
    {
        if (day is null)
        {
            return;
        }

        SelectedDate = day.Date;
        _visibleMonth = new DateOnly(SelectedDate.Year, SelectedDate.Month, 1);
        DateSelected?.Invoke(this, SelectedDate);
        await LoadVisibleMonthAsync();
    }

    private async Task LoadVisibleMonthAsync(IReadOnlyList<DiaryEntry>? snapshot = null)
    {
        MonthTitle = UiFormat.Month(Localizer, _visibleMonth);

        var firstDay = new DateOnly(_visibleMonth.Year, _visibleMonth.Month, 1);
        var startOffset = (int)firstDay.DayOfWeek;
        var start = firstDay.AddDays(-startOffset);
        var datesWithEntries = await _calendarService.GetDatesWithEntriesAsync(_visibleMonth.Year, _visibleMonth.Month, snapshot);

        Days.Clear();
        for (var i = 0; i < 42; i++)
        {
            var date = start.AddDays(i);
            Days.Add(new CalendarDayViewModel(date, date.Month == _visibleMonth.Month)
            {
                HasEntry = datesWithEntries.Contains(date),
                IsSelected = date == SelectedDate
            });
        }

        await LoadWeekAsync(datesWithEntries, snapshot);
    }

    /// <summary>
    /// Rebuilds <see cref="WeekDays"/> around the selected date. The
    /// week's has-entry markers reuse the visible month's query; a
    /// week straddling a month boundary (or left behind by flyout
    /// month navigation) queries the other month(s) it touches, so
    /// the strip never shows stale markers.
    /// </summary>
    private async Task LoadWeekAsync(
        IReadOnlySet<DateOnly> visibleMonthEntries,
        IReadOnlyList<DiaryEntry>? snapshot = null)
    {
        var weekStart = WeekStart(SelectedDate);
        var entryDates = new HashSet<DateOnly>(visibleMonthEntries);
        foreach (var month in Enumerable.Range(0, 7)
                     .Select(offset => weekStart.AddDays(offset))
                     .Select(date => (date.Year, date.Month))
                     .Distinct())
        {
            if (month != (_visibleMonth.Year, _visibleMonth.Month))
            {
                entryDates.UnionWith(
                    await _calendarService.GetDatesWithEntriesAsync(month.Year, month.Month, snapshot));
            }
        }

        WeekDays.Clear();
        for (var i = 0; i < 7; i++)
        {
            var date = weekStart.AddDays(i);
            WeekDays.Add(new CalendarDayViewModel(date, date.Month == SelectedDate.Month)
            {
                HasEntry = entryDates.Contains(date),
                IsSelected = date == SelectedDate
            });
        }
    }

    partial void OnSelectedDateChanged(DateOnly value)
    {
        StripMonthTitle = UiFormat.Month(Localizer, new DateOnly(value.Year, value.Month, 1));
    }

    protected override void OnLanguageChanged()
    {
        MonthTitle = UiFormat.Month(Localizer, _visibleMonth);
        StripMonthTitle = UiFormat.Month(
            Localizer, new DateOnly(SelectedDate.Year, SelectedDate.Month, 1));
        base.OnLanguageChanged();
    }
}
