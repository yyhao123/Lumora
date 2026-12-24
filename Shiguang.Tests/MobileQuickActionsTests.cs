using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entries;

namespace Shiguang.Tests;

/// <summary>
/// Diary-home quick actions (mockup B + ①, user-confirmed
/// 2026-12-24): the pencil FAB's tap-to-expand is gone — 「记一笔」
/// (dark) over 「写日记」 (amber) are always visible on the diary
/// stream, 124x48, 10 apart, 16 from the right edge and 16 above
/// the tab bar, and nowhere else (favorites / search / profile and
/// the 目录 / 回顾 segments are browse surfaces). Each day group
/// ends with a labeled 「＋ 再记」 capsule (44dp) that backfills
/// another entry for that date; the editor then badges
/// 「X月X日 · 补记」 and the saved entry keeps that date.
/// </summary>
public sealed class MobileQuickActionsTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [Fact]
    public void QuickActions_OnlyOnDiaryStream()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;

        Assert.True(shell.IsDiaryTab);
        Assert.True(shell.Diary.IsStreamSegment);
        Assert.True(shell.ShowQuickActions);

        // 目录 / 回顾 segments: browse surfaces, no create pills.
        shell.Diary.DiarySegment = 1;
        Assert.False(shell.ShowQuickActions);
        shell.Diary.DiarySegment = 2;
        Assert.False(shell.ShowQuickActions);
        shell.Diary.DiarySegment = 0;
        Assert.True(shell.ShowQuickActions);

        // 收藏 / 搜索 / 我的 tabs: no pills either.
        shell.SelectedTab = 1;
        Assert.False(shell.ShowQuickActions);
        shell.SelectedTab = 2;
        Assert.False(shell.ShowQuickActions);
        shell.SelectedTab = 3;
        Assert.False(shell.ShowQuickActions);
        shell.SelectedTab = 0;
        Assert.True(shell.ShowQuickActions);

        // Never over the editor.
        shell.Editor.IsEditorOpen = true;
        Assert.False(shell.ShowQuickActions);
    }

    [Fact]
    public async Task AddAgainCapsule_BackfillsThatDate_WithBadge()
    {
        var fixture = MobileShellFixture.Create();
        var shell = fixture.Shell;
        var today = DateOnly.FromDateTime(DateTime.Now);
        var yesterday = today.AddDays(-1);
        Seed(fixture, today, "今天的一件");
        Seed(fixture, yesterday, "昨天的一件");
        await shell.Diary.RefreshDiaryAsync();
        var day = shell.Diary.DiaryMonths
            .SelectMany(month => month.Days)
            .Single(d => d.Date == yesterday);

        // 「＋ 再记」 on yesterday's group → template sheet → blank.
        await shell.Editor.AddEntryForDateCommand.ExecuteAsync(day);
        Assert.True(shell.Editor.IsTemplateSheetOpen);
        await shell.Editor.PickBlankTemplateCommand.ExecuteAsync(null);

        Assert.True(shell.Editor.IsEditorOpen);
        var created = fixture.DiaryRepository.Entries.Single();
        Assert.Equal(yesterday, created.DiaryDate);
        Assert.True(shell.Editor.ShowBackfillBadge);
        Assert.Contains("补记", shell.Editor.BackfillBadgeText);
        Assert.Contains($"{yesterday.Month}月{yesterday.Day}日",
            shell.Editor.BackfillBadgeText);

        // Leaving clears the badge; a fresh entry for today has none.
        shell.Editor.BackCommand.Execute(null);
        Assert.False(shell.Editor.ShowBackfillBadge);
        await shell.Editor.NewEntryCommand.ExecuteAsync(null);
        await shell.Editor.PickBlankTemplateCommand.ExecuteAsync(null);
        Assert.True(shell.Editor.IsEditorOpen);
        Assert.False(shell.Editor.ShowBackfillBadge);
        Assert.Equal(today,
            fixture.DiaryRepository.Entries
                .OrderByDescending(entry => entry.CreatedAt)
                .First().DiaryDate);
    }

    [HostedFact]
    public void DiaryHome_QuickActionsAndAddAgainCapsules_MatchMockupGeometry()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var today = DateOnly.FromDateTime(DateTime.Now);
            Seed(fixture, today, "阳台收拾好了");
            Seed(fixture, today, "晚饭");
            Seed(fixture, today.AddDays(-1), "散步");
            Seed(fixture, today.AddDays(-3), "周末计划");
            fixture.Shell.Diary.RefreshDiaryAsync().GetAwaiter().GetResult();

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 390, Height = 844 };
            window.Show();
            PumpDispatcher(400);

            // No pencil FAB anywhere; exactly two quick-action pills.
            Assert.DoesNotContain(
                view.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("fab"));
            var pills = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("quick-action")
                                 && button.IsVisible)
                .ToList();
            Assert.Equal(2, pills.Count);
            var secondary = pills.Single(
                button => button.Classes.Contains("secondary"));
            var primary = pills.Single(
                button => button.Classes.Contains("primary"));
            Assert.Contains("记一笔", ButtonText(secondary));
            Assert.Contains("写日记", ButtonText(primary));

            foreach (var pill in pills)
            {
                Assert.Equal(124, pill.Bounds.Width, precision: 0);
                Assert.Equal(48, pill.Bounds.Height, precision: 0);
                var origin = pill.TranslatePoint(new Point(0, 0), view)!.Value;
                // 16 from the right edge.
                Assert.Equal(390 - 16, origin.X + pill.Bounds.Width, precision: 0);
            }

            var secondaryOrigin =
                secondary.TranslatePoint(new Point(0, 0), view)!.Value;
            var primaryOrigin =
                primary.TranslatePoint(new Point(0, 0), view)!.Value;
            // 记一笔 above 写日记， 10 apart.
            Assert.True(secondaryOrigin.Y < primaryOrigin.Y);
            Assert.Equal(10,
                primaryOrigin.Y - (secondaryOrigin.Y + secondary.Bounds.Height),
                precision: 0);
            // 16 above the tab bar: the tab bar is the bottom strip,
            // so the primary pill's bottom sits one tab-bar height
            // plus 16 above the window bottom.
            var tabButton = view.GetVisualDescendants().OfType<Button>()
                .First(button => button.Classes.Contains("tab"));
            var tabOrigin = tabButton.TranslatePoint(new Point(0, 0), view)!.Value;
            // +1: the tab button sits below the tab bar's 1dp top
            // border, so 17 to the button = 16 to the bar itself.
            Assert.Equal(17,
                tabOrigin.Y - (primaryOrigin.Y + primary.Bounds.Height),
                precision: 0);

            // List bottom padding 138: last card can scroll clear.
            var list = view.FindControl<ListBox>("DiaryListBox")!;
            Assert.Equal(138, list.Padding.Bottom, precision: 0);

            // One 「＋ 再记」 capsule per day group, 44 tall, labeled.
            var capsules = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Classes.Contains("day-add")
                                 && button.IsVisible)
                .ToList();
            Assert.True(capsules.Count >= 2,
                $"expected per-day capsules, got {capsules.Count}");
            foreach (var capsule in capsules)
            {
                Assert.Equal(44, capsule.Bounds.Height, precision: 0);
                Assert.Contains("再记", ButtonText(capsule));
            }

            var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            if (!string.IsNullOrEmpty(shotDir))
            {
                Directory.CreateDirectory(shotDir);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(shotDir,
                    "mobile-diary-quickactions-390x844.png"));
            }

            // Backfill editor top: the badge replaces date+time.
            var yesterday = fixture.Shell.Diary.DiaryMonths
                .SelectMany(month => month.Days)
                .Single(day => day.Date == today.AddDays(-1));
            fixture.Shell.Editor.AddEntryForDateCommand
                .ExecuteAsync(yesterday).GetAwaiter().GetResult();
            fixture.Shell.Editor.PickBlankTemplateCommand
                .ExecuteAsync(null).GetAwaiter().GetResult();
            PumpDispatcher(400);
            Assert.True(fixture.Shell.Editor.ShowBackfillBadge);
            var badge = view.FindControl<Border>("EditorBackfillBadge")!;
            Assert.True(badge.IsVisible);
            Assert.Contains("补记", string.Join(" ",
                badge.GetVisualDescendants().OfType<TextBlock>()
                    .Select(block => block.Text ?? string.Empty)));
            var topDate = view.FindControl<TextBlock>("EditorTopDate")!;
            Assert.False(topDate.IsVisible);
            // Quick actions hide over the editor.
            Assert.DoesNotContain(
                view.GetVisualDescendants().OfType<Button>(),
                button => button.Classes.Contains("quick-action")
                          && button.IsEffectivelyVisible);

            if (!string.IsNullOrEmpty(shotDir))
            {
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(shotDir,
                    "mobile-editor-backfill-badge-390x844.png"));
            }

            window.Close();
        });
    }

    private static string ButtonText(Button button) => string.Join(
        " ",
        button.GetVisualDescendants().OfType<TextBlock>()
            .Select(block => block.Text ?? string.Empty));

    private static void Seed(
        MobileShellFixture fixture, DateOnly date, string title)
    {
        var existing = fixture.TimelineService.Days
            .FirstOrDefault(day => day.Date == date);
        var entry = new DiaryTimelineEntry(
            Guid.NewGuid(),
            title,
            title + " 的正文内容，用来撑起卡片高度，写得稍长一点更接近真机。",
            null,
            null,
            [],
            false,
            false,
            new DateTimeOffset(date, new TimeOnly(12, 8), TimeSpan.Zero));
        if (existing is null)
        {
            fixture.TimelineService.Days.Add(
                new DiaryTimelineDay(date, [entry]));
        }
        else
        {
            var index = fixture.TimelineService.Days.IndexOf(existing);
            fixture.TimelineService.Days[index] = existing with
            {
                Entries = [.. existing.Entries, entry],
            };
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
