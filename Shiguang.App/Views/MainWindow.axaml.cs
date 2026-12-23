using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Platform;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MainWindow : Window
{
    private TrayIcon? _trayIcon;
    private bool _exitFromTray;

    public MainWindow()
    {
        InitializeComponent();

        // Merged title bar + menu row (沈清和 design 2026-12-16):
        // on Windows the client area extends into the decorations
        // and MainView's 40px row is the title bar (brand, menus,
        // sync capsule), marked ElementRole=TitleBar for native
        // drag / double-click maximize; snap and the system menu
        // stay native via WindowDecorations.Full.
        //
        // Caption buttons in this mode are NOT the DWM system set:
        // Win32 requests a managed (drawn) title bar when the
        // client area is extended, and Avalonia 12's Fluent theme
        // renders them through WindowDrawnDecorations. Its
        // default all-elements value adds a full-screen
        // button left of minimize — device-proven 2026-12-17: that
        // fourth button (46px, beyond the 138px = 3x46 reserve)
        // sat on the sync capsule and read as a duplicate
        // maximize; setting None then removed every button,
        // proving no system set exists underneath. Keep exactly
        // minimize / maximize / close: no full-screen button, no
        // drawn title text (the row carries its own brand).
        // Other platforms keep their system decorations and the
        // same row renders as a plain top bar.
        Closing += OnClosingToTray;
        if (OperatingSystem.IsWindows())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = DesktopWritingLayout.TitleBarHeight;
            WindowDecorations = WindowDecorations.Full;
            WindowDrawnDecorations.SetTitleBarDecorations(
                this,
                TitleBarDecorations.MinimizeButton
                    | TitleBarDecorations.MaximizeButton
                    | TitleBarDecorations.CloseButton);
        }
    }

    /// <summary>
    /// Close-to-tray (desktop settings, Windows only): closing
    /// hides the window and leaves a tray icon with open/quit;
    /// everywhere else closing quits as before.
    /// </summary>
    private void OnClosingToTray(object? sender, WindowClosingEventArgs e)
    {
        if (_exitFromTray || !OperatingSystem.IsWindows()
            || !DesktopWindowBehavior.CloseToTray)
        {
            return;
        }

        e.Cancel = true;
        Hide();
        EnsureTrayIcon();
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null)
        {
            _trayIcon.IsVisible = true;
            return;
        }

        var open = new NativeMenuItem(FuX.Core.Aot.Localization.LocalizationService.Instance.GetString("PcSettings.Tray.Open"));
        open.Click += (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };
        var exit = new NativeMenuItem(FuX.Core.Aot.Localization.LocalizationService.Instance.GetString("PcSettings.Tray.Exit"));
        exit.Click += (_, _) =>
        {
            _exitFromTray = true;
            if (_trayIcon is not null)
            {
                _trayIcon.IsVisible = false;
            }

            Close();
        };
        _trayIcon = new TrayIcon
        {
            ToolTipText = FuX.Core.Aot.Localization.LocalizationService.Instance.GetString("App.Title"),
            Menu = new NativeMenu { Items = { open, exit } },
            IsVisible = true,
        };
        try
        {
            using var stream = AssetLoader.Open(
                new Uri("avares://Shiguang.App/Assets/app-icon.png"));
            _trayIcon.Icon = new WindowIcon(stream);
        }
        catch
        {
            // Tray without an icon still offers open/quit.
        }

        _trayIcon.Clicked += (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };
    }
}
