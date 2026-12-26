using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Desktop writing-first (沈清和 A 方案): the week-strip projection,
/// the merged meta+format row's independent segment switches (the
/// mobile shell suppresses both — merging the desktop chrome must
/// not leak onto it), and the month flyout's open state.
/// </summary>
public sealed class DesktopWritingFirstTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private sealed class FakeCalendarService(DateOnly today, params DateOnly[] entryDates)
        : IDiaryCalendarService
    {
        public DateOnly CurrentDate => today;

        public Task<IReadOnlySet<DateOnly>> GetDatesWithEntriesAsync(
            int year, int month, IReadOnlyList<DiaryEntry>? snapshot = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<DateOnly>>(entryDates
                .Where(date => date.Year == year && date.Month == month)
                .ToHashSet());
    }

    [Fact]
    public async Task WeekDays_ProjectsSelectedWeek_SundayStart_WithMarkers()
    {
        // 2026-12-16 is a Wednesday; its week runs Sun 13 – Sat 19.
        var selected = new DateOnly(2026, 12, 16);
        var calendar = new CalendarPanelViewModel(new FakeCalendarService(
            selected, new DateOnly(2026, 12, 14), selected));

        await calendar.LoadAsync(selected);

        Assert.Equal(7, calendar.WeekDays.Count);
        Assert.Equal(new DateOnly(2026, 12, 13), calendar.WeekDays[0].Date);
        Assert.Equal(DayOfWeek.Sunday, calendar.WeekDays[0].Date.DayOfWeek);
        Assert.Equal(new DateOnly(2026, 12, 19), calendar.WeekDays[6].Date);
        Assert.Single(calendar.WeekDays, day => day.IsSelected);
        Assert.Equal(selected, calendar.WeekDays.Single(day => day.IsSelected).Date);
        Assert.True(calendar.WeekDays.Single(day => day.Date == new DateOnly(2026, 12, 14)).HasEntry);
        Assert.True(calendar.WeekDays.Single(day => day.Date == selected).HasEntry);
        Assert.False(calendar.WeekDays.Single(day => day.Date == new DateOnly(2026, 12, 15)).HasEntry);
    }

    [Fact]
    public async Task WeekDays_CrossMonthWeek_KeepsMarkersFromBothMonths()
    {
        // 2026-12-01 is a Tuesday; its week starts Sun 2026-11-29.
        var selected = new DateOnly(2026, 12, 1);
        var calendar = new CalendarPanelViewModel(new FakeCalendarService(
            selected, new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 3)));

        await calendar.LoadAsync(selected);

        Assert.Equal(new DateOnly(2026, 11, 29), calendar.WeekDays[0].Date);
        Assert.True(calendar.WeekDays.Single(day => day.Date == new DateOnly(2026, 11, 30)).HasEntry);
        Assert.True(calendar.WeekDays.Single(day => day.Date == new DateOnly(2026, 12, 3)).HasEntry);
        Assert.True(calendar.WeekDays[0].IsOutsideMonth);
    }

    [Fact]
    public async Task WeekDays_FollowsSelection_NotFlyoutMonthNavigation()
    {
        var selected = new DateOnly(2026, 12, 16);
        var calendar = new CalendarPanelViewModel(new FakeCalendarService(selected));
        await calendar.LoadAsync(selected);

        // Browsing another month in the flyout must not move the strip.
        var stripTitle = calendar.StripMonthTitle;
        await calendar.NextMonthCommand.ExecuteAsync(null);
        Assert.Equal(new DateOnly(2026, 12, 13), calendar.WeekDays[0].Date);
        Assert.Equal(selected, calendar.SelectedDate);
        // Strip title follows the selected date; flyout title moved.
        Assert.Equal(stripTitle, calendar.StripMonthTitle);
        Assert.NotEqual(calendar.MonthTitle, calendar.StripMonthTitle);

        // Week steppers move the selection (and the strip) by 7 days.
        await calendar.NextWeekCommand.ExecuteAsync(null);
        Assert.Equal(selected.AddDays(7), calendar.SelectedDate);
        Assert.Equal(new DateOnly(2026, 12, 20), calendar.WeekDays[0].Date);

        await calendar.PreviousWeekCommand.ExecuteAsync(null);
        Assert.Equal(selected, calendar.SelectedDate);
        Assert.Equal(new DateOnly(2026, 12, 13), calendar.WeekDays[0].Date);
    }

    [Fact]
    public void LayoutConstants_MatchApprovedScheme()
    {
        Assert.Equal(62, DesktopWritingLayout.RailWidth);
        Assert.Equal(320, DesktopWritingLayout.EntryListWidth);
        Assert.Equal(228, DesktopWritingLayout.DirectoryTreeWidth);
        Assert.Equal(308, DesktopWritingLayout.DirectoryInspectorWidth);
        Assert.Equal(720, DesktopWritingLayout.PaperMaxWidth);
        Assert.InRange(DesktopWritingLayout.PaperTitleFontSize, 24, 26);
    }

    [Fact]
    public async Task LayoutPreferences_RoundTrip_ThroughSettings()
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.DesktopSidebarVisible, false);
        await settings.SetAsync(SettingKeys.DesktopListMode, "Timeline");

        var fixture = DesktopShellFixture.Create(settingsService: settings);
        PumpUntil(
            () => fixture.Shell.IsTimelineMode && !fixture.Shell.IsSidebarVisible,
            "the stored layout to apply at startup");
        Assert.False(fixture.Shell.IsEntryListMode);
        Assert.False(fixture.Shell.IsArchiveMode);

        // Changes write back through the same keys.
        fixture.Shell.IsSidebarVisible = true;
        fixture.Shell.ShowArchiveModeCommand.Execute(null);
        PumpUntil(
            () => settings.GetAsync(SettingKeys.DesktopSidebarVisible, false).Result
                && settings.GetAsync(SettingKeys.DesktopListMode, string.Empty).Result == "Archive",
            "the changed layout to persist");

        // A fresh shell over the same store restores the new layout.
        var restored = DesktopShellFixture.Create(settingsService: settings);
        PumpUntil(
            () => restored.Shell.IsArchiveMode && restored.Shell.IsSidebarVisible,
            "the persisted layout to restore in a new shell");
    }

    [Fact]
    public async Task LayoutPreferences_UnknownMode_FallsBackToEntryList()
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.DesktopListMode, "Bogus");

        var fixture = DesktopShellFixture.Create(settingsService: settings);
        // Sidebar default true proves the load ran; mode fell back.
        PumpUntil(
            () => fixture.Shell.IsSidebarVisible && fixture.Shell.IsEntryListMode,
            "the unknown mode to fall back to the entry list");
        Assert.False(fixture.Shell.IsArchiveMode);
        Assert.False(fixture.Shell.IsTimelineMode);
    }

    [Fact]
    public void ListSurfaces_AreMutuallyExclusive_SearchThenArchive()
    {
        // Regression: searching, then clicking 归档 stacked the
        // archive tree over the search results (both surfaces share
        // one grid cell and both were visible). Exactly one Show*
        // flag may be true in every state.
        var fixture = DesktopShellFixture.Create();
        var shell = fixture.Shell;

        static int VisibleCount(MainViewModel shell) =>
            (shell.ShowEntryGroups ? 1 : 0)
            + (shell.ShowSearchResults ? 1 : 0)
            + (shell.ShowArchiveTree ? 1 : 0)
            + (shell.ShowTimelineDays ? 1 : 0);

        Assert.Equal(1, VisibleCount(shell));
        Assert.True(shell.ShowEntryGroups);

        // A search takes over the list surface.
        shell.SearchKeyword = "你好";
        shell.IsSearchActive = true;
        Assert.Equal(1, VisibleCount(shell));
        Assert.True(shell.ShowSearchResults);

        // Switching to archive hides the results instead of
        // overlapping them; the search itself is kept.
        shell.ShowArchiveModeCommand.Execute(null);
        Assert.Equal(1, VisibleCount(shell));
        Assert.True(shell.ShowArchiveTree);
        Assert.False(shell.ShowSearchResults);
        Assert.True(shell.IsSearchActive);

        shell.ShowTimelineModeCommand.Execute(null);
        Assert.Equal(1, VisibleCount(shell));
        Assert.True(shell.ShowTimelineDays);

        // Returning to the list brings the search results back.
        shell.ShowEntryListModeCommand.Execute(null);
        Assert.Equal(1, VisibleCount(shell));
        Assert.True(shell.ShowSearchResults);
        Assert.Equal("你好", shell.SearchKeyword);
    }

    [HostedFact]
    public void ListSurfaces_ViewShowsExactlyOne_SearchThenArchive()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1600, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            ScrollViewer Surface(string name) => view.GetVisualDescendants()
                .OfType<ScrollViewer>().Single(s => s.Name == name);
            int VisibleCount() => new[]
                {
                    "EntryGroupsScroll", "SearchResultsScroll",
                    "TimelineScroll", "ArchiveScroll"
                }
                .Count(name => Surface(name).IsVisible);

            fixture.Shell.SearchKeyword = "你好";
            fixture.Shell.IsSearchActive = true;
            PumpDispatcher(100);
            Assert.Equal(1, VisibleCount());
            Assert.True(Surface("SearchResultsScroll").IsVisible);

            fixture.Shell.ShowArchiveModeCommand.Execute(null);
            PumpDispatcher(100);
            Assert.Equal(1, VisibleCount());
            Assert.True(Surface("ArchiveScroll").IsVisible);
            Assert.False(Surface("SearchResultsScroll").IsVisible);

            window.Close();
        });
    }

    [Fact]
    public void CalendarDay_TodayHidesMarkerAndSelectionRing()
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var todayCell = new CalendarDayViewModel(today, isInCurrentMonth: true)
        {
            HasEntry = true,
            IsSelected = true
        };
        Assert.True(todayCell.IsToday);
        Assert.Equal(0, todayCell.MarkerOpacity);
        Assert.False(todayCell.ShowSelectionRing);

        var otherCell = new CalendarDayViewModel(today.AddDays(1), isInCurrentMonth: true)
        {
            HasEntry = true,
            IsSelected = true
        };
        Assert.Equal(1, otherCell.MarkerOpacity);
        Assert.True(otherCell.ShowSelectionRing);
    }

    [Fact]
    public void VditorDesktopChrome_ScriptAndPageContract()
    {
        Assert.Equal(
            "window.shiguangVditor.setDesktopChrome(true);",
            VditorScript.SetDesktopChrome(true));
        Assert.Equal(
            "window.shiguangVditor.setDesktopChrome(false);",
            VditorScript.SetDesktopChrome(false));
        Assert.Contains("setDesktopChrome", VditorShell.LoadInitScript());
        var page = VditorShell.LoadPageHtml();
        Assert.Contains("--sg-vd-inset: 18px", page);
        Assert.Contains(":root.sg-desktop", page);
        Assert.Contains("--sg-vd-inset: 24px", page);
        Assert.Contains("border-bottom-color: transparent", page);
    }

    [HostedFact]
    public void MergedRow_FitsOneLineInside720_AndPaperCentres()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var editor = new DiaryEditorView
            {
                DataContext = fixture.Shell.DiaryEditor,
                UseNativeMarkdownSurface = true
            };
            var window = new Window { Content = editor, Width = 1400, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var row = editor.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "MetaFormatBar");
            var meta = editor.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "MetaBar");
            var format = editor.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "FormatBar");

            // One line inside the 720 column: both segments share a
            // Y, and the row (line + hairline) stays one line tall.
            Assert.Equal(DesktopWritingLayout.PaperMaxWidth, row.Bounds.Width);
            Assert.True(row.Bounds.Height <= 44,
                $"merged row wrapped: height {row.Bounds.Height}");
            var metaY = meta.TranslatePoint(new Avalonia.Point(0, 0), editor)!.Value.Y;
            var formatY = format.TranslatePoint(new Avalonia.Point(0, 0), editor)!.Value.Y;
            Assert.Equal(metaY, formatY, precision: 1);

            // Header shares the same 720 axis; paper centres at 720.
            var header = editor.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "HeaderBar");
            Assert.Equal(DesktopWritingLayout.PaperMaxWidth, header.Bounds.Width);
            var paper = editor.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "PaperCard");
            Assert.Equal(DesktopWritingLayout.PaperMaxWidth, paper.Bounds.Width);
            var paperX = paper.TranslatePoint(new Avalonia.Point(0, 0), editor)!.Value.X;
            Assert.Equal((editor.Bounds.Width - DesktopWritingLayout.PaperMaxWidth) / 2,
                paperX, precision: 1);
            var rowX = row.TranslatePoint(new Avalonia.Point(0, 0), editor)!.Value.X;
            Assert.Equal(paperX, rowX, precision: 1);

            window.Close();
        });
    }

    [HostedFact]
    public void MergedRow_SegmentsKeepIndependentSwitches()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var editor = new DiaryEditorView
            {
                DataContext = fixture.Shell.DiaryEditor,
                UseNativeMarkdownSurface = true
            };
            var window = new Window { Content = editor, Width = 1200, Height = 800 };
            window.Show();
            PumpDispatcher(200);

            var meta = editor.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "MetaBar");
            var format = editor.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "FormatBar");
            var row = editor.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "MetaFormatBar");

            // Desktop default: both segments share the one row.
            Assert.True(meta.IsVisible);
            Assert.True(format.IsVisible);
            Assert.True(row.IsVisible);
            Assert.Equal(DesktopWritingLayout.PaperMaxWidth, row.MaxWidth);

            // Each switch still works alone (mobile sets both false).
            editor.ShowMetaBar = false;
            PumpDispatcher(50);
            Assert.False(meta.IsVisible);
            Assert.True(format.IsVisible);
            Assert.True(row.IsVisible);

            editor.ShowFormatBar = false;
            PumpDispatcher(50);
            Assert.False(format.IsVisible);
            Assert.False(row.IsVisible);

            editor.ShowMetaBar = true;
            PumpDispatcher(50);
            Assert.True(meta.IsVisible);
            Assert.False(format.IsVisible);
            Assert.True(row.IsVisible);

            window.Close();
        });
    }

    [HostedFact]
    public void MonthFlyout_OpenStateFollowsViewModelFlag()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1600, Height = 900 };
            window.Show();
            PumpDispatcher(300);

            var toggle = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "CalendarToggle");
            var flyout = Assert.IsType<Flyout>(toggle.Flyout);
            Assert.False(flyout.IsOpen);

            // The Calendar nav destination raises the flag; the
            // flyout follows through the two-way IsOpen binding.
            fixture.Shell.IsCalendarExpanded = true;
            PumpDispatcher(200);
            Assert.True(flyout.IsOpen);

            flyout.Hide();
            PumpDispatcher(100);
            Assert.False(fixture.Shell.IsCalendarExpanded);

            // Picking a day closes the flyout (review must-fix 6).
            fixture.Shell.IsCalendarExpanded = true;
            PumpDispatcher(200);
            Assert.True(flyout.IsOpen);
            var day = fixture.Shell.Calendar.Days.First(cell => !cell.IsSelected);
            fixture.Shell.Calendar.SelectDateCommand.Execute(day);
            PumpDispatcher(200);
            Assert.False(fixture.Shell.IsCalendarExpanded);
            Assert.False(flyout.IsOpen);

            window.Close();
        });
    }

    [HostedFact]
    public void IconRail_GlyphOnlyNav_AndCategoryFlyoutEditing()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create(configureCategories: repo =>
                repo.Categories.Add(new DiaryCategory { Name = "生活" }));
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1600, Height = 900 };
            window.Show();
            PumpDispatcher(300);
            PumpUntil(
                () => fixture.Shell.Categories.Items.Any(item => item.Name == "生活"),
                "the seeded category to load");

            var rail = view.GetVisualDescendants().OfType<Border>()
                .Single(pane => pane.Name == "NavigationPane");
            Assert.Equal(DesktopWritingLayout.RailWidth, rail.Bounds.Width);

            // CTA is the amber icon button carrying write-today.
            var cta = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "WriteTodayCta");
            Assert.Same(fixture.Shell.WriteTodaysDiaryCommand, cta.Command);

            // Diary navigation is labelled chips in the list header.
            var navButtons = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("diary-chip")
                    && button.Command == fixture.Shell.OpenNavigationCommand)
                .ToList();
            Assert.Equal(fixture.Shell.NavigationItems.Count, navButtons.Count);
            Assert.All(navButtons, button =>
                Assert.False(string.IsNullOrWhiteSpace(button.Content as string)));

            // Categories open in a flyout; the editor toggles inside
            // it and takes focus; add / rename / delete run there.
            var categoriesButton = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "CategoriesRailButton");
            var flyout = Assert.IsType<Flyout>(categoriesButton.Flyout);
            Click(window, categoriesButton);
            PumpDispatcher(200);
            Assert.True(flyout.IsOpen);

            var editor = window.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "CategoryEditor");
            Assert.False(editor.IsVisible);
            var addToggle = window.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "CategoryAddToggle");
            Click(window, addToggle);
            PumpDispatcher(100);
            Assert.True(editor.IsVisible);
            var nameBox = window.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "CategoryNameBox");
            Assert.True(nameBox.IsFocused);

            nameBox.Text = "工作";
            PumpDispatcher(50);
            fixture.Shell.Categories.AddCommand.Execute(null);
            PumpUntil(
                () => fixture.Shell.Categories.Items.Any(item => item.Name == "工作"),
                "the added category to appear in the flyout list");
            Assert.True(flyout.IsOpen);

            var work = fixture.Shell.Categories.Items.Single(item => item.Name == "工作");
            fixture.Shell.Categories.SelectCommand.Execute(work);
            fixture.Shell.Categories.EditName = "工作日记";
            fixture.Shell.Categories.RenameCommand.Execute(null);
            PumpUntil(
                () => fixture.Shell.Categories.Items.Any(item => item.Name == "工作日记"),
                "the renamed category to appear");

            var renamed = fixture.Shell.Categories.Items.Single(item => item.Name == "工作日记");
            fixture.Shell.Categories.SelectCommand.Execute(renamed);
            fixture.Shell.Categories.DeleteCommand.Execute(null);
            PumpUntil(
                () => fixture.Shell.Categories.Items.All(item => item.Name != "工作日记"),
                "the deleted category to leave the list");
            flyout.Hide();
            PumpDispatcher(100);

            // Tags and statistics are diary-header flyout chips too.
            foreach (var name in new[] { "TagsRailButton", "StatisticsRailButton" })
            {
                var button = view.GetVisualDescendants().OfType<Button>()
                    .Single(candidate => candidate.Name == name);
                Assert.IsType<Flyout>(button.Flyout);
            }

            window.Close();
        });
    }

    private static void Click(Window window, Button button)
    {
        var center = button.TranslatePoint(
            new Avalonia.Rect(button.Bounds.Size).Center, window)!.Value;
        window.MouseDown(center, Avalonia.Input.MouseButton.Left);
        window.MouseUp(center, Avalonia.Input.MouseButton.Left);
        PumpDispatcher(100);
    }

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            // Hosted scenarios run on the UI thread and must pump;
            // plain facts wait on threadpool work — pumping a
            // dispatcher this thread does not own can block the
            // whole serial suite.
            if (Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.RunJobs();
            }

            Thread.Sleep(5);
        }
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
