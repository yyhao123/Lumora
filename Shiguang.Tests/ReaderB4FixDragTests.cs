using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;
using Shiguang.App.Reader;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// The application builder for <see cref="ReaderB4FixDragTests"/>'s
/// headless session (HeadlessUnitTestSession.StartNew takes the
/// builder type itself and calls its BuildAvaloniaApp): the same
/// Skia text stack as
/// <see cref="ReaderAvaloniaTestHost"/> (real font metrics), plus
/// the Fluent theme — a hosted ScrollViewer only exists once a
/// theme gives it its template (the presenters and the gesture
/// recognizer this batch is about).
/// </summary>
public static class ReaderViewTestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<ReaderViewTestApp>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>The session application: Fluent theme only; the reader view builds everything else in code.</summary>
public sealed class ReaderViewTestApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());
}

/// <summary>
/// B4 fix round evidence: the scroll-mode selection handle drag.
///
/// ROOT CAUSE (proven in this sandbox against Avalonia 12.2.1
/// before the fix, with simulated touch on a bare ScrollViewer
/// wired exactly like B4's ReaderView): the scroller's pan is
/// driven by ScrollGestureRecognizer, which the Pointer feeds
/// through its gesture-target channel — independent of the routed
/// pointer events' Handled flag. B4's wiring observed presses and
/// moves in the tunnel phase and marked them handled, and the page
/// still panned ≈345 DIP during a 150 DIP drag. Capturing the
/// pointer to the scroller at drag start ends the recognizer
/// (PointerCaptureLost → EndGesture), including a fling's inertia
/// already in flight (a bare press during inertia let the offset
/// run +819 DIP in 400 ms; with the capture stolen it moved 0.0),
/// while the moves keep routing through the scroller's own tunnel
/// handlers where the drag is applied.
///
/// These tests pin: the pure arbitration gate; the REAL ReaderView
/// hosted headlessly with simulated touch — a handle drag moves
/// the caret across lines while the offset never moves; the
/// long-press conversion behaves the same; ordinary scrolling is
/// untouched; and the paged surface (which captures the pointer to
/// itself on every press and checks the handle before any turn
/// logic) cannot be stolen by a turn gesture mid-drag either.
/// Device feel remains the user's acceptance round.
///
/// The hosted scenarios run inside a HeadlessUnitTestSession: the
/// session owns a dedicated dispatcher thread with a real pumping
/// loop, which is what makes them deterministic in this suite —
/// the shared in-process dispatcher belongs to whichever worker
/// thread initialized it first (control access from any other
/// worker throws), and its DispatcherTimers never tick under
/// manual RunJobs pumping (probe: 0 ticks in 2 s), while the
/// session's loop ticks the reader's real 550 ms long-press timer.
/// </summary>
public sealed class ReaderB4FixDragTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(ReaderViewTestAppBuilder));

    // ------------------------------------------------------------ the gate (pure)

    [Fact]
    public void Gate_IdleAllowsEveryMotion()
    {
        var gate = new ReaderSelectionDragGate();
        Assert.False(gate.IsDragging);
        Assert.True(gate.Allows(ReaderScrollMotion.GesturePan));
        Assert.True(gate.Allows(ReaderScrollMotion.EdgeAutoScroll));
        Assert.True(gate.Allows(ReaderScrollMotion.Programmatic));
    }

    [Fact]
    public void Gate_DraggingRefusesGesturePanOnly()
    {
        var gate = new ReaderSelectionDragGate();
        Assert.True(gate.BeginDrag());
        Assert.True(gate.IsDragging);
        // The finger's own pan is the one motion refused...
        Assert.False(gate.Allows(ReaderScrollMotion.GesturePan));
        // ...the drag's edge auto-scroll stays legal (it is the
        // drag's own offset source), and programmatic repositioning
        // (stream compensation, jumps) is never the gate's business.
        Assert.True(gate.Allows(ReaderScrollMotion.EdgeAutoScroll));
        Assert.True(gate.Allows(ReaderScrollMotion.Programmatic));
    }

    [Fact]
    public void Gate_BeginDragTransitionsExactlyOncePerDrag()
    {
        var gate = new ReaderSelectionDragGate();
        Assert.True(gate.BeginDrag());
        // A second begin (the other entry path firing late) must
        // not re-steal or stack: the capture is taken on the edge.
        Assert.False(gate.BeginDrag());
        Assert.True(gate.IsDragging);
    }

    [Fact]
    public void Gate_EndDragRestoresAndIsIdempotent()
    {
        var gate = new ReaderSelectionDragGate();
        Assert.False(gate.EndDrag());
        gate.BeginDrag();
        Assert.True(gate.EndDrag());
        Assert.False(gate.IsDragging);
        Assert.True(gate.Allows(ReaderScrollMotion.GesturePan));
        Assert.False(gate.EndDrag());
        // A later drag begins (and steals) afresh.
        Assert.True(gate.BeginDrag());
    }

    // ------------------------------------------------------------ hosted view (touch)

    private sealed class Hosted
    {
        public required ReaderSessionViewModel Vm { get; init; }
        public required ReaderView View { get; init; }
        public required Window Window { get; init; }
        public required IReadOnlyList<string> Texts { get; init; }

        public ScrollViewer Scroller => View.FindControl<ScrollViewer>("ChapterScroller")!;
    }

    private static string ChapterText(string marker, int paragraphs = 40)
    {
        var parts = new List<string>();
        for (var i = 0; i < paragraphs; i++)
        {
            parts.Add($"{marker}第{i + 1}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰。");
        }

        return string.Join("\n", parts);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutMs = 20000)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            await Task.Delay(16);
        }
    }

    private static async Task<Hosted> HostAsync(ReaderPageMode mode)
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var bookId = Guid.NewGuid();
        var texts = new List<string> { ChapterText("第一章"), ChapterText("第二章") };
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < texts.Count; i++)
        {
            chapters.Add(new ReaderChapterRecord
            {
                BookId = bookId,
                Ordinal = i,
                Title = $"第{i + 1}章 风暴",
                TitleSource = ReaderTitleSources.Toc,
                CharLength = texts[i].Length,
                TextFileName = $"{i}.txt",
            });
            library.Texts[(bookId, i)] = texts[i];
        }

        repo.Books[bookId] = new ReaderBookRecord
        {
            Id = bookId,
            Title = "测试之书",
            Author = "测试作者",
            Format = ReaderFormats.Epub,
            TextPipelineVersion = TextPipeline.CurrentVersion,
        };
        repo.Chapters[bookId] = chapters;

        var vm = new ReaderSessionViewModel(
            repo, library, new FakeSettingsService(), new FakeBrightnessService(),
            new FakeKeepScreenOnService(), new FakeImmersiveService(), new RecordingClipboardService());
        vm.SetViewport(390, 844);
        await vm.OpenBookAsync(bookId);
        var guard = 0;
        while (vm.NeedsPaginationPump && guard++ < 100_000)
        {
            vm.PumpPagination();
        }

        if (mode != ReaderPageMode.Slide)
        {
            await vm.SetPageModeAsync(mode);
            guard = 0;
            while (vm.NeedsPaginationPump && guard++ < 100_000)
            {
                vm.PumpPagination();
            }
        }

        var view = new ReaderView { DataContext = vm };
        var window = new Window { Content = view, Width = 390, Height = 844 };
        window.Show();
        return new Hosted { Vm = vm, View = view, Window = window, Texts = texts };
    }

    private static Task RunScenarioAsync(Func<Task> scenario) =>
        Session.Dispatch(scenario, CancellationToken.None);

    /// <summary>The END handle's grab centre in view coordinates, from the overlay's own placement (the point ScrollHitTestHandle measures distance to).</summary>
    private static Point EndHandleGrabPoint(ReaderView view)
    {
        var visual = view.FindControl<Panel>("EndHandleVisual")!;
        var topLeft = visual.TranslatePoint(new Point(0, 0), view) ?? new Point(Canvas.GetLeft(visual), Canvas.GetTop(visual));
        // The visual is placed at (anchor.X − 23, anchor.Y − 32) and
        // the grab centre is (anchor.X, anchor.Y − 24).
        return topLeft + new Vector(23, 8);
    }

    private static async Task<Hosted> HostScrollAsync()
    {
        var hosted = await HostAsync(ReaderPageMode.Scroll);
        await WaitUntilAsync(
            () => hosted.Scroller.Viewport.Height > 100
                && hosted.Scroller.Extent.Height > hosted.Scroller.Viewport.Height + 200,
            "the scroll stream to be presented");
        return hosted;
    }

    [Fact]
    public async Task ScrollMode_HandleDrag_PageStaysPut_CaretFollowsAcrossLines()
    {
        await RunScenarioAsync(async () =>
        {
            var hosted = await HostScrollAsync();
            try
            {
                var vm = hosted.Vm;

                // A selection spanning several lines, handles far apart.
                var caret = hosted.Texts[0].IndexOf('产');
                vm.BeginSelectionAt(0, caret);
                var unit = vm.Selection!;
                vm.UpdateSelection(ReaderSelectionRange.Create(0, unit.StartOffset, unit.StartOffset + 150));
                var before = vm.Selection!;
                await Task.Delay(150);

                var grab = EndHandleGrabPoint(hosted.View);
                // Let the presentation's one programmatic re-anchor
                // (the anchor line's MarginTop) land, then take the
                // settled offset as the baseline: the drag must not
                // move it AT ALL.
                await Task.Delay(250);
                var settledOffset = hosted.Scroller.Offset.Y;

                var touch = hosted.Window.TouchBegin(grab);
                await Task.Delay(60);
                for (var i = 1; i <= 6; i++)
                {
                    hosted.Window.TouchMove(touch, grab + new Vector(0, i * 20));
                }

                await Task.Delay(60);
                // The defect: this offset moved with the finger. Now
                // the page must sit exactly at its settled offset
                // (the drag point stays far from the viewport edges,
                // so even the edge auto-scroll — the one legal offset
                // source — never engages)...
                Assert.Equal(settledOffset, hosted.Scroller.Offset.Y);
                // ...while the caret followed the finger down across lines.
                Assert.True(vm.Selection is not null);
                Assert.True(
                    vm.Selection!.EndOffset > before.EndOffset,
                    $"end caret should have grown past {before.EndOffset}, is {vm.Selection.EndOffset}");
                hosted.Window.TouchEnd(touch, grab + new Vector(0, 120));
            }
            finally
            {
                hosted.Window.Close();
            }
        });
    }

    [Fact]
    public async Task ScrollMode_LongPressThenDrag_PageStaysPut_SelectionMoves()
    {
        await RunScenarioAsync(async () =>
        {
            var hosted = await HostScrollAsync();
            try
            {
                var vm = hosted.Vm;
                Assert.False(vm.IsSelecting);
                await Task.Delay(250);
                var settledOffset = hosted.Scroller.Offset.Y;

                var press = new Point(195, 300);
                var touch = hosted.Window.TouchBegin(press);
                // The session's real dispatcher loop ticks the
                // view's 550 ms long-press timer: the held press
                // converts into a selection with a handle drag
                // already attached to the same pointer.
                await WaitUntilAsync(() => vm.IsSelecting, "the long-press to begin selection", timeoutMs: 5000);
                var before = vm.Selection!;

                for (var i = 1; i <= 6; i++)
                {
                    hosted.Window.TouchMove(touch, press + new Vector(0, i * 20));
                }

                await Task.Delay(60);
                Assert.Equal(settledOffset, hosted.Scroller.Offset.Y);
                Assert.True(vm.Selection is not null);
                Assert.True(
                    vm.Selection!.StartOffset != before.StartOffset || vm.Selection.EndOffset != before.EndOffset,
                    "the converted drag must move a caret");
                hosted.Window.TouchEnd(touch, press + new Vector(0, 120));
            }
            finally
            {
                hosted.Window.Close();
            }
        });
    }

    [Fact]
    public async Task ScrollMode_OrdinaryDrag_StillScrolls()
    {
        await RunScenarioAsync(async () =>
        {
            var hosted = await HostScrollAsync();
            try
            {
                Assert.False(hosted.Vm.IsSelecting);
                await Task.Delay(250);
                var settledOffset = hosted.Scroller.Offset.Y;

                var touch = hosted.Window.TouchBegin(new Point(195, 600));
                for (var i = 1; i <= 6; i++)
                {
                    hosted.Window.TouchMove(touch, new Point(195, 600 - i * 25));
                }

                hosted.Window.TouchEnd(touch, new Point(195, 450));
                await Task.Delay(60);
                // The fix steals the pointer ONLY for selection
                // drags: a plain reading drag must still pan the page.
                Assert.True(
                    hosted.Scroller.Offset.Y > settledOffset + 40,
                    $"ordinary drag should scroll, offset went {settledOffset} -> {hosted.Scroller.Offset.Y}");
            }
            finally
            {
                hosted.Window.Close();
            }
        });
    }

    [Fact]
    public async Task PagedMode_HandleDrag_TurnGestureCannotSteal()
    {
        await RunScenarioAsync(async () =>
        {
            var hosted = await HostAsync(ReaderPageMode.Slide);
            try
            {
                var vm = hosted.Vm;
                await WaitUntilAsync(() => vm.IsCurrentPositionReady, "the first page to be ready");

                var caret = hosted.Texts[0].IndexOf('产');
                vm.BeginSelectionAt(0, caret);
                var unit = vm.Selection!;
                vm.UpdateSelection(ReaderSelectionRange.Create(0, unit.StartOffset, unit.StartOffset + 150));
                var before = vm.Selection!;
                var pageBefore = vm.CurrentPageIndex;
                await Task.Delay(150);

                var grab = EndHandleGrabPoint(hosted.View);
                var touch = hosted.Window.TouchBegin(grab);
                await Task.Delay(60);
                for (var i = 1; i <= 6; i++)
                {
                    hosted.Window.TouchMove(touch, grab + new Vector(0, i * 20));
                }

                await Task.Delay(60);
                // The paged control captures the pointer to itself
                // on every press and checks the handle before any
                // turn logic: the drag grows the selection and the
                // page never turns.
                Assert.Equal(pageBefore, vm.CurrentPageIndex);
                Assert.True(vm.Selection is not null);
                Assert.True(
                    vm.Selection!.EndOffset > before.EndOffset,
                    $"end caret should have grown past {before.EndOffset}, is {vm.Selection.EndOffset}");
                hosted.Window.TouchEnd(touch, grab + new Vector(0, 120));
            }
            finally
            {
                hosted.Window.Close();
            }
        });
    }
}
