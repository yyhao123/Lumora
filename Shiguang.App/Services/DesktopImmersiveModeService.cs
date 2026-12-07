using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Shiguang.Core.Platform;

namespace Shiguang.App.Services;

/// <summary>
/// Default <see cref="IImmersiveModeService"/>: on a classic desktop
/// lifetime, immersion is the main window going full screen (design
/// §6.4). On single-view lifetimes without a platform override it
/// stays a no-op; Android registers its own system-bar
/// implementation through <see cref="PlatformServiceOverrides"/>.
/// Lives in the App project because it needs the Controls surface
/// (WindowState), which neither Core nor Infrastructure references.
/// </summary>
public sealed class DesktopImmersiveModeService : IImmersiveModeService
{
    public void SetImmersive(bool immersive)
    {
        try
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
                && desktop.MainWindow is { } window)
            {
                window.WindowState = immersive ? WindowState.FullScreen : WindowState.Normal;
            }
        }
        catch
        {
            // Best-effort: immersion must never break navigation.
        }
    }
}
