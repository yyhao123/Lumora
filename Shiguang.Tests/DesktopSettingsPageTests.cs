using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FuX.Core.Aot.Localization;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Services;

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

    private static DesktopSettingsViewModel CreateViewModel(
        FakeSettingsService? settingsService = null)
    {
        settingsService ??= new FakeSettingsService();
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
    public void NavItems_EachCategoryHasDistinctLineIcon_NoArcCommands()
    {
        var icons = DesktopSettingsViewModel.AllNavItems
            .Select(item => item.IconData).ToList();
        Assert.Equal(9, icons.Count);
        Assert.Equal(9, icons.Distinct().Count());
        foreach (var icon in icons)
        {
            Assert.False(string.IsNullOrWhiteSpace(icon));
            // Arc (A) commands deform in Avalonia icon Path data
            // (2026-12-18, PR #60); circles are Bézier curves.
            Assert.DoesNotMatch(@"(^|\s)A[\d\s,]", icon);
        }

        var axaml = ReadRepoFile(
            "Shiguang.App", "Views", "DesktopSettingsView.axaml");
        Assert.Contains("Width=\"17\" Height=\"17\"", axaml);
        Assert.Contains("Data=\"{Binding IconData}\"", axaml);
        // On-state switch track is amber via the Fluent template.
        Assert.Contains(
            "ToggleSwitch.set-switch:checked /template/ Border#OuterBorder",
            axaml);
        Assert.Contains("SgSetAmber", axaml);
    }

    [Fact]
    public async Task CloseToTray_DefaultsToExit_RespectsStoredPreference()
    {
        var fresh = CreateViewModel();
        await Task.Delay(50);
        Assert.False(fresh.CloseToTray);
        Assert.True(fresh.CloseToExit);

        // A stored "Exit" is never overridden by the default.
        var stored = new FakeSettingsService();
        await stored.SetAsync(SettingKeys.DesktopCloseAction, "Exit");
        var exited = CreateViewModel(stored);
        await Task.Delay(50);
        Assert.False(exited.CloseToTray);
        Assert.True(exited.CloseToExit);

        await stored.SetAsync(SettingKeys.DesktopCloseAction, "Tray");
        var tray = CreateViewModel(stored);
        await Task.Delay(50);
        Assert.Equal(OperatingSystem.IsWindows(), tray.CloseToTray);
        Assert.Equal(!OperatingSystem.IsWindows(), tray.CloseToExit);
    }

    [Fact]
    public async Task FontSize_Range14To22_Stored12ClampsTo14()
    {
        var settingsService = new FakeSettingsService();
        await settingsService.SetAsync(SettingKeys.EditorFontSize, 12);
        var settings = new SettingsViewModel(
            settingsService, LocalizationService.Instance);
        await Task.Delay(50);

        Assert.Equal(14, settings.EditorFontSize);
        Assert.Equal(
            14, await settingsService.GetAsync(SettingKeys.EditorFontSize, 0));
        Assert.Equal(
            new[] { 14, 15, 16, 17, 18, 19, 20, 21, 22 },
            settings.FontSizes.ToArray());

        settings.DecreaseFontSizeCommand.Execute(null);
        Assert.Equal(14, settings.EditorFontSize);
        settings.EditorFontSize = 22;
        settings.IncreaseFontSizeCommand.Execute(null);
        Assert.Equal(22, settings.EditorFontSize);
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
        // Settings surfaces align with the main shell theme
        // (grey-blue dark), amber is accent only.
        Assert.Contains(
            "x:Key=\"SgSetBg\" Color=\"#141618\"", app);
        Assert.Contains(
            "x:Key=\"SgSetSide\" Color=\"#1A1D20\"", app);
        Assert.Contains(
            "x:Key=\"SgSetPanel\" Color=\"#2B2F31\"", app);
        Assert.DoesNotContain("#171512", app);
        Assert.DoesNotContain("#1E1B16", app);
    }

    [Fact]
    public void BookPage_RememberSwitch_DirectEnable_ErrorLineUnderSwitch()
    {
        // Regression (device, PR #107 branch): flipping 记住解锁
        // on snapped back with no way to set it — the enable
        // confirmation lived only inside the collapsed embedded
        // book flow. User ruling: already unlocked means no
        // second password entry; the switch enables directly and
        // failures show under the switch, never silently.
        var axaml = ReadRepoFile(
            "Shiguang.App", "Views", "DesktopSettingsView.axaml");
        Assert.Contains("Book.RememberedUnlockEnabled, Mode=TwoWay", axaml);
        Assert.Contains("Book.RememberedEnableError", axaml);
        Assert.Contains("Book.HasRememberedEnableError", axaml);
        Assert.DoesNotContain("RememberedEnablePassword", axaml);
        var vm = ReadRepoFile(
            "Shiguang.App", "ViewModels", "DiaryEncryptionViewModel.cs");
        Assert.Contains("EnableRememberedUnlockCoreAsync", vm);
        Assert.DoesNotContain("ConfirmingRememberedEnable", vm);
    }

    [Fact]
    public void AboutPage_SinglePcPage_AllEntries_NoMobileAboutView()
    {
        // Device feedback: the PC About page showed the new PC
        // rows and, below them, the whole mobile AboutView.
        // The PC page must be the only About surface here, with
        // every mobile entry present as a settings row.
        var axaml = ReadRepoFile(
            "Shiguang.App", "Views", "DesktopSettingsView.axaml");
        Assert.DoesNotContain("views:AboutView", axaml);
        Assert.DoesNotContain("ShowAboutFlow", axaml);
        foreach (var key in new[]
                 {
                     "PcSettings.Support", "PcSettings.Website",
                     "About.Weibo", "PcSettings.Feedback",
                     "About.Changelog", "About.Faq",
                     "About.Privacy", "About.Licenses",
                 })
        {
            Assert.Contains(key, axaml);
        }

        // Content/links reuse the mobile About view-model's
        // real data and commands.
        foreach (var binding in new[]
                 {
                     "About.OpenWeiboCommand", "About.Changelog",
                     "About.FaqItems", "About.PrivacyParagraphs",
                     "About.Licenses", "About.SaveWechatQrCommand",
                     "About.OpenAfdianCommand",
                     "About.SendFeedbackEmailCommand",
                 })
        {
            Assert.Contains(binding, axaml);
        }
    }

    [HostedFact]
    public void SettingsOverlay_RendersGeneralAndSync()
    {
        Session.Dispatch(() =>
        {
            var fixture = DesktopShellFixture.Create(configureSession: session =>
            {
                session.HasEncryption = true;
                session.Password = "password123";
                session.RememberedSupported = true;
            });
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1280, Height = 820 };
            window.Show();
            Pump(300);

            var editor = view.GetVisualDescendants()
                .OfType<DiaryEditorView>().Single();
            Assert.False(editor.SuppressNativeSurfaces);
            Assert.Contains(
                editor.GetVisualDescendants().OfType<NativeWebView>(),
                webView => IsEffectivelyVisible(webView));

            SaveFrame(window, "pc-main.png");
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

            // On-state switch track is amber, not Fluent blue:
            // Avalonia 12's template paints the fill on
            // SwitchKnobBounds, over OuterBorder.
            var toggle = overlay.GetVisualDescendants()
                .OfType<ToggleSwitch>()
                .First(candidate => IsEffectivelyVisible(candidate)
                    && candidate.IsEnabled);
            toggle.IsChecked = true;
            Pump(200);
            var track = toggle.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "SwitchKnobBounds");
            Assert.Equal(
                "#ffd99a4e",
                track.Background?.ToString()?.ToLowerInvariant());
            toggle.IsChecked = false;
            Pump(100);

            // Airspace regression (device 2026-12-23): the
            // editor's NativeWebView painted over the settings
            // page as a grey block. While the overlay is open no
            // native surface may be effectively visible.
            Assert.True(editor.SuppressNativeSurfaces);
            Assert.DoesNotContain(
                editor.GetVisualDescendants().OfType<NativeWebView>(),
                webView => IsEffectivelyVisible(webView));

            // Book page, locked: every row under 解锁状态 must
            // render (the grey block covered exactly these).
            fixture.Shell.DesktopSettings.SelectCategoryCommand.Execute(
                DesktopSettingsCategory.Book);
            Pump(300);
            var bookTexts = overlay.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsVisible
                    && IsEffectivelyVisible(block))
                .Select(block => block.Text).ToList();
            Assert.Contains("解锁状态", bookTexts);
            Assert.Contains("已锁定", bookTexts);
            Assert.Contains("记住解锁", bookTexts);
            Assert.Contains("日记本密码", bookTexts);
            Assert.Contains("导出日记", bookTexts);
            Assert.Contains("新建日记本", bookTexts);
            SaveFrame(window, "pc-settings-book-locked.png");

            // Locked: unlock entry on the status row; change/export
            // disabled instead of dead clicks.
            var settings = fixture.Shell.DesktopSettings!;
            Assert.True(settings.BookIsLocked);
            var bookButtons = overlay.GetVisualDescendants().OfType<Button>()
                .Where(button => IsEffectivelyVisible(button)).ToList();
            Assert.Contains(bookButtons,
                button => button.Content as string == "解锁");
            Assert.All(
                bookButtons.Where(button =>
                    button.Content as string is "修改" or "导出"),
                button => Assert.False(button.IsEnabled));

            // Locked: the remember-unlock switch is disabled.
            Assert.False(settings.RememberUnlockAvailable);
            Assert.False(overlay.GetVisualDescendants()
                .OfType<ToggleSwitch>()
                .Single(candidate => IsEffectivelyVisible(candidate))
                .IsEnabled);

            settings.ToggleUnlockPanelCommand.Execute(null);
            Pump(300);
            Assert.True(settings.ShowUnlockPanel);
            SaveFrame(window, "pc-settings-book-unlock-panel.png");

            settings.Book!.UnlockPassword = "password123";
            settings.Book.UnlockCommand.Execute(null);
            Pump(800);
            Assert.True(settings.BookIsUnlocked);
            Assert.False(settings.ShowUnlockPanel);
            var unlockedTexts = overlay.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(block => IsEffectivelyVisible(block))
                .Select(block => block.Text).ToList();
            Assert.Contains("已解锁", unlockedTexts);
            Assert.All(
                overlay.GetVisualDescendants().OfType<Button>()
                    .Where(button => IsEffectivelyVisible(button)
                        && button.Content as string is "修改" or "导出"),
                button => Assert.True(button.IsEnabled));
            SaveFrame(window, "pc-settings-book-unlocked.png");

            // Remember-unlock switch (device regression on the
            // #107 branch): unlocked + off, flipping it on
            // enables directly (no second password) and holds.
            Assert.True(settings.RememberUnlockAvailable);
            Assert.False(settings.Book!.RememberedUnlockEnabled);
            var rememberToggle = overlay.GetVisualDescendants()
                .OfType<ToggleSwitch>()
                .Single(candidate => IsEffectivelyVisible(candidate));
            Assert.True(rememberToggle.IsEnabled);
            Assert.False(rememberToggle.IsChecked);
            settings.Book.RememberedUnlockEnabled = true;
            Pump(800);
            Assert.True(settings.Book.RememberedUnlockEnabled);
            Assert.False(settings.Book.HasRememberedEnableError);
            Pump(300);
            Assert.True(rememberToggle.IsChecked);
            SaveFrame(window, "pc-settings-book-remember-on.png");

            // Leaving and re-entering the book page re-reads
            // custody: the switch is still on.
            settings.SelectCategoryCommand.Execute(
                DesktopSettingsCategory.General);
            Pump(200);
            settings.SelectCategoryCommand.Execute(
                DesktopSettingsCategory.Book);
            Pump(500);
            Assert.True(settings.Book.RememberedUnlockEnabled);
            Assert.True(rememberToggle.IsChecked);

            // Turning it off takes effect directly, no password.
            settings.Book.RememberedUnlockEnabled = false;
            Pump(500);
            Assert.False(settings.Book.RememberedUnlockEnabled);

            // About page: one PC page only (no embedded mobile
            // AboutView), every entry present as a row.
            settings.SelectCategoryCommand.Execute(
                DesktopSettingsCategory.About);
            Pump(400);
            Assert.Empty(overlay.GetVisualDescendants()
                .OfType<AboutView>());
            var aboutTexts = overlay.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(block => IsEffectivelyVisible(block))
                .Select(block => block.Text).ToList();
            foreach (var entry in new[]
                     {
                         "支持时光", "软件官网", "软件微博", "问题反馈",
                         "更新日志", "常见问题", "隐私说明",
                         "开源许可与致谢",
                     })
            {
                Assert.Contains(entry, aboutTexts);
            }

            SaveFrame(window, "pc-settings-about.png");

            // Changelog + FAQ expand in-page in PC style.
            settings.ToggleAboutChangelogCommand.Execute(null);
            settings.ToggleAboutFaqCommand.Execute(null);
            Pump(400);
            Assert.True(settings.ShowAboutChangelog);
            Assert.True(settings.ShowAboutFaq);
            SaveFrame(window, "pc-settings-about-changelog-faq.png");
            settings.ToggleAboutChangelogCommand.Execute(null);
            settings.ToggleAboutFaqCommand.Execute(null);
            settings.ToggleAboutDonateCommand.Execute(null);
            Pump(400);
            Assert.True(settings.ShowAboutDonate);
            SaveFrame(window, "pc-settings-about-donate.png");

            fixture.Shell.OpenSyncCommand.Execute(null);
            Pump(300);
            Assert.Equal(
                DesktopSettingsCategory.Sync,
                fixture.Shell.DesktopSettings.Category);
            SaveFrame(window, "pc-settings-sync.png");

            fixture.Shell.DesktopSettings.CloseCommand.Execute(null);
            Pump(100);
            Assert.False(overlay.IsVisible);
            // Closing restores the editor's native surface.
            Assert.False(editor.SuppressNativeSurfaces);
            Assert.Contains(
                editor.GetVisualDescendants().OfType<NativeWebView>(),
                webView => IsEffectivelyVisible(webView));
            window.Close();
        }, CancellationToken.None).GetAwaiter().GetResult();
    }


    [HostedFact]
    public void ContentColumn_FixedWidth_AcrossPagesAndStates()
    {
        // Device feedback: pages sized themselves to the longest
        // text line, so toggling 记住解锁 (longer description)
        // widened and shifted the whole page. The content column
        // must stay pinned at 740 wide, same X, on every page and
        // in every state; only row height may change.
        Session.Dispatch(() =>
        {
            var fixture = DesktopShellFixture.Create(configureSession: session =>
            {
                session.HasEncryption = true;
                session.Password = "password123";
                session.RememberedSupported = true;
            });
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1280, Height = 820 };
            window.Show();
            Pump(300);
            fixture.Shell.OpenSettingsCommand.Execute(null);
            Pump(300);
            var overlay = view.GetVisualDescendants()
                .OfType<DesktopSettingsView>().Single();
            var column = overlay.GetVisualDescendants()
                .OfType<StackPanel>()
                .Single(panel => panel.Name == "SettingsContentColumn");
            var settings = fixture.Shell.DesktopSettings!;

            (double X, double Width) Measure(string label)
            {
                Pump(350);
                var origin = column.TranslatePoint(
                    new Avalonia.Point(0, 0), window);
                Assert.NotNull(origin);
                SaveFrame(window, $"pc-settings-width-{label}.png");
                return (origin!.Value.X, column.Bounds.Width);
            }

            var measurements = new List<(string, double, double)>();
            foreach (var category in new[]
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
                     })
            {
                settings.SelectCategoryCommand.Execute(category);
                var (x, width) = Measure(category.ToString().ToLowerInvariant());
                measurements.Add((category.ToString(), x, width));
            }

            // Book page: locked -> unlock panel -> unlocked ->
            // remember on (longer description) -> remember off.
            settings.SelectCategoryCommand.Execute(
                DesktopSettingsCategory.Book);
            var locked = Measure("book-locked");
            settings.ToggleUnlockPanelCommand.Execute(null);
            var panel = Measure("book-unlock-panel");
            settings.Book!.UnlockPassword = "password123";
            settings.Book.UnlockCommand.Execute(null);
            Pump(800);
            var unlocked = Measure("book-unlocked");
            settings.Book.RememberedUnlockEnabled = true;
            Pump(800);
            var rememberOn = Measure("book-remember-on");
            settings.Book.RememberedUnlockEnabled = false;
            Pump(500);
            var rememberOff = Measure("book-remember-off");
            measurements.Add(("BookLocked", locked.X, locked.Width));
            measurements.Add(("BookPanel", panel.X, panel.Width));
            measurements.Add(("BookUnlocked", unlocked.X, unlocked.Width));
            measurements.Add(("RememberOn", rememberOn.X, rememberOn.Width));
            measurements.Add(("RememberOff", rememberOff.X, rememberOff.Width));

            // About expansions (long panels) must not widen either.
            settings.SelectCategoryCommand.Execute(
                DesktopSettingsCategory.About);
            settings.ToggleAboutChangelogCommand.Execute(null);
            settings.ToggleAboutFaqCommand.Execute(null);
            settings.ToggleAboutPrivacyCommand.Execute(null);
            settings.ToggleAboutLicensesCommand.Execute(null);
            var aboutExpanded = Measure("about-expanded");
            measurements.Add(
                ("AboutExpanded", aboutExpanded.X, aboutExpanded.Width));

            foreach (var (label, x, width) in measurements)
            {
                Assert.True(
                    Math.Abs(width - 740) < 0.6,
                    $"{label}: column width {width}, expected 740");
                Assert.True(
                    Math.Abs(x - measurements[0].Item2) < 0.6,
                    $"{label}: column X {x}, expected {measurements[0].Item2}");
            }

            window.Close();
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static bool IsEffectivelyVisible(Avalonia.Visual visual) =>
        visual.GetSelfAndVisualAncestors().All(ancestor => ancestor.IsVisible);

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
