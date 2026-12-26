using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// View-level probes for the mobile theme entry (user report, S23
/// Ultra, app v1.0.1): package F shipped the theme service and a
/// selector on the DESKTOP settings view, but the mobile settings
/// page is a hand-duplicated block inside the mobile shell that
/// never received the selector, and the profile tab's 外观 page —
/// the entry the user actually uses — was still the pre-F
/// placeholder ("only dark exists; light and follow-system are
/// coming later"). The F suite only ever asserted the pure service
/// logic, so the missing UI sailed through.
///
/// These scenarios instantiate the REAL <see cref="MobileMainView"/>
/// on the production object graph (MobileShellFixture now wires an
/// AppThemeService into the shell's SettingsViewModel exactly as
/// production DI does) and drive the actual controls: the 外观
/// page's option list and the settings page's theme combo box.
/// </summary>
public sealed class MobileThemeEntryTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void AppearancePage_ListsAllFourOptions_SelectionAppliesAndPersists()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture);

            GoToProfileTab(fixture, view);
            fixture.Shell.Profile.OpenAppearanceCommand.Execute(null);
            PumpDispatcher(200);
            Assert.True(fixture.Shell.Profile.IsAppearancePage);

            var list = FindThemeList(view);
            var options = list.ItemsSource as IReadOnlyList<ThemeOption>;
            Assert.NotNull(options);
            Assert.Equal(
                [AppThemeChoice.System, AppThemeChoice.Light, AppThemeChoice.Dark, AppThemeChoice.EyeCare, AppThemeChoice.Navy],
                options.Select(option => option.Choice).ToArray());

            // Default selection is the shipped dark theme.
            var selected = list.SelectedItem as ThemeOption;
            Assert.NotNull(selected);
            Assert.Equal(AppThemeChoice.Dark, selected.Choice);
            Assert.Equal(AppThemeChoice.Dark, fixture.ThemeService.Choice);

            // Pick light: the service value, the persisted setting and
            // the profile home row's live value must all follow.
            list.SelectedItem = options.First(option => option.Choice == AppThemeChoice.Light);
            PumpDispatcher(300);

            Assert.Equal(AppThemeChoice.Light, fixture.ThemeService.Choice);
            Assert.Equal(
                "Light",
                fixture.SettingsService.GetAsync(SettingKeys.AppTheme, "").GetAwaiter().GetResult());
            var lightLabel = options.First(option => option.Choice == AppThemeChoice.Light).Display;
            var homeRow = FindHomeAppearanceRow(view, fixture);
            Assert.Contains(
                homeRow.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Text == lightLabel);

            // And eye-care, for the full matrix through the real list.
            list.SelectedItem = options.First(option => option.Choice == AppThemeChoice.EyeCare);
            PumpDispatcher(300);
            Assert.Equal(AppThemeChoice.EyeCare, fixture.ThemeService.Choice);
            Assert.Equal(
                "EyeCare",
                fixture.SettingsService.GetAsync(SettingKeys.AppTheme, "").GetAwaiter().GetResult());

            window.Close();
        });
    }

    [HostedFact]
    public void SettingsPage_HasThemeSegments_SystemDarkLight()
    {
        // Mockup v2 (2026-12-21): the settings page theme control is
        // a three-segment 跟随系统/深色/浅色 switch; eye-care remains
        // selectable on the profile 外观 page (test above).
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture);

            GoToProfileTab(fixture, view);
            fixture.Shell.Profile.OpenSettingsCommand.Execute(null);
            PumpDispatcher(200);
            Assert.True(fixture.Shell.Profile.IsSettingsPage);

            var segments = fixture.Settings.ThemeSegments;
            Assert.Equal(
                [AppThemeChoice.System, AppThemeChoice.Dark, AppThemeChoice.Navy, AppThemeChoice.Light],
                segments.Select(segment => segment.Choice).ToArray());

            fixture.Settings.SelectThemeCommand.Execute(AppThemeChoice.Light);
            PumpDispatcher(300);
            Assert.Equal(AppThemeChoice.Light, fixture.ThemeService.Choice);
            Assert.True(fixture.Settings.ThemeSegments
                .Single(segment => segment.Choice == AppThemeChoice.Light).IsSelected);

            window.Close();
        });
    }

    /// <summary>
    /// The same round's audit of package D/F's other claimed mobile
    /// entries, asserted against the real view tree (both were in
    /// fact present — the mode chip in the editor's meta chip row,
    /// the reading row on the entry-info page — unlike the theme
    /// selector, which existed only on the desktop view).
    /// </summary>
    [HostedFact]
    public void EditorModeChip_And_ReadingRow_ExistOnRealViews()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture);

            // The editor page (and with it the meta chip row) only
            // materializes once an entry is open in the editor.
            _ = fixture.Shell.Editor.CreateEntryForDateAsync(DateOnly.FromDateTime(DateTime.Today));
            PumpDispatcher(800);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);

            var modeChip = view.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => ReferenceEquals(button.Command, fixture.Shell.Editor.SwitchEditorModeCommand));
            Assert.NotNull(modeChip);

            // The entry-info page materializes when opened (here from
            // the editor's info action, the production path).
            fixture.Shell.OpenEntryInfoFromEditorCommand.Execute(null);
            PumpDispatcher(800);
            Assert.True(fixture.Shell.IsEntryInfoOpen);

            var readingRow = view.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => ReferenceEquals(button.Command, fixture.Shell.EntryInfo.OpenReadingCommand));
            Assert.NotNull(readingRow);

            window.Close();
        });
    }

    /// <summary>
    /// The headless host only materializes a shell page's content
    /// once the page becomes the active one, so probes navigate the
    /// same way a user does before searching the tree.
    /// </summary>
    private static void GoToProfileTab(MobileShellFixture fixture, MobileMainView view)
    {
        fixture.Shell.SelectedTab = 3; // ProfileTabIndex
        PumpDispatcher(300);
        Assert.True(fixture.Shell.IsProfileTab);
    }

    private static (MobileMainView View, Window Window) ShowShell(MobileShellFixture fixture)
    {
        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        PumpDispatcher(200);
        return (view, window);
    }

    private static ListBox FindThemeList(Visual view)
    {
        var list = view.GetVisualDescendants().OfType<ListBox>()
            .SingleOrDefault(box => box.ItemsSource is IReadOnlyList<ThemeOption>);
        Assert.NotNull(list);
        return list;
    }

    private static Button FindHomeAppearanceRow(Visual view, MobileShellFixture fixture)
    {
        var row = view.GetVisualDescendants().OfType<Button>()
            .SingleOrDefault(button => ReferenceEquals(button.Command, fixture.Shell.Profile.OpenAppearanceCommand));
        Assert.NotNull(row);
        return row;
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
