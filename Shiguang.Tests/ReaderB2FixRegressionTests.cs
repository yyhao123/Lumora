using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Shiguang.App.Reader;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// Regression tests for the B2 device-fix batch (2026-12-07):
/// defect 1 (first open of a big book is slow — the pump starved the
/// current chapter behind its neighbours), defect 2 (centre tap
/// dead in scroll mode — the scroll surface had no tap wiring),
/// defect 3 (Android back could not leave the reading page — no
/// back dispatch existed), defect 4 (app unresponsive after a
/// background/foreground round trip from the reading page).
///
/// What headless tests can and cannot prove is stated per test: the
/// gesture RULES and the view-model state machines are pinned here;
/// the Avalonia event hookups themselves (tunnel observation on the
/// ScrollViewer, TopLevel.BackRequested forwarding) are thin wiring
/// verified by compilation and code review, and the on-device
/// behaviour is the user's re-verification.
/// </summary>
public sealed class ReaderB2FixRegressionTests
{
    static ReaderB2FixRegressionTests() => ReaderAvaloniaTestHost.EnsureInitialized();

    // ------------------------------------------------------------ fixture

    private sealed class Fixture
    {
        public required FakeReaderRepository Repo { get; init; }
        public required ReaderSessionViewModel Vm { get; init; }
        public required Guid BookId { get; init; }
    }

    private static string ChapterText(string marker, int paragraphs)
    {
        var parts = new List<string>();
        for (var i = 0; i < paragraphs; i++)
        {
            parts.Add($"{marker}第{i + 1}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰，凡人需要贸易和公平，所以产生了商业的信仰。");
        }

        return string.Join("\n", parts);
    }

