using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Merged desktop title bar + menu row (沈清和 design 2026-12-16):
/// one 40px row — brand, sidebar toggle, 9 menus left-aligned,
/// elastic drag area, sync capsule, drawn caption buttons
/// reserved at the right end on Windows (extended client
/// area + WindowDecorations.Full, native snap / double-click /
/// system menu). The sandbox cannot run Windows, so the native
/// behaviours are pinned structurally here and remain on the
/// user's real-device checklist; layout and narrow-window
/// degradation are probed headlessly.
/// </summary>
public sealed class DesktopTitleBarTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [Theory]
    [InlineData(1600, false, false)]
    [InlineData(1000, false, false)]
    [InlineData(999, true, false)]
    [InlineData(900, true, false)]
    [InlineData(899, true, true)]
    [InlineData(860, true, true)]
    public void NarrowWindowBreakpoints_MatchDesign(
        double width, bool capsuleCompact, bool menuCompact)
    {
        Assert.Equal(capsuleCompact, DesktopWritingLayout.IsCapsuleCompact(width));
        Assert.Equal(menuCompact, DesktopWritingLayout.IsMenuCompact(width));
    }

    [Fact]
    public void TitleBarConstants_MatchDesign()
    {
        Assert.Equal(40, DesktopWritingLayout.TitleBarHeight);
        Assert.Equal(138, DesktopWritingLayout.CaptionButtonsReserveWidth);
    }

    [Fact]
    public void MainWindow_ExtendsClientAreaOnWindowsOnly()
    {
        var code = ReadRepoFile("Shiguang.App", "Views", "MainWindow.axaml.cs");
        Assert.Contains("OperatingSystem.IsWindows()", code);
        Assert.Contains("ExtendClientAreaToDecorationsHint = true", code);
        Assert.Contains(
            "ExtendClientAreaTitleBarHeightHint = DesktopWritingLayout.TitleBarHeight",
            code);
        Assert.Contains("WindowDecorations = WindowDecorations.Full", code);

        // Caption buttons are theme-drawn in extended-client-area
        // mode (no DWM set underneath): exactly minimize /
        // maximize / close. The default All adds a full-screen
        // button that sat on the sync capsule; None removed every
        // button (both device-proven 2026-12-17).
        Assert.Contains(
            "WindowDrawnDecorations.SetTitleBarDecorations(",
            code);
        Assert.Contains("TitleBarDecorations.MinimizeButton", code);
        Assert.Contains("TitleBarDecorations.MaximizeButton", code);
        Assert.Contains("TitleBarDecorations.CloseButton", code);
        Assert.DoesNotContain("TitleBarDecorations.None", code);
        Assert.DoesNotContain("TitleBarDecorations.All", code);
        Assert.DoesNotContain("FullScreenButton", code);
    }

    [Fact]
    public void MainView_TitleBarRowIsOneMergedRow()
    {
        var axaml = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml");

        // One 40px row above content + status bar; the old 52px
        // top bar and its duplicate status text are gone. The Auto
        // row is the vault-join pending banner (height 0 while
        // hidden, so the shell layout is unchanged normally).
        Assert.Contains("RowDefinitions=\"40,Auto,*,34\"", axaml);
        Assert.DoesNotContain("RowDefinitions=\"52,*,34\"", axaml);
        Assert.Equal(
            1, CountOccurrences(axaml, "Text=\"{Binding StatusMessage}\""));

        // Native drag region marking + caption reserve + capsule.
        Assert.Contains(
            "chrome:WindowDecorationProperties.ElementRole=\"TitleBar\"", axaml);
        // Interactive children inside the TitleBar row must be
        // marked User, otherwise the Windows chrome hit-test
        // treats the whole row as caption and swallows their
        // clicks (device-proven 2026-12-17: all menus dead).
        // Exactly four: sidebar toggle, menu, sync-now
        // button, sync capsule.
        Assert.Equal(
            4, CountOccurrences(
                axaml,
                "chrome:WindowDecorationProperties.ElementRole=\"User\""));
        Assert.Contains("x:Name=\"CaptionSpacer\"", axaml);
        Assert.Contains("x:Name=\"SyncCapsule\"", axaml);
        Assert.Contains("Classes=\"title-menu\"", axaml);

        // Brand mark is the real app icon image, no glyph stamped
        // on an amber tile (user feedback 2026-12-17).
        Assert.Contains("Classes=\"brand-tile\"", axaml);
        Assert.Contains("Source=\"/Assets/app-icon.png\"", axaml);
        Assert.DoesNotContain("Text=\"时\"", axaml);
    }

    [Fact]
    public void MainView_DragFallbackUsesSystemMoveLoop()
    {
        var code = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml.cs");
        Assert.Contains("window.BeginMoveDrag(e)", code);
        Assert.Contains("e.ClickCount == 2", code);
        // Never simulate dragging by moving the window manually:
        // that loses snap and multi-monitor DPI handling.
        Assert.DoesNotContain(".Position =", code);
    }

    [HostedFact]
    public void TitleBar_LayoutBrandMenuCapsuleInOneRow()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1400, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var titleBar = view.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "TitleBarBorder");
            Assert.Equal(40, titleBar.Bounds.Height);

            var menu = view.GetVisualDescendants().OfType<Menu>()
                .Single(m => m.Name == "TitleMenu");
            var topLevel = menu.Items.OfType<MenuItem>().ToList();
            Assert.Equal(9, topLevel.Count);

            var capsule = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "SyncCapsule");
            var syncNow = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "SyncNowButton");
            var sidebar = view.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Single(toggle => toggle.Name == "WorkspaceSidebar");

            // Chrome hit-test roles: the row drags natively, the
            // interactive children receive their own input.
            Assert.Equal(
                Avalonia.Input.WindowDecorationsElementRole.TitleBar,
                Avalonia.Controls.Chrome.WindowDecorationProperties
                    .GetElementRole(titleBar));
            foreach (var interactive in new Avalonia.Visual[]
                     { sidebar, menu, syncNow, capsule })
            {
                Assert.Equal(
                    Avalonia.Input.WindowDecorationsElementRole.User,
                    Avalonia.Controls.Chrome.WindowDecorationProperties
                        .GetElementRole(interactive));
            }

            // Left → right in one row: sidebar toggle, menu,
            // sync-now button, capsule (button left of capsule).
            Assert.True(sidebar.Bounds.X < menu.Bounds.X);
            Assert.True(menu.Bounds.X + menu.Bounds.Width < syncNow.Bounds.X);
            Assert.True(syncNow.Bounds.X + syncNow.Bounds.Width <= capsule.Bounds.X);
            Assert.True(syncNow.Bounds.Y < 40);
            Assert.True(capsule.Bounds.Y < 40);

            // Scheme A (沈清和 2026-12-19, user pick): 32x32
            // transparent icon button, 8px gap to the capsule
            // (one sync group), double-arc icon at 18px / 1.8
            // stroke — the same Path data as mobile scheme A.
            Assert.Equal(32, syncNow.Bounds.Width);
            Assert.Equal(32, syncNow.Bounds.Height);
            Assert.Equal(
                8,
                capsule.Bounds.X
                    - (syncNow.Bounds.X + syncNow.Bounds.Width));
            var syncIcon = syncNow.GetVisualDescendants()
                .OfType<Avalonia.Controls.Shapes.Path>()
                .Single(path => path.Classes.Contains("sync-refresh-icon"));
            Assert.Equal(18, syncIcon.Width);
            Assert.Equal(18, syncIcon.Height);
            Assert.Equal(1.8, syncIcon.StrokeThickness);
            // Geometry bounds ~15.8 units square (Bezier arcs,
            // never the deforming A command).
            Assert.InRange(syncIcon.Data!.Bounds.Width, 15, 17);
            Assert.InRange(syncIcon.Data.Bounds.Height, 15, 17);

            // Full-width: capsule label shown, menu not compact.
            var label = view.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Name == "SyncCapsuleLabel");
            Assert.True(label.IsVisible);
            Assert.DoesNotContain("compact", menu.Classes);

            // Narrow (860 = MinWidth): capsule collapses to
            // dot + icon, menu padding compacts, nothing overflows.
            window.Width = 860;
            PumpDispatcher(300);
            Assert.False(label.IsVisible);
            Assert.Contains("compact", menu.Classes);
            Assert.True(capsule.Bounds.X + capsule.Bounds.Width <= 860);

            window.Close();
        });
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static string ReadRepoFile(params string[] parts) =>
        File.ReadAllText(Path.Combine([FindRepoRoot(), .. parts]));

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void PumpDispatcher(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
