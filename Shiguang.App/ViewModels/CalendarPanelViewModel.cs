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

    [ObservableProperty]
    private DateOnly _selectedDate;

    public CalendarPanelViewModel(IDiaryCalendarService calendarService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _calendarService = calendarService;
        SelectedDate = _calendarService.CurrentDate;
        _visibleMonth = new DateOnly(SelectedDate.Year, SelectedDate.Month, 1);
        MonthTitle = UiFormat.Month(Localizer, _visibleMonth);
    }

    public IReadOnlyList<string> WeekdayHeaders => UiFormat.WeekdayHeaders(Localizer);

    public ObservableCollection<CalendarDayViewModel> Days { get; } = [];

    /// <summary>Lock cleanup (C2 R4): which days hold entries is diary metadata.</summary>
    public void ClearForLock() => Days.Clear();

    public event EventHandler<DateOnly>? DateSelected;

    public async Task LoadAsync(DateOnly? selectedDate = null)
    {
        SelectedDate = selectedDate ?? SelectedDate;
        _visibleMonth = new DateOnly(SelectedDate.Year, SelectedDate.Month, 1);
        await LoadVisibleMonthAsync();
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

    private async Task LoadVisibleMonthAsync()
    {
        MonthTitle = UiFormat.Month(Localizer, _visibleMonth);

        var firstDay = new DateOnly(_visibleMonth.Year, _visibleMonth.Month, 1);
        var startOffset = (int)firstDay.DayOfWeek;
        var start = firstDay.AddDays(-startOffset);
        var datesWithEntries = await _calendarService.GetDatesWithEntriesAsync(_visibleMonth.Year, _visibleMonth.Month);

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
    }

    protected override void OnLanguageChanged()
    {
        MonthTitle = UiFormat.Month(Localizer, _visibleMonth);
        base.OnLanguageChanged();
    }
}