    private static Fixture CreateFixture(int chapterCount = 3, int paragraphs = 60)
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var bookId = Guid.NewGuid();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < chapterCount; i++)
        {
            var text = ChapterText($"第{i + 1}章", paragraphs);
            chapters.Add(new ReaderChapterRecord
            {
                BookId = bookId,
                Ordinal = i,
                Title = $"第{i + 1}章 风暴",
                TitleSource = ReaderTitleSources.Toc,
                CharLength = text.Length,
                TextFileName = $"{i}.txt",
            });
            library.Texts[(bookId, i)] = text;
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
            repo, library, new FakeSettingsService(),
            new FakeBrightnessService(), new FakeKeepScreenOnService(), new FakeImmersiveService());
        return new Fixture { Repo = repo, Vm = vm, BookId = bookId };
    }

    private static void PumpToCompletion(ReaderSessionViewModel vm)
    {
        var guard = 0;
        while (vm.NeedsPaginationPump && guard++ < 100_000)
        {
            vm.PumpPagination();
        }

        Assert.False(vm.NeedsPaginationPump, "pagination did not complete");
    }

    // ------------------------------------------------------------ defect 1

    /// <summary>
    /// First-screen priority: with a mid-book anchor, the pump work
    /// spent BEFORE the position becomes readable must be (mostly)
    /// the current chapter's own layout. The old pump advanced all
    /// three sessions by a full slice per tick, so ≥ ⅔ of the work
    /// before "ready" went to chapters the reader was not looking
    /// at. Measured as aggregate pump work (the repro methodology);
    /// a warm-up book runs first so first-ever text-layout costs do
    /// not pollute the measurement.
    /// </summary>
    [Fact]
    public async Task Pump_BeforePositionReady_SpendsItsWorkOnTheCurrentChapter()
    {
        // Warm-up: pay the process-wide first-layout costs on a
        // throwaway book.
        var warm = CreateFixture(chapterCount: 1, paragraphs: 20);
        warm.Vm.SetViewport(390, 844);
        await warm.Vm.OpenBookAsync(warm.BookId);
        PumpToCompletion(warm.Vm);

        var f = CreateFixture(chapterCount: 3, paragraphs: 200);
        f.Repo.Progress[f.BookId] = new ReaderProgressRecord
        {
            BookId = f.BookId,
            ChapterIndex = 1,
            ChapterTitle = "第2章 风暴",
            CharOffset = 2500,
            AnchorContext = string.Empty,
            PipelineVersion = TextPipeline.CurrentVersion,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        Assert.Equal(1, f.Vm.CurrentChapterIndex);

        var sw = Stopwatch.StartNew();
        var ticks = 0;
        while (!f.Vm.IsCurrentPositionReady && ticks < 10_000)
        {
            f.Vm.PumpPagination();
            ticks++;
        }

        sw.Stop();
        Assert.True(f.Vm.IsCurrentPositionReady, "position never became ready");

        // One chapter of this size costs ~40–60 ms of layout in this
        // environment; reaching a mid-chapter anchor is about half of
        // that. The old three-session lockstep spent roughly 3× the
        // current chapter's share before ready (≥ 120 ms here). The
        // bound sits between the two regimes.
        Assert.True(
            sw.ElapsedMilliseconds < 100,
            $"pump work to position-ready was {sw.ElapsedMilliseconds} ms in {ticks} ticks — neighbour sessions are eating the first screen's budget again");

        // And the neighbours DO complete once the position is ready:
        // priority is a delay, not a starvation.
        PumpToCompletion(f.Vm);
        Assert.True(f.Vm.IsCurrentChapterComplete);
    }

    // ------------------------------------------------------------ defect 2

    [Fact]
    public void ScrollTap_ClassifyZone_MatchesThePagedControlsThirds()
    {
        Assert.Equal(-1, ReaderScrollTap.ClassifyZone(50, 390));
        Assert.Equal(-1, ReaderScrollTap.ClassifyZone(129, 390));
        Assert.Equal(0, ReaderScrollTap.ClassifyZone(130, 390));
        Assert.Equal(0, ReaderScrollTap.ClassifyZone(195, 390));
        Assert.Equal(0, ReaderScrollTap.ClassifyZone(260, 390));
        Assert.Equal(1, ReaderScrollTap.ClassifyZone(261, 390));
        Assert.Equal(1, ReaderScrollTap.ClassifyZone(389, 390));
    }

    [Fact]
    public void ScrollTap_IsTap_RequiresShortAndStill()
    {
        var press = new Point(100, 200);
        Assert.True(ReaderScrollTap.IsTap(press, new Point(105, 203), TimeSpan.FromMilliseconds(120)));
        Assert.True(ReaderScrollTap.IsTap(press, new Point(110, 200), TimeSpan.FromMilliseconds(500)));
        Assert.False(ReaderScrollTap.IsTap(press, new Point(140, 200), TimeSpan.FromMilliseconds(120)));
        Assert.False(ReaderScrollTap.IsTap(press, new Point(100, 260), TimeSpan.FromMilliseconds(120)));
        Assert.False(ReaderScrollTap.IsTap(press, new Point(102, 201), TimeSpan.FromMilliseconds(600)));
    }

    [Fact]
    public void ScrollTap_StartsOnInteractive_ExcludesButtonsOnly()
    {
        var boundary = new StackPanel();
        var content = new Border();
        var button = new Button { Content = "下一章 ›" };
        var plain = new TextBlock { Text = "正文" };
        var inner = new StackPanel();
        inner.Children.Add(button);
        inner.Children.Add(plain);
        content.Child = inner;
        boundary.Children.Add(content);

        Assert.True(ReaderScrollTap.StartsOnInteractive(button, boundary));
        Assert.False(ReaderScrollTap.StartsOnInteractive(plain, boundary));
        Assert.False(ReaderScrollTap.StartsOnInteractive(content, boundary));
        Assert.False(ReaderScrollTap.StartsOnInteractive(null, boundary));
    }

    /// <summary>
    /// The state machine the scroll-mode wiring drives: in scroll
    /// mode ToggleMenu must flip the menu exactly as in paged modes.
    /// (Before the fix the wiring was missing entirely, so this flip
    /// was unreachable from the scroll surface.)
    /// </summary>
    [Fact]
    public async Task ScrollMode_ToggleMenu_FlipsMenuVisibility()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);
        await f.Vm.SetPageModeAsync(ReaderPageMode.Scroll);
        Assert.Equal(ReaderPageMode.Scroll, f.Vm.PageMode);

        Assert.False(f.Vm.IsMenuVisible);
        f.Vm.ToggleMenu();
        Assert.True(f.Vm.IsMenuVisible);
        f.Vm.ToggleMenu();
        Assert.False(f.Vm.IsMenuVisible);
    }

    // ------------------------------------------------------------ defect 3

    /// <summary>
    /// The layer walk shared by desktop Esc and the shell's system
    /// back: catalogue → settings → bookmarks → menu, then "nothing
    /// left" (false) — the point where back closes the book.
    /// </summary>
    [Fact]
    public async Task CloseTopmostLayer_WalksLayersInEscOrder()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);

        Assert.False(f.Vm.CloseTopmostLayer());

        f.Vm.ToggleMenu();
        f.Vm.OpenSettings();
        Assert.True(f.Vm.IsMenuVisible && f.Vm.IsSettingsOpen);
        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsSettingsOpen);
        Assert.True(f.Vm.IsMenuVisible);

        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsMenuVisible);

        f.Vm.OpenBookmarks();
        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsBookmarksOpen);

        f.Vm.OpenCatalogue();
        Assert.True(f.Vm.CloseTopmostLayer());
        Assert.False(f.Vm.IsCatalogueOpen);

        Assert.False(f.Vm.CloseTopmostLayer());
    }

    /// <summary>
    /// The contract the shell's back dispatch relies on for its
    /// final layer: closing the book raises SessionClosed (the
    /// shell's subscription flips IsReadingOpen off, landing the
    /// user back on the shelf).
    /// </summary>
    [Fact]
    public async Task CloseBook_RaisesSessionClosed_ForTheShellToLeaveTheReadingPage()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);

        var closed = false;
        f.Vm.SessionClosed += () => closed = true;
        await f.Vm.CloseBookAsync();
        Assert.True(closed);
        Assert.False(f.Vm.IsBookOpen);
    }

    // ------------------------------------------------------------ defect 4

    /// <summary>
    /// The background/foreground round trip at session level:
    /// backgrounding flushes progress; returning with the SAME size
    /// must not invalidate the laid-out chapters (fingerprint
    /// equality), and returning with a settled NEW size repaginates
    /// and leaves a fully working session (pages turn, chapters
    /// switch, the pump advances). The platform half of the cycle
    /// (Android surface/dispatcher behaviour) is beyond headless
    /// reach — this pins everything the app itself owns.
    /// </summary>
    [Fact]
    public async Task BackgroundForegroundCycle_SessionSurvivesAndKeepsReading()
    {
        var f = CreateFixture();
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);
        Assert.True(f.Vm.IsCurrentPositionReady);
        var layoutBefore = f.Vm.CurrentLayout;
        Assert.NotNull(layoutBefore);

        // Read a page turn in (enqueues a debounced progress write),
        // then background: the app-level hook's one reader action
        // must land that position durably.
        f.Vm.OnTurnCommitted(layoutBefore!, 1);
        var pageOneOffset = layoutBefore!.Pages[1].StartOffset;
        await f.Vm.NotifyBackgroundedAsync();
        Assert.NotEmpty(f.Repo.ProgressWrites);
        Assert.Equal(pageOneOffset, f.Repo.ProgressWrites[^1].CharOffset);

        // Foreground, size unchanged: no invalidation, same layout.
        f.Vm.SetViewport(390, 844);
        Assert.Same(layoutBefore, f.Vm.CurrentLayout);
        Assert.True(f.Vm.IsCurrentPositionReady);

        // Foreground, size settled differently (bars/insets back):
        // full repagination, and the session still works afterwards.
        f.Vm.SetViewport(390, 780);
        PumpToCompletion(f.Vm);
        Assert.True(f.Vm.IsCurrentPositionReady);
        Assert.NotNull(f.Vm.CurrentLayout);
        Assert.NotSame(layoutBefore, f.Vm.CurrentLayout);

        await f.Vm.GoToChapterAsync(1);
        PumpToCompletion(f.Vm);
        Assert.Equal(1, f.Vm.CurrentChapterIndex);
        Assert.True(f.Vm.IsCurrentPositionReady);
    }
}
