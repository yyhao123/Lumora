using Shiguang.App.Reader;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// Regression evidence for the B2 fix round 2 (device reports on the
/// B2-fix package, S23 Ultra):
///
///  defect 2 — opening the catalogue on 《黎明之剑》 crashed the app
///  deterministically. Reproduced locally with the real book through
///  the full chain (pipeline import → session → ReaderView): a
///  NullReferenceException in ReaderCatalogueView.BuildRow, reached
///  when the posted ScrollIntoView to a far current chapter makes
///  the VirtualizingStackPanel recycle all realized containers and
///  Avalonia invokes the item template with a null item while
///  clearing a container. The test below rebuilds the equivalent
///  data shape (1,610 chapters, current index deep in the book) —
///  the sample book itself never enters the repo.
///
///  defect 3 — a catalogue jump to a chapter more than one away from
///  the current one never produced a layout ("正在排版…" forever):
///  EnsureChapterTextAsync's ±1 text-window eviction, keyed on the
///  pre-jump current index, evicted the just-loaded target text, so
///  no pagination session was ever created for the target chapter.
///
///  defect 4 — changing display settings (font size &amp; co.) in
///  scroll mode lost the reading position: while the chapter
///  re-paginates, the scroll surface's extent is a fraction of its
///  final size, and the offsets it reports (clamping artifacts) were
///  adopted as scroll samples, rewriting the anchor from transient
///  state.
/// </summary>
public sealed class ReaderB2Fix2RegressionTests
{
    static ReaderB2Fix2RegressionTests() => ReaderAvaloniaTestHost.EnsureInitialized();

    // ---------------------------------------------------------- defect 2

    [Fact]
    public void CatalogueRowTemplate_ToleratesTheNullItemFromContainerRecycling()
    {
        // The crash, at the exact contract that broke: Avalonia
        // invokes the item template with a null item while clearing
        // a container during VirtualizingStackPanel recycling (the
        // far ScrollIntoView on catalogue open). The end-to-end
        // reproduction (real book + real App + real Skia rendering)
        // was verified outside the suite — it needs a dedicated
        // dispatcher thread with UseHeadlessDrawing=false, which
        // xUnit's parallel in-process host cannot guarantee (a
        // HeadlessUnitTestSession stubs drawing and never takes the
        // recycle path; a raw Window throws thread-affinity errors
        // when another class initialized the shared host first).
        // What the suite pins is the root-cause contract with the
        // equivalent data shape: 1,610 chapters, current index deep
        // in the book (800).
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < 1610; i++)
        {
            chapters.Add(new ReaderChapterRecord
            {
                BookId = Guid.NewGuid(),
                Ordinal = i,
                Title = $"第{i + 1}章 标题{i + 1}",
                TitleSource = ReaderTitleSources.Toc,
                CharLength = 4000,
                TextFileName = $"{i:D6}.txt",
            });
        }

        var template = ReaderCatalogueView.CreateRowTemplate(currentIndex: 800, ReaderTheme.Day);

        // The recycle-time invocation that threw the
        // NullReferenceException on device:
        var placeholder = template.Build(null!, null);
        Assert.NotNull(placeholder);
        Assert.Equal(48, placeholder.Height);

