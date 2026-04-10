using Shiguang.Core.Navigation;

namespace Shiguang.App.Navigation;

public sealed class NavigationService : INavigationService
{
    public event EventHandler<NavigationRequest>? Navigated;

    public void NavigateTo(string route, object? parameter = null)
    {
        Navigated?.Invoke(this, new NavigationRequest(route, parameter));
    }
}
