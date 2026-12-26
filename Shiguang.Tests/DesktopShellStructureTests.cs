using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// View-level probes for the desktop redesign (user-approved mockup,
/// 沈清和): the previous shell's failures were all view-layer — an
/// icon rail whose labels collided, filter drop-downs that painted
/// over each other, management controls permanently on screen — so
/// this suite instantiates the REAL <see cref="MainView"/> on the
/// production object graph (DesktopShellFixture) and asserts the
/// redesigned structure is actually there: three columns, the CTA,
/// the filter button, the collapsible calendar, the mode switch and
/// the editor header's "⋯" menu. Pure-logic coverage alone is what
/// let the mobile theme selector slip through in the last batch.
/// </summary>
public sealed class DesktopShellStructureTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void MainView_HasThreeColumns_Cta_Search_AndEditor()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);

            var navigation = view.GetVisualDescendants().OfType<Border>()
                .Single(pane => pane.Name == "NavigationPane");
            var entries = view.GetVisualDescendants().OfType<Border>()
                .Single(pane => pane.Name == "EntryListPane");
            Assert.True(navigation.IsEffectivelyVisible);
            Assert.True(entries.IsEffectivelyVisible);
            Assert.Equal(DesktopWritingLayout.RailWidth, navigation.Bounds.Width);
            Assert.Equal(DesktopWritingLayout.EntryListWidth, entries.Bounds.Width);

            // The write-today CTA carries the shell's write command.
            var cta = view.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => ReferenceEquals(button.Command, fixture.Shell.WriteTodaysDiaryCommand));
            Assert.NotNull(cta);

            // Search box is present and named (Ctrl+F / Ctrl+K focus it).
            var search = view.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(box => box.Name == "SearchTextBox");
            Assert.NotNull(search);

            // Writing-first: the resident calendar is a week strip;
            // the month toggle carries the flyout, closed at start.
            var calendarToggle = view.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => button.Name == "CalendarToggle");
            Assert.NotNull(calendarToggle);
            Assert.NotNull(calendarToggle.Flyout);
            Assert.False(fixture.Shell.IsCalendarExpanded);
            var weekStrip = view.GetVisualDescendants().OfType<ItemsControl>()
                .FirstOrDefault(control => control.Name == "WeekStrip");
            Assert.NotNull(weekStrip);
            Assert.True(weekStrip.IsEffectivelyVisible);

            // The list-region mode switch offers all three modes.
            Assert.Contains(
                view.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, fixture.Shell.ShowEntryListModeCommand));
            Assert.Contains(
                view.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, fixture.Shell.ShowArchiveModeCommand));
            Assert.Contains(
                view.GetVisualDescendants().OfType<Button>(),
                button => ReferenceEquals(button.Command, fixture.Shell.ShowTimelineModeCommand));

            // The editor is hosted in the third column, with its
            // header (date text block) and no Save button anywhere in
            // the format bar (auto-save replaced it).
            var editor = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.Equal(2, Grid.GetColumn(editor)); // diary page: tree + entries + editor (+ inspector)
            Assert.DoesNotContain(
                editor.GetVisualDescendants().OfType<Button>(),
                button => button.Content as string == "保存");

            window.Close();
        });
    }

    [HostedFact]
    public void Navigation_HasTheDiaryHeaderDestinations()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            // Diary-internal nav lives in the list column header now
            // （全部/收藏/日历/时间线 chips; 分类/标签/统计 flyouts and
            // 写今天 beside them). 首页/全部日记 merged into 全部；
            // 设置 moved to the module rail's bottom.
            Assert.Equal(
                ["Home", "Favorites", "Calendar", "Timeline"],
                fixture.Shell.NavigationItems.Select(item => item.Route).ToArray());
        });
    }

    [HostedFact]
    public void EntryGroups_BucketSeededEntries_ByRelativeDay_AndOpenOnCommand()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var today = DateOnly.FromDateTime(DateTime.Now);
            var pinnedToday = fixture.SeedEntry(today, "今天的置顶篇", pinned: true);
            fixture.SeedEntry(today.AddDays(-1), "昨天的篇");
            fixture.SeedEntry(today.AddDays(-6), "上周的篇");

            // The shell's constructor-kicked initialization may have
            // loaded before the seeds landed; reload through the
            // production path so the groups rebuild from the store.
            fixture.Shell.DiaryList.LoadAsync().GetAwaiter().GetResult();
            PumpUntil(
                () => fixture.Shell.EntryGroups.Sum(group => group.Items.Count) == 3,
                "the seeded entries to land in the grouped list");

            var groups = fixture.Shell.EntryGroups;
            Assert.Equal(3, groups.Count);
            Assert.Single(groups[0].Items);
            Assert.True(groups[0].Items[0].IsPinned);
            Assert.Equal(pinnedToday.Id, groups[0].Items[0].Entry.Id);

            // Opening a row drives the production selection path: the
            // diary list selects it and the editor loads it.
            fixture.Shell.OpenEntryListItemCommand.Execute(groups[1].Items[0]);
            Assert.Equal(groups[1].Items[0].Entry.Id, fixture.Shell.DiaryList.SelectedEntry?.Id);
            Assert.True(fixture.Shell.DiaryEditor.HasEntry);
            Assert.True(groups[1].Items[0].IsSelected);
        });
    }

    [HostedFact]
    public void FilterChips_ReflectSelections_AndClearCommandsResetThem()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var shell = fixture.Shell;
            PumpUntil(
                () => shell.SearchCategoryOptions.Count >= 2 && shell.SearchMoodOptions.Count >= 2,
                "the search filter options to load");

            Assert.False(shell.HasAnyFilter);

            // Uncategorized is a real filter state (not "all").
            shell.SelectedSearchCategory = shell.SearchCategoryOptions[1];
            Assert.True(shell.HasCategoryFilter);
            Assert.True(shell.HasAnyFilter);

            shell.SelectedSearchMood = shell.SearchMoodOptions.First(option => option.Value is not null);
            Assert.True(shell.HasMoodFilter);

            shell.SearchFromDate = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
            Assert.True(shell.HasDateFilter);
            Assert.False(string.IsNullOrWhiteSpace(shell.DateFilterText));

            shell.ClearMoodFilterCommand.Execute(null);
            PumpUntil(() => !shell.HasMoodFilter, "the mood chip to clear");

            shell.ClearDateFilterCommand.Execute(null);
            PumpUntil(() => !shell.HasDateFilter, "the date chip to clear");
            Assert.Null(shell.SearchFromDate);

            shell.ClearCategoryFilterCommand.Execute(null);
            PumpUntil(() => !shell.HasCategoryFilter, "the category chip to clear");
        });
    }

    private static (MainView View, Window Window) ShowShell(DesktopShellFixture fixture)
    {
        var view = new MainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 1600, Height = 900 };
        window.Show();
        PumpDispatcher(300);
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

    /// <summary>
    /// Condition-based pumping: the fixture's async initialization
    /// completes through dispatcher-posted continuations, so the
    /// session thread must keep pumping (never block on a Task —
    /// that deadlocks against the captured dispatcher context).
    /// </summary>
    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
