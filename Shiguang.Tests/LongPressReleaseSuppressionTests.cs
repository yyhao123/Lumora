using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entries;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// The application builder for these scenarios: the REAL
/// production <see cref="Shiguang.App.App"/> (its own App.axaml,
/// theme and app-global styles), not a hand-assembled shell —
/// the defect lives in the production wiring, so the replay must
/// run on it. (Same construction as the card-press probe's
/// builder on its own branch, under a branch-local name.)
/// </summary>
public static class LongPressShellAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Shiguang.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// Device defect (user report, S23 Ultra): long-press a diary card,
/// the action menu pops up, and when the finger LIFTS the app goes
/// straight into the entry anyway — the release click that the
/// long-press was supposed to swallow still opens the editor.
///
/// The suppression contract on paper: the shell's 550 ms timer tick
/// calls CardActions.SuppressNextCardOpen(entryId) and then opens
/// the sheet; the card button's Click runs
/// Editor.OpenCardCommand, whose handler consumes the suppression
/// and returns. These hosted scenarios replay the device sequence
/// through the real input pipeline on the production shell —
/// touch press, hold past the real timer, release — and pin where
/// it actually lands.
///
/// HARNESS NOTES (both proven by throwaway probes in this round,
/// the same findings as B4 fix round 2): (1) an async scenario
/// handed to HeadlessUnitTestSession.Dispatch is ABANDONED at its
/// first incomplete await in this runner — the tail, assertions
/// included, never executes and the test reports green; these
/// scenarios are therefore written SYNCHRONOUSLY, the body runs
/// to completion on the session thread and assertion failures
/// fault the dispatched task. (2) A DispatcherTimer never ticks
/// under RunJobs pumping in this host (the two long-press
/// scenarios' first cut waited the full timeout for a menu that
/// never opened), so "the 550 ms have elapsed" is the one step
/// simulated — by invoking the timer's own tick handler, exactly
/// what the real timer calls. Everything else is the real
/// pipeline: the touch press arms the real candidate through the
/// shell's tunnel observation, the tick sets the real suppression
/// and opens the real sheet, the touch release produces the real
/// button click, and the open path consumes (or fails to
/// consume) the suppression. On device the timer's firing is not
/// in doubt — the user watches the menu open; what breaks is
/// what happens after it.
/// </summary>
public sealed class LongPressReleaseSuppressionTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    /// <summary>
    /// The defect sequence with an immediate lift: press-and-hold
    /// a diary card until the menu is open, then lift the finger.
    /// The menu must stay open and the editor must NOT open.
    /// </summary>
    [HostedFact]
    public void DiaryCard_LongPressThenRelease_MenuStaysOpen_EntryDoesNotOpen()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var entryId = SeedOpenableEntry(fixture, "长按松手复现");

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            Populate(fixture, view);

            var card = FindCard(view)!;
            var point = CenterInWindow(card, window);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            PumpDispatcher(150);

            // "The 550 ms have elapsed": the tick handler itself,
            // invoked directly (see the harness notes). The press
            // armed the real candidate through the shell's tunnel
            // observation above.
            FireLongPressTick(view);
            PumpDispatcher(150);
            Assert.True(
                fixture.Shell.CardActions.IsCardSheetOpen,
                "the long-press menu should open while the finger is still down");
            Assert.False(
                fixture.Shell.Editor.IsEditorOpen,
                "precondition: the entry must not open before the finger lifts");

            window.TouchEnd(touch, point, RawInputModifiers.None);
            PumpDispatcher(600);

            Assert.True(
                fixture.Shell.CardActions.IsCardSheetOpen,
                "the menu must stay open after the finger lifts");
            Assert.False(
                fixture.Shell.Editor.IsEditorOpen,
                "the release click must be swallowed by the long-press suppression, not open the entry");
            Assert.False(
                fixture.Shell.CardActions.TryConsumeSuppression(entryId),
                "the suppression should have been consumed by the release click itself");
            window.Close();
        });
    }

    /// <summary>
    /// The device sequence with the user's real pause in it: the
    /// menu pops at 550 ms, the user LOOKS at it (finger still
    /// down — reading six menu rows takes a moment), and only then
    /// lifts. The suppression exists for exactly this release,
    /// whenever it comes; the shipped mechanism armed it with a
    /// one-second wall-clock window counted from the tick, so a
    /// lift more than a second after the menu appeared found it
    /// expired and opened the entry. This scenario is that lift.
    /// </summary>
    [HostedFact]
    public void DiaryCard_LongPressMenuPauseThenRelease_MenuStaysOpen_EntryDoesNotOpen()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            SeedOpenableEntry(fixture, "长按停顿松手复现");

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            Populate(fixture, view);

            var card = FindCard(view)!;
            var point = CenterInWindow(card, window);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            PumpDispatcher(150);

            FireLongPressTick(view);
            PumpDispatcher(150);
            Assert.True(
                fixture.Shell.CardActions.IsCardSheetOpen,
                "the long-press menu should open while the finger is still down");

            // The pause: finger stays down well past one second
            // after the menu appeared, then lifts. Real wall-clock
            // time passes during the pump — the suppression's
            // one-second window is wall-clock based, so it lapses
            // here exactly as it does on the device.
            PumpDispatcher(1600);
            Assert.True(fixture.Shell.CardActions.IsCardSheetOpen);
            window.TouchEnd(touch, point, RawInputModifiers.None);
            PumpDispatcher(600);

            Assert.True(
                fixture.Shell.CardActions.IsCardSheetOpen,
                "the menu must stay open after a delayed lift");
            Assert.False(
                fixture.Shell.Editor.IsEditorOpen,
                "a lift after reading the menu must still be swallowed, not open the entry");
            window.Close();
        });
    }

    /// <summary>
    /// The excerpt card runs the same contract through its own
    /// menu and its own suppression (SuppressNextOpen): long-press,
    /// pause over the open menu, lift — the detail page must NOT
    /// open over the menu. Before the fix this failed exactly like
    /// the diary card (same one-second TTL, counted from the tick).
    /// </summary>
    [HostedFact]
    public void ExcerptCard_LongPressMenuPauseThenRelease_MenuStaysOpen_DetailDoesNotOpen()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            fixture.ReaderRepository.Excerpts.Add(new ReaderExcerptRecord
            {
                Id = Guid.NewGuid(),
                BookId = Guid.NewGuid(),
                ChapterIndex = 0,
                StartOffset = 0,
                EndOffset = 6,
                ChapterTitle = "第一章",
                BookTitle = "某书",
                Text = "被长按的引文",
                PipelineVersion = TextPipeline.CurrentVersion,
                CreatedAt = DateTimeOffset.Now,
            });

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            PumpDispatcher(300);
            _ = fixture.Shell.Diary.RefreshDiaryAsync();
            Assert.True(
                WaitFor(() => FindExcerptCard(view) is not null, 10_000),
                "the diary stream should populate with the excerpt card");
            PumpDispatcher(300);

            var card = FindExcerptCard(view)!;
            var point = CenterInWindow(card, window);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            PumpDispatcher(150);

            FireLongPressTick(view);
            PumpDispatcher(150);
            Assert.True(
                fixture.Shell.Diary.ExcerptActions.IsSheetOpen,
                "the excerpt menu should open while the finger is still down");

            PumpDispatcher(1600);
            window.TouchEnd(touch, point, RawInputModifiers.None);
            PumpDispatcher(600);

            Assert.True(
                fixture.Shell.Diary.ExcerptActions.IsSheetOpen,
                "the excerpt menu must stay open after a delayed lift");
            Assert.False(
                fixture.Shell.IsExcerptDetailOpen,
                "a lift after reading the excerpt menu must still be swallowed, not open the detail page");
            window.Close();
        });
    }

    /// <summary>
    /// Trigger-timing defect, drag quadrant (user report: "if the
    /// finger drags during the press, the menu must not pop, even
    /// if it then rests long enough"): the finger rubs ±6 DIPs on
    /// the card — net displacement never exceeds 6, far inside the
    /// old shell rule (12 DIP net per axis), so the old wiring let
    /// this press live to the tick — then returns to the exact
    /// press point and rests. The candidacy must be dead from the
    /// accumulated path, and dead finally: resting at the press
    /// point afterwards must not revive it.
    /// </summary>
    [HostedFact]
    public void DiaryCard_DragThenRest_MenuDoesNotOpen_AndDoesNotRevive()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            SeedOpenableEntry(fixture, "拖动后停住");

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            Populate(fixture, view);

            var card = FindCard(view)!;
            var point = CenterInWindow(card, window);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            PumpDispatcher(120);

            // The rub: three strokes spend 6 + 12 + 12 = 30 DIPs of
            // path (limit 24) while the net never leaves 6.
            window.TouchMove(touch, point + new Vector(6, 0));
            PumpDispatcher(60);
            window.TouchMove(touch, point + new Vector(-6, 0));
            PumpDispatcher(60);
            window.TouchMove(touch, point + new Vector(6, 0));
            PumpDispatcher(60);

            // Back to the exact press point and rest there — a dead
            // candidacy must not revive within this press.
            window.TouchMove(touch, point);
            PumpDispatcher(700);
            FireLongPressTick(view);
            PumpDispatcher(200);
            Assert.False(
                fixture.Shell.CardActions.IsCardSheetOpen,
                "a press that dragged must never open the menu, however long it rests afterwards");

            window.TouchEnd(touch, point, RawInputModifiers.None);
            PumpDispatcher(300);
            Assert.False(fixture.Shell.CardActions.IsCardSheetOpen);
            window.Close();
        });
    }

    /// <summary>
    /// Trigger-timing defect, scroll quadrant: the press lands on
    /// a list that is still moving (here the offset is stepped
    /// under a perfectly still finger — the same ScrollChanged
    /// signal inertia produces on device). Any actual offset
    /// change kills the candidacy, so the tick afterwards opens
    /// nothing. The old wiring had no scroll hookup at all and let
    /// this press fire.
    /// </summary>
    [HostedFact]
    public void DiaryCard_ListScrollsUnderStillPress_MenuDoesNotOpen()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            for (var i = 0; i < 10; i++)
            {
                SeedOpenableEntry(fixture, $"滚动中的日记{i}", daysAgo: i);
            }

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            Populate(fixture, view);

            var listBox = view.FindControl<ListBox>("DiaryListBox")!;
            var scroller = listBox.GetVisualDescendants().OfType<ScrollViewer>().First();
            Assert.True(
                scroller.Extent.Height > scroller.Viewport.Height + 100,
                "precondition: the seeded stream must be scrollable");

            var card = FindCard(view)!;
            var point = CenterInWindow(card, window);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            PumpDispatcher(120);

            // The list keeps moving under the resting finger.
            for (var i = 1; i <= 5; i++)
            {
                scroller.Offset = new Vector(0, i * 30);
                PumpDispatcher(60);
            }

            FireLongPressTick(view);
            PumpDispatcher(200);
            Assert.False(
                fixture.Shell.CardActions.IsCardSheetOpen,
                "a press the list scrolled under must never open the menu");

            window.TouchEnd(touch, point, RawInputModifiers.None);
            PumpDispatcher(300);
            Assert.False(fixture.Shell.CardActions.IsCardSheetOpen);
            window.Close();
        });
    }

    /// <summary>
    /// Control: an ordinary tap (press + immediate release, no
    /// long-press) still opens the entry — the suppression must
    /// only ever eat the long-press's own release.
    /// </summary>
    [HostedFact]
    public void DiaryCard_PlainTap_OpensEntry()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            SeedOpenableEntry(fixture, "普通点按对照");

            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            Populate(fixture, view);

            var card = FindCard(view)!;
            var point = CenterInWindow(card, window);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            window.TouchEnd(touch, point, RawInputModifiers.None);

            Assert.True(
                WaitFor(() => fixture.Shell.Editor.IsEditorOpen, 5000),
                "a plain tap should open the entry");
            Assert.False(fixture.Shell.CardActions.IsCardSheetOpen);
            window.Close();
        });
    }

    // ------------------------------------------------------------ harness

    /// <summary>
    /// Fires the shell view's long-press tick handler — the
    /// 550 ms timer's entire payload (see the harness notes on
    /// why the timer itself cannot be driven here). The press's
    /// own queued work is drained first, as the real 550 ms
    /// would have allowed.
    /// </summary>
    private static void FireLongPressTick(MobileMainView view)
    {
        typeof(MobileMainView)
            .GetMethod("OnLongPressTimerTick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(view, [null, EventArgs.Empty]);
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Seeds one entry that exists BOTH in the timeline service
    /// (so the stream builds a card for it) and in the diary
    /// repository (so OpenEntryAsync can actually load it and flip
    /// IsEditorOpen — a timeline-only seed would mask an erroneous
    /// open behind "entry not found").
    /// </summary>
    private static Guid SeedOpenableEntry(MobileShellFixture fixture, string title, int daysAgo = 0)
    {
        var date = DateOnly.FromDateTime(DateTime.Today).AddDays(-daysAgo);
        var entryId = Guid.NewGuid();
        fixture.DiaryRepository.Entries.Add(new DiaryEntry
        {
            Id = entryId,
            Title = title,
            Content = title + " 的正文内容。",
            DiaryDate = date,
            CreatedAt = new DateTimeOffset(date, new TimeOnly(10, 0), TimeSpan.Zero),
        });
        fixture.TimelineService.Days.Add(new DiaryTimelineDay(
            date,
            [new DiaryTimelineEntry(
                entryId,
                title,
                title + " 的正文内容。",
                null,
                null,
                [],
                false,
                false,
                new DateTimeOffset(date, new TimeOnly(10, 0), TimeSpan.Zero))]));
        return entryId;
    }

    private static void Populate(MobileShellFixture fixture, MobileMainView view)
    {
        PumpDispatcher(300);
        _ = fixture.Shell.Diary.RefreshDiaryAsync();
        Assert.True(
            WaitFor(() => FindCard(view) is not null, 10_000),
            "the diary stream should populate");
        PumpDispatcher(300);
    }

    private static Button? FindCard(Control root) =>
        root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("diary-card"));

    private static Button? FindExcerptCard(Control root) =>
        root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.DataContext is Shiguang.App.ViewModels.MobileExcerptCardViewModel);

    private static Point CenterInWindow(Control control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), window) ?? new Point();
        return new Point(topLeft.X + control.Bounds.Width / 2, topLeft.Y + control.Bounds.Height / 2);
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            PumpDispatcher(60);
        }

        return condition();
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
