namespace Shiguang.Core.Navigation;

public interface INavigationService
{
    event EventHandler<NavigationRequest>? Navigated;

    void NavigateTo(string route, object? parameter = null);
}
