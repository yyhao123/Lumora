using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Shiguang.App.Diagnostics;

namespace Shiguang.App.Views;

/// <summary>
/// Fallback surface shown instead of the main view when startup fails.
/// Built in code (no XAML) so it can be constructed even if the failure is
/// in XAML/resource loading. Shows the full exception text in a scrollable
/// read-only box the user can read or screenshot, plus where the log files
/// live on this device.
/// </summary>
public sealed class CrashView : UserControl
{
    public CrashView(string message)
    {
        // Explicit colours, never theme resources: this surface must
        // stay visible even when the failure is in theme/resource
        // loading itself (2026-12-23 black screen: the startup host
        // had no background at all, so any failure before the main
        // view mounted was a pure black screen).
        Background = new SolidColorBrush(Color.Parse("#141618"));
        var foreground = new SolidColorBrush(Color.Parse("#E6E8EA"));
        var header = new TextBlock
        {
            Text = "Shiguang failed to start",
            FontSize = 20,
            FontWeight = FontWeight.Bold,
            Foreground = foreground,
            Margin = new Thickness(16, 16, 16, 4)
        };
        DockPanel.SetDock(header, Dock.Top);

        var hint = new TextBlock
        {
            Text = "The error below was also saved to a log file on this device:"
                   + Environment.NewLine + CrashLog.CrashLogPath
                   + Environment.NewLine + "Startup trail: " + CrashLog.StartupLogPath,
            TextWrapping = TextWrapping.Wrap,
            Foreground = foreground,
            Margin = new Thickness(16, 0, 16, 8)
        };
        DockPanel.SetDock(hint, Dock.Top);

        // A read-only TextBox scrolls internally, so long stack traces stay
        // fully reachable without an extra ScrollViewer.
        var details = new TextBox
        {
            Text = message,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16, 0, 16, 16),
            VerticalContentAlignment = VerticalAlignment.Top
        };

        var panel = new DockPanel();
        panel.Children.Add(header);
        panel.Children.Add(hint);
        panel.Children.Add(details);

        Content = panel;
    }
}
