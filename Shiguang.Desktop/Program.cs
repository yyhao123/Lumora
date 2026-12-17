using System;
using Avalonia;
using Shiguang.App.Views;

namespace Shiguang.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // Desktop startup owns only host configuration; product logic lives in Shiguang.App.
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<global::Shiguang.App.App>()
            .UsePlatformDetect()
            .WithShiguangUiFont()
            .LogToTrace();
    }
}