        // A real deep-index row (the current chapter, accent bar
        // path) still builds normally:
        var row = template.Build(chapters[800], null);
        Assert.NotNull(row);
        Assert.Equal(48, row.Height);
    }

    // ---------------------------------------------------------- defect 3

    [Fact]
    public async Task CatalogueJump_BeyondNeighbourWindow_ProducesLayout()
    {
        var f = CreateFixture(chapterCount: 8);
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);
        Assert.Equal(0, f.Vm.CurrentChapterIndex);
        Assert.True(f.Vm.IsCurrentPositionReady);

        // A catalogue jump six chapters away (the device case: jump
        // to 第一章 from wherever the reader had wandered).
        await f.Vm.JumpToChapterFromCatalogueAsync(6);

        Assert.Equal(6, f.Vm.CurrentChapterIndex);
        Assert.NotNull(f.Vm.CurrentLayout);
        Assert.True(f.Vm.IsCurrentPositionReady);
        Assert.True(f.Vm.IsCurrentChapterComplete);
    }

    [Fact]
    public async Task SeekToProgress_FarTarget_ProducesLayout()
    {
        var f = CreateFixture(chapterCount: 8);
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);

        // The progress-row seek rides the same GoToChapterAsync path.
        await f.Vm.SeekToProgressAsync(0.99);

        Assert.Equal(7, f.Vm.CurrentChapterIndex);
        Assert.NotNull(f.Vm.CurrentLayout);
        Assert.True(f.Vm.IsCurrentPositionReady);
    }

    // ---------------------------------------------------------- defect 4

    [Fact]
    public async Task SettingsChangeInScrollMode_TransientSamplesDoNotMoveTheAnchor()
    {
        var f = CreateFixture(chapterCount: 3, paragraphsPerChapter: 400);
        f.Vm.SetViewport(390, 844);
        await f.Vm.OpenBookAsync(f.BookId);
        PumpToCompletion(f.Vm);
        await f.Vm.SetPageModeAsync(ReaderPageMode.Scroll);

        // Read deep into the chapter: the anchor sits on a late line
        // of the completed layout, adopted from a genuine scroll
        // sample (no session in flight for the current chapter).
        // The sample is a stream stack offset (B3 fix batch): block
        // start (chapter 0 leads) + MarginTop + the line's AbsoluteY.
        var layout = f.Vm.CurrentLayout!;
        var lateLine = layout.Lines[(int)(layout.Lines.Count * 0.8)];
        f.Vm.NotifyScrolled(layout.Fingerprint.Settings.MarginTop + lateLine.AbsoluteY);
        var anchor = f.Vm.CurrentCharOffset;
        Assert.Equal(lateLine.CharStart, anchor);

        // Font-size step: layouts invalidate and the chapter
        // re-paginates incrementally — the state the device was in
        // when the position was lost.
        await f.Vm.ApplyDisplaySettingsAsync(
            f.Vm.DisplaySettings with { FontSize = f.Vm.DisplaySettings.FontSize + 4 });
        Assert.False(f.Vm.IsCurrentChapterComplete);

        // Produce a partial layout, then feed the transient sample
        // the scroll surface reports when its offset is clamped
        // against the collapsed/partial extent: the produced end.
        f.Vm.PumpPagination();
        var partial = f.Vm.CurrentLayout!;
        Assert.False(f.Vm.IsCurrentChapterComplete);
        f.Vm.NotifyScrolled(partial.Lines[^1].AbsoluteY);
        f.Vm.NotifyScrolled(0);

        // The anchor is position truth; transient samples against an
        // incomplete layout must not rewrite it.
        Assert.Equal(anchor, f.Vm.CurrentCharOffset);

        PumpToCompletion(f.Vm);
        Assert.Equal(anchor, f.Vm.CurrentCharOffset);
        var completed = f.Vm.CurrentLayout!;
        var page = completed.Pages[f.Vm.CurrentPageIndex];
        Assert.True(page.StartOffset <= anchor && anchor <= page.EndOffset,
            $"anchor {anchor} not on derived page [{page.StartOffset}..{page.EndOffset}]");
        var anchorLine = completed.Lines[completed.FindLineIndex(anchor)];
        Assert.True(anchorLine.CharStart <= anchor);
        Assert.Equal(
            completed.Fingerprint.Settings.MarginTop + anchorLine.AbsoluteY,
            f.Vm.GetScrollOffsetForAnchor());
    }

    // ---------------------------------------------------------- defect 1 bridge

    [Fact]
    public void ShellBackNavigation_RoutesToTheRegisteredHandler()
    {
        // The Android head forwards system back through this bridge
        // (MainActivity's OnBackPressed / OnBackPressedCallback); the
        // shell registers the one dispatch. No handler (or a handler
        // declining) must leave the platform default untouched.
        Assert.False(ShellBackNavigation.TryHandle());

        var calls = 0;
        Func<bool> handler = () =>
        {
            calls++;
            return true;
        };
        ShellBackNavigation.Register(handler);
        try
        {
            Assert.True(ShellBackNavigation.TryHandle());
            Assert.Equal(1, calls);
        }
        finally
        {
            ShellBackNavigation.Unregister(handler);
        }

        Assert.False(ShellBackNavigation.TryHandle());
    }

    // ---------------------------------------------------------- fixture

    private sealed class Fixture
    {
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

    private static Fixture CreateFixture(int chapterCount, int paragraphsPerChapter = 60)
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var settings = new FakeSettingsService();
        var brightness = new FakeBrightnessService();
        var bookId = Guid.NewGuid();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < chapterCount; i++)
        {
            var text = ChapterText($"第{i + 1}章", paragraphsPerChapter);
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
            repo, library, settings, brightness, new FakeKeepScreenOnService(), new FakeImmersiveService());
        return new Fixture { Vm = vm, BookId = bookId };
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
}
