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

    /// <summary>True when this cell is today (used by the mobile calendar sheet to outline the cell).</summary>
    public bool IsToday => Date == DateOnly.FromDateTime(DateTime.Now);

    public string Label => Date.Day.ToString();

    public string Background => IsSelected
        ? "#F59E0B"
        : IsInCurrentMonth
            ? "#3A3F42"
            : "#34393C";

    public string Foreground => IsSelected
        ? "#1F2325"
        : IsInCurrentMonth
            ? "#E6E8EA"
            : "#6D7377";

    public string BorderBrush => IsSelected ? "#F59E0B" : "#4A4F52";

    public double MarkerOpacity => HasEntry ? 1.0 : 0.0;

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(Foreground));
        OnPropertyChanged(nameof(BorderBrush));
    }

    partial void OnHasEntryChanged(bool value)
    {
        OnPropertyChanged(nameof(MarkerOpacity));
    }
}
