using Avalonia.Controls;

namespace Shiguang.App.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Merged title bar + menu row (沈清和 design 2026-12-16),
        // route 1: on Windows the client area extends into the
        // decorations and the system caption buttons stay
        // (WindowDecorations.Full), so snap, snap-layout hover,
        // double-click maximize and the system menu remain native;
        // MainView's 40px title-bar row reserves 138px at its right
        // end for those buttons and marks itself
        // WindowDecorationProperties.ElementRole=TitleBar for native
        // dragging. Whether the DWM buttons blend with the dark
        // chrome can only be judged on a real Windows machine; if
        // they do not, route 2 (self-drawn caption buttons +
        // WindowDecorations.BorderOnly + BeginMoveDrag) is the
        // fallback. Other platforms keep their system decorations
        // and the same row renders as a plain top bar.
        if (OperatingSystem.IsWindows())
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = DesktopWritingLayout.TitleBarHeight;
            WindowDecorations = WindowDecorations.Full;
        }
    }
}
