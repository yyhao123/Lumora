using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed partial class CalendarPanelViewModel : ViewModelBase
{
    private readonly IDiaryCalendarService _calendarService;
    private DateOnly _visibleMonth;

    [ObservableProperty]
    private string _monthTitle = string.Empty;

    [ObservableProperty]
    private DateOnly _selectedDate;

    public CalendarPanelViewModel(IDiaryCalendarService calendarService)
    {
        _calendarService = calendarService;
        SelectedDate = _calendarService.CurrentDate;
        _visibleMonth = new DateOnly(SelectedDate.Year, SelectedDate.Month, 1);
    }

    public ObservableCollection<CalendarDayViewModel> Days { get; } = [];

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
        MonthTitle = $"{_visibleMonth.Year} / {_visibleMonth.Month:D2}";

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
}
