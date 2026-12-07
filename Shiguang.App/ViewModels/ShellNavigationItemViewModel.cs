using CommunityToolkit.Mvvm.ComponentModel;

namespace Shiguang.App.ViewModels;

public sealed partial class ShellNavigationItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isSelected;

    public ShellNavigationItemViewModel(string titleKey, string route, string glyph, bool isSelected = false)
    {
        TitleKey = titleKey;
        Title = titleKey;
        Route = route;
        Glyph = glyph;
        IsSelected = isSelected;
    }

    public string TitleKey { get; }

    public string Title { get; private set; }

    public void ApplyTitle(string title)
    {
        if (Title == title)
        {
            return;
        }

        Title = title;
        OnPropertyChanged(nameof(Title));
    }

    public string Route { get; }

    public string Glyph { get; }
}
