using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Theming;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// 藏青 navy theme: color-only change (user ruling) — switching
/// Dark → Navy → Light must not move any layout rectangle, only
/// token colors change. Desktop 1280 + mobile 390 renders land in
/// SHIGUANG_SCREENSHOT_DIR when set.
/// </summary>
public sealed class NavyThemeRenderTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void Desktop_SwitchToNavy_ColorsChange_LayoutRectsUnchanged()
    {
        Session.Dispatch(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1280, Height = 800 };
            window.Show();
            Pump(600);

            Rect RectOf(string name)
            {
                var control = view.GetVisualDescendants().OfType<Control>()
                    .Single(c => c.Name == name);
                var origin = control.TranslatePoint(new Point(0, 0), window)!.Value;
                return new Rect(origin, control.Bounds.Size);
            }

            Color Token(string key)
            {
                Assert.True(view.TryFindResource(
                    key, window.ActualThemeVariant, out var value));
                return ((SolidColorBrush)value!).Color;
            }

            fixture.ThemeService.SetChoiceAsync(AppThemeChoice.Dark)
                .GetAwaiter().GetResult();
            Pump(300);
            var darkRects = new[]
            {
                RectOf("EntryListPane"), RectOf("WriteTodayRailButton"),
                RectOf("ModuleDiaryButton"),
            };
            Assert.Equal(Color.Parse("#1E2125"), Token("SgListBackground"));
            Shot(window, "theme-desktop-dark-1280.png");

            fixture.ThemeService.SetChoiceAsync(AppThemeChoice.Navy)
                .GetAwaiter().GetResult();
            Pump(300);
            Assert.Equal(Color.Parse("#171E2A"), Token("SgListBackground"));
            Assert.Equal(Color.Parse("#141A24"), Token("SgNavBackground"));
            Assert.Equal(Color.Parse("#1C2433"), Token("SgEditorBackground"));
            Assert.Equal(Color.Parse("#F59E0B"), Token("SgAccent"));
            Assert.Equal(darkRects, new[]
            {
                RectOf("EntryListPane"), RectOf("WriteTodayRailButton"),
                RectOf("ModuleDiaryButton"),
            });
            Shot(window, "theme-desktop-navy-1280.png");

            fixture.ThemeService.SetChoiceAsync(AppThemeChoice.Light)
                .GetAwaiter().GetResult();
            Pump(300);
            Assert.Equal(darkRects, new[]
            {
                RectOf("EntryListPane"), RectOf("WriteTodayRailButton"),
                RectOf("ModuleDiaryButton"),
            });
            Shot(window, "theme-desktop-light-1280.png");

            // Restore the shipped default for other hosted classes.
            fixture.ThemeService.SetChoiceAsync(AppThemeChoice.Dark)
                .GetAwaiter().GetResult();
            Pump(200);
            window.Close();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [HostedFact]
    public void Mobile_SwitchToNavy_ColorsChange_LayoutRectsUnchanged()
    {
        Session.Dispatch(() =>
        {
            var fixture = MobileShellFixture.Create();
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 390, Height = 844 };
            window.Show();
            Pump(600);

            var buttons = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible)
                .Take(6)
                .Select(b => new Rect(
                    b.TranslatePoint(new Point(0, 0), window)!.Value, b.Bounds.Size))
                .ToArray();
            Assert.NotEmpty(buttons);

            fixture.ThemeService.SetChoiceAsync(AppThemeChoice.Navy)
                .GetAwaiter().GetResult();
            Pump(300);
            Assert.True(view.TryFindResource(
                "SgBackground", window.ActualThemeVariant, out var value));
            Assert.Equal(Color.Parse("#1C2433"), ((SolidColorBrush)value!).Color);
            var after = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible)
                .Take(6)
                .Select(b => new Rect(
                    b.TranslatePoint(new Point(0, 0), window)!.Value, b.Bounds.Size))
                .ToArray();
            Assert.Equal(buttons, after);
            Shot(window, "theme-mobile-navy-390.png");

            fixture.ThemeService.SetChoiceAsync(AppThemeChoice.Dark)
                .GetAwaiter().GetResult();
            Pump(200);
            window.Close();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void Shot(Window window, string name)
    {
        var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(dir, name));
    }

    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
