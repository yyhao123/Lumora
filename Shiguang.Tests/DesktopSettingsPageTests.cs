using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuX.Core.Aot.Localization;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Whole-window desktop settings page (approved mockup
/// shi-guang-pc-she-zhi-jie-mian-xiao-guo-tu): 4 groups / 9
/// categories in order, search filtering, default landing,
/// in-page vault-conflict panel (never a dialog), unified thin
/// scrollbar, and a headless render of the real shell overlay.
/// </summary>
public sealed class DesktopSettingsPageTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private static DesktopSettingsViewModel CreateViewModel()
    {
        var settingsService = new FakeSettingsService();
        return new DesktopSettingsViewModel(
            new SettingsViewModel(settingsService, LocalizationService.Instance),
            new AboutViewModel(
                new StubAppVersionService(), new StubExternalLinkService(),
                new RecordingClipboardService()),
            settingsService);
    }

    [Fact]
    public void NavGroups_NineCategoriesInMockupOrder()
    {
        var viewModel = CreateViewModel();
        var groups = viewModel.NavGroups;
        Assert.Equal(4, groups.Count);
        Assert.Equal(
            new[]
            {
                DesktopSettingsCategory.General,
                DesktopSettingsCategory.Appearance,
                DesktopSettingsCategory.Book,
                DesktopSettingsCategory.Accounting,
                DesktopSettingsCategory.Vault,
                DesktopSettingsCategory.Sync,
                DesktopSettingsCategory.Ai,
                DesktopSettingsCategory.Storage,
                DesktopSettingsCategory.About,
            },
            groups.SelectMany(group => group.Items)
                .Select(item => item.Category).ToArray());
        Assert.Equal(
            new[] { 2, 3, 2, 2 },
            groups.Select(group => group.Items.Count).ToArray());
    }

    [Fact]
    public void Search_FiltersCategoriesAndHidesEmptyGroups()
    {
        var viewModel = CreateViewModel();
        viewModel.SearchText = "同步";
        var groups = viewModel.NavGroups;
        Assert.Single(groups);
        Assert.Equal(
            DesktopSettingsCategory.Sync,
            Assert.Single(groups[0].Items).Category);

        viewModel.SearchText = "不存在的设置xyz";
        Assert.Empty(viewModel.NavGroups);

        viewModel.SearchText = string.Empty;
        Assert.Equal(4, viewModel.NavGroups.Count);
    }

    [Fact]
    public void DefaultLanding_GeneralFromSettings_SyncFromSyncEntry()
    {
        var viewModel = CreateViewModel();
        viewModel.OpenAt(fromSyncEntry: false);
        Assert.Equal(DesktopSettingsCategory.General, viewModel.Category);
        viewModel.OpenAt(fromSyncEntry: true);
        Assert.Equal(DesktopSettingsCategory.Sync, viewModel.Category);
        Assert.False(viewModel.ShowVaultConflict);
    }

    [Fact]
    public void SettingsPage_NoDialogs_ConflictPanelHasThreeOptions()
    {
        var mainViewCode = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml.cs");
        Assert.Contains("DesktopSettingsOverlay", mainViewCode);
        Assert.DoesNotContain("new SettingsView", mainViewCode);
        Assert.DoesNotContain("new SyncSettingsView", mainViewCode);

        var axaml = ReadRepoFile(
            "Shiguang.App", "Views", "DesktopSettingsView.axaml");
        Assert.Contains("ShowVaultConflict", axaml);
        Assert.Contains("VaultConflictJoinCommand", axaml);
        Assert.Contains("VaultConflictKeepLocalCommand", axaml);
        Assert.Contains("VaultConflictDestroyCommand", axaml);
        Assert.Contains("ColumnDefinitions=\"250,*\"", axaml);
        Assert.Contains("MaxWidth=\"740\"", axaml);
        Assert.Contains("ElementRole=\"TitleBar\"", axaml);
    }

    [Fact]
    public void ScrollBarStyle_ThinWithArrows()
    {
        var app = ReadRepoFile("Shiguang.App", "App.axaml");
        Assert.Contains("ScrollBar:vertical", app);
        Assert.Contains("PART_LineUpButton", app);
        Assert.Contains("PART_LineDownButton", app);
        Assert.Contains("SmallChange\" Value=\"48\"", app);
        Assert.Contains("Opacity\" Value=\"0.22\"", app);
        Assert.Contains("Opacity\" Value=\"0.36\"", app);
        Assert.Contains("Opacity\" Value=\"0.48\"", app);
    }

    [HostedFact]
    public void SettingsOverlay_RendersGeneralAndSync()
    {
        Session.Dispatch(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1280, Height = 820 };
            window.Show();
            Pump(300);

            fixture.Shell.OpenSettingsCommand.Execute(null);
            Pump(300);
            var overlay = view.GetVisualDescendants()
                .OfType<DesktopSettingsView>().Single();
            Assert.True(overlay.IsVisible);
            Assert.Equal(
                DesktopSettingsCategory.General,
                fixture.Shell.DesktopSettings!.Category);
            var texts = overlay.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsVisible)
                .Select(block => block.Text).ToList();
            Assert.Contains("返回应用", texts.Select(t => t?.Replace("← ", "")));
            Assert.Contains("通用", texts);
            Assert.Contains("同步", texts);
            SaveFrame(window, "pc-settings-general.png");

            fixture.Shell.OpenSyncCommand.Execute(null);
            Pump(300);
            Assert.Equal(
                DesktopSettingsCategory.Sync,
                fixture.Shell.DesktopSettings.Category);
            SaveFrame(window, "pc-settings-sync.png");

            fixture.Shell.DesktopSettings.CloseCommand.Execute(null);
            Pump(100);
            Assert.False(overlay.IsVisible);
            window.Close();
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void SaveFrame(Window window, string name)
    {
        var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
        if (string.IsNullOrEmpty(shotDir))
        {
            return;
        }

        Directory.CreateDirectory(shotDir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(shotDir, name));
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

    private static string ReadRepoFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(
            new[] { directory!.FullName }.Concat(parts).ToArray()));
    }
}
