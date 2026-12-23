using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Mobile settings page, approved mockup v2 (2026-12-21): one screen,
/// four groups （编辑/外观/每日提醒/数据）, instant apply — no Save
/// button, no ready status, no blue switches, no On/Off. These
/// probes drive the real shell view and assert the contract,
/// including what must NOT be there, and capture the actual render
/// when SHIGUANG_SCREENSHOT_DIR is set.
/// </summary>
public sealed class MobileSettingsPageTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void SettingsPage_OneScreen_NoSaveButton_NoToggleSwitches()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 390, 844);
            OpenSettings(fixture);

            var texts = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsVisible)
                .Select(block => block.Text)
                .ToList();
            Assert.DoesNotContain("保存设置", texts);
            Assert.DoesNotContain("就绪", texts);
            Assert.DoesNotContain("On", texts);
            Assert.DoesNotContain("Off", texts);
            // Factory reset lives in Settings (danger row in the
            // 数据 card), not on the About page (2026-12-21).
            Assert.Contains("恢复出厂设置", texts);

            // The old blue Fluent ToggleSwitch is gone from the page;
            // switches are the amber settings-switch ToggleButtons.
            var switches = view.GetVisualDescendants().OfType<ToggleSwitch>()
                .Where(toggle => toggle.IsVisible)
                .ToList();
            Assert.Empty(switches);
            var amberSwitches = view.GetVisualDescendants()
                .OfType<Avalonia.Controls.Primitives.ToggleButton>()
                .Where(button => button.Classes.Contains("settings-switch") && button.IsVisible)
                .ToList();
            Assert.True(amberSwitches.Count >= 3,
                $"expected >=3 amber switches, got {amberSwitches.Count}");

            // One screen: every settings card is fully inside the
            // window height without scrolling.
            var cards = view.GetVisualDescendants().OfType<Border>()
                .Where(border => border.Classes.Contains("settings-card") && border.IsVisible)
                .ToList();
            Assert.Equal(4, cards.Count);
            foreach (var card in cards)
            {
                var origin = card.TranslatePoint(new Point(0, 0), view)!.Value;
                Assert.True(origin.Y >= 0 && origin.Y + card.Bounds.Height <= 844,
                    $"card overflows one screen: y={origin.Y} h={card.Bounds.Height}");
            }

            var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            if (!string.IsNullOrEmpty(shotDir))
            {
                Directory.CreateDirectory(shotDir);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(shotDir, "mobile-settings-390.png"));
            }

            window.Close();
        });
    }

    [Fact]
    public async Task InstantApply_PersistsWithoutSave()
    {
        var fixture = MobileShellFixture.Create();
        var settings = fixture.Settings;
        Assert.True(settings.InstantApply);

        // LoadAsync is fire-and-forget from the constructor; wait
        // until it has landed before editing.
        for (var i = 0; i < 100; i++)
        {
            settings.EditorFontSize = 15;
            await Task.Delay(20);
            var stored = await fixture.SettingsService.GetAsync(SettingKeys.EditorFontSize, 0);
            if (stored == 15)
            {
                break;
            }
        }

        settings.IncreaseFontSizeCommand.Execute(null);
        settings.AutoSaveEnabled = false;
        settings.SelectIntervalCommand.Execute(30);
        settings.SelectFontFamilyCommand.Execute("LXGW WenKai");
        await Task.Delay(200);

        Assert.Equal(16, await fixture.SettingsService.GetAsync(SettingKeys.EditorFontSize, 0));
        Assert.False(await fixture.SettingsService.GetAsync(SettingKeys.AutoSaveEnabled, true));
        Assert.Equal(30, await fixture.SettingsService.GetAsync(SettingKeys.AutoSaveIntervalSeconds, 0));
        Assert.Equal("LXGW WenKai",
            await fixture.SettingsService.GetAsync(SettingKeys.EditorFontFamily, ""));
        Assert.True(settings.IntervalChips.Single(chip => chip.Seconds == 30).IsSelected);
    }

    [Fact]
    public void FontSizeStepper_Clamps14To22_AndSheetBackClosesFirst()
    {
        var fixture = MobileShellFixture.Create();
        var settings = fixture.Settings;

        settings.EditorFontSize = 22;
        settings.IncreaseFontSizeCommand.Execute(null);
        Assert.Equal(22, settings.EditorFontSize);
        settings.EditorFontSize = 14;
        settings.DecreaseFontSizeCommand.Execute(null);
        Assert.Equal(14, settings.EditorFontSize);

        settings.OpenSheetNamedCommand.Execute("font");
        Assert.True(settings.IsFontSheetOpen);
        Assert.True(settings.TryHandleBack());
        Assert.False(settings.IsAnySheetOpen);
    }

    private static void OpenSettings(MobileShellFixture fixture)
    {
        fixture.Shell.SelectedTab = 3; // ProfileTabIndex
        PumpDispatcher(300);
        fixture.Shell.Profile.OpenSettingsCommand.Execute(null);
        PumpDispatcher(300);
        Assert.True(fixture.Shell.Profile.IsSettingsPage);
    }

    private static (MobileMainView View, Window Window) ShowShell(
        MobileShellFixture fixture, double width, double height)
    {
        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = width, Height = height };
        window.Show();
        PumpDispatcher(200);
        return (view, window);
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
