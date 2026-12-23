using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Shiguang.App.Views;

/// <summary>
/// Whole-window desktop settings page. Its own 40px title row is
/// marked ElementRole=TitleBar (native drag / drawn caption buttons
/// on Windows, exactly Minimize|Maximize|Close from MainWindow);
/// the 138px caption reserve mirrors the main shell.
/// </summary>
public partial class DesktopSettingsView : UserControl
{
    public DesktopSettingsView()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            CaptionSpacer.Width = DesktopWritingLayout.CaptionButtonsReserveWidth;
        }

        SettingsTitleBar.PointerPressed += OnTitleBarPointerPressed;
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(SettingsTitleBar).Properties.IsLeftButtonPressed ||
            TopLevel.GetTopLevel(this) is not Window window)
        {
            return;
        }

        if (e.Source is Avalonia.Visual source &&
            source.GetSelfAndVisualAncestors().Any(
                ancestor => ancestor is Button or ToggleButton or MenuItem))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            window.WindowState = window.WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            e.Handled = true;
            return;
        }

        window.BeginMoveDrag(e);
    }
}
