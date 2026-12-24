using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// 我的 tab home, one-screen contract (2026-12-24 device report):
/// the page used to scroll by about one line (the footer), which
/// reads as "more content below" when there is none. The home is
/// now a fixed-section grid whose spacer rows absorb the height
/// difference between phones — no ScrollViewer, every section
/// (header through 关于时光 and the footer line) fully inside the
/// screen above the tab bar, rows keeping 44dp tap targets, at
/// both a tall (390x844) and a short (360x740) phone size.
/// </summary>
public sealed class MobileProfileOneScreenTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void ProfileHome_OneScreen_NoScroll_AllSectionsVisible()
    {
        RunSync(() =>
        {
            foreach (var (width, height) in new[] { (390.0, 844.0), (360.0, 740.0) })
            {
                var fixture = MobileShellFixture.Create();
                var view = new MobileMainView { DataContext = fixture.Shell };
                var window = new Window { Content = view, Width = width, Height = height };
                window.Show();
                PumpDispatcher(200);
                fixture.Shell.SelectedTab = 3; // ProfileTabIndex
                PumpDispatcher(300);
                Assert.True(fixture.Shell.Profile.IsHomePage);

                var home = view.GetVisualDescendants().OfType<Grid>()
                    .Single(grid => grid.Name == "ProfileHomeGrid");
                Assert.True(home.IsVisible);

                // No scrolling anywhere on the home page.
                Assert.DoesNotContain(
                    home.GetVisualDescendants().OfType<ScrollViewer>(),
                    viewer => viewer.IsVisible);

                // Every list row keeps a 44dp tap target and sits
                // fully inside the window (above the tab bar, which
                // occupies the bottom strip of the shell).
                var rows = home.GetVisualDescendants().OfType<Button>()
                    .Where(button => button.Classes.Contains("profile-row")
                                     && button.IsVisible)
                    .ToList();
                Assert.Equal(8, rows.Count);
                foreach (var row in rows)
                {
                    Assert.True(row.Bounds.Height >= 44,
                        $"row tap target {row.Bounds.Height}dp < 44 at {width}x{height}");
                    var origin = row.TranslatePoint(new Point(0, 0), view)!.Value;
                    Assert.True(origin.Y >= 0
                                && origin.Y + row.Bounds.Height <= height - 40,
                        $"row clipped at {width}x{height}: " +
                        $"y={origin.Y} h={row.Bounds.Height}");
                }

                // The last line (footer) is on screen too — that
                // was the one line that used to require scrolling.
                var footer = home.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Text is not null
                                     && block.Text.Contains("数据只存于本机"));
                var footerOrigin = footer.TranslatePoint(new Point(0, 0), view)!.Value;
                Assert.True(footerOrigin.Y + footer.Bounds.Height <= height - 40,
                    $"footer clipped at {width}x{height}: " +
                    $"y={footerOrigin.Y} h={footer.Bounds.Height}");

                // Content really fills the available height (elastic
                // spacers), not a compact block with a blank tail:
                // footer bottom within one spacer-cap of the tab bar.
                Assert.True(footerOrigin.Y + footer.Bounds.Height >= height - 120,
                    $"profile home leaves a blank tail at {width}x{height}: " +
                    $"footer bottom={footerOrigin.Y + footer.Bounds.Height}");

                var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
                if (!string.IsNullOrEmpty(shotDir))
                {
                    Directory.CreateDirectory(shotDir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(shotDir,
                        $"mobile-profile-{(int)width}x{(int)height}.png"));
                }

                window.Close();
            }
        });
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
