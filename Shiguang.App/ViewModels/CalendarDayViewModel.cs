using CommunityToolkit.Mvvm.ComponentModel;

namespace Shiguang.App.ViewModels;

public sealed partial class CalendarDayViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _hasEntry;

    [ObservableProperty]
    private bool _isSelected;

    public CalendarDayViewModel(DateOnly date, bool isInCurrentMonth)
    {
        Date = date;
        IsInCurrentMonth = isInCurrentMonth;
    }

    public DateOnly Date { get; }

    public bool IsInCurrentMonth { get; }

    /// <summary>True for the leading/trailing cells borrowed from the neighbouring months (the views de-emphasise them via the cal-day "outside" style class).</summary>
    public bool IsOutsideMonth => !IsInCurrentMonth;

    /// <summary>True when this cell is today (used by the mobile calendar sheet to outline the cell).</summary>
    public bool IsToday => Date == DateOnly.FromDateTime(DateTime.Now);

    public string Label => Date.Day.ToString();

    public double MarkerOpacity => HasEntry ? 1.0 : 0.0;

    partial void OnHasEntryChanged(bool value)
    {
        OnPropertyChanged(nameof(MarkerOpacity));
    }
}
