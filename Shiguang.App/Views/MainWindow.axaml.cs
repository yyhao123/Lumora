using Avalonia.Controls;
using Avalonia.Controls.Chrome;

namespace Shiguang.App.Views;

public partial class MainWindow : Window
{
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
}
