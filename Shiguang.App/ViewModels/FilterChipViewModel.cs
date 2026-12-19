using CommunityToolkit.Mvvm.ComponentModel;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One selectable chip in the desktop filter flyout (沈清和 redesign):
/// category/mood chips are single-select, tag chips multi-select.
/// Choice holds the wrapped option (CategoryChoice / TagChoice /
/// EntryMetaOption / date-preset key); MainViewModel casts it back.
/// IsSelected is the chip's visual state (amber outline + wash + check).
/// Non-generic so Avalonia compiled bindings can type the template.
/// </summary>
public sealed partial class FilterChipViewModel : ObservableObject
{
    public FilterChipViewModel(object choice, string label)
    {
        Choice = choice;
        Label = label;
    }

    public object Choice { get; }

    public string Label { get; }

    [ObservableProperty]
    private bool _isSelected;
}
