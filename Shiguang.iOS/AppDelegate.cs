using Avalonia;
using Avalonia.iOS;
using Avalonia.WebView.iOS;
using Foundation;

namespace Shiguang.iOS;

[Register("AppDelegate")]
#pragma warning disable CA1711
public sealed partial class AppDelegate : AvaloniaAppDelegate<global::Shiguang.App.App>
#pragma warning restore CA1711
{
    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithInterFont()
            .UseIosWebView();
    }
}
