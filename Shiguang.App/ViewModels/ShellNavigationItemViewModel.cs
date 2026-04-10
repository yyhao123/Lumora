using CommunityToolkit.Mvvm.ComponentModel;

namespace Shiguang.App.ViewModels;

public sealed partial class ShellNavigationItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isSelected;

    public ShellNavigationItemViewModel(string title, string route, string glyph, bool isSelected = false)
    {
        Title = title;
        Route = route;
        Glyph = glyph;
        IsSelected = isSelected;
    }

    public string Title { get; }

    public string Route { get; }

    public string Glyph { get; }
}
