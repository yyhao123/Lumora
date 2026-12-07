using Shiguang.App.Reader;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;
using Xunit.Abstractions;

namespace Shiguang.Tests;

/// <summary>
/// Session-level evidence for B2 (design §3–§7): restore through the
/// anchor machinery, anchor-mediated settings/theme/mode changes,
/// progress write triggers, bookmarks, and the cold-open t0–t3
/// instrumentation. Timings printed by the cold-open test are the
/// VM reference values for the delivery report (device values come
/// from the user's acceptance round).
/// </summary>
public sealed class ReaderSessionViewModelTests
{
    static ReaderSessionViewModelTests()
    {
        ReaderAvaloniaTestHost.EnsureInitialized();
    }

    private readonly ITestOutputHelper _output;

    public ReaderSessionViewModelTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class Fixture
    {
        public required FakeReaderRepository Repo { get; init; }
        public required FakeReaderLibrary Library { get; init; }
        public required FakeSettingsService Settings { get; init; }
        public required FakeBrightnessService Brightness { get; init; }
        public required ReaderSessionViewModel Vm { get; init; }
        public required Guid BookId { get; init; }
        public required IReadOnlyList<string> Texts { get; init; }
    }

    private static string ChapterText(string marker, int paragraphs = 60)
    {
        var parts = new List<string>();
        for (var i = 0; i < paragraphs; i++)
        {
            parts.Add($"{marker}第{i + 1}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰，凡人需要贸易和公平，所以产生了商业的信仰。");
        }

        return string.Join("\n", parts);
    }

    private static Fixture CreateFixture(int chapterCount = 3)
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var settings = new FakeSettingsService();
        var brightness = new FakeBrightnessService();
        var bookId = Guid.NewGuid();
        var texts = new List<string>();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < chapterCount; i++)
        {
            var text = ChapterText($"第{i + 1}章");
            texts.Add(text);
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
        return new Fixture
        {
            Repo = repo,
            Library = library,
            Settings = settings,
            Brightness = brightness,
            Vm = vm,
            BookId = bookId,
            Texts = texts,
        };
    }

    private static async Task<Fixture> OpenAndPaginateAsync(Fixture fixture)
    {
        fixture.Vm.SetViewport(390, 844);
        await fixture.Vm.OpenBookAsync(fixture.BookId);
        PumpToCompletion(fixture.Vm);
        return fixture;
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

    [Fact]
    public async Task OpenBook_WithoutProgress_StartsAtTheBeginning()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        Assert.True(f.Vm.IsBookOpen);
        Assert.Equal(0, f.Vm.CurrentChapterIndex);
        Assert.Equal(0, f.Vm.CurrentCharOffset);
        Assert.Equal(0, f.Vm.CurrentPageIndex);
        Assert.True(f.Vm.IsCurrentPositionReady);
        Assert.NotNull(f.Vm.CurrentLayout);
        Assert.True(f.Vm.CurrentLayout!.Pages.Count > 1);
    }

    [Fact]
    public async Task OpenBook_RestoresStoredProgress_SamePipelineVersion()
    {
        var f = CreateFixture();
        var anchor = ReaderAnchor.Capture(1, 500, "第2章 风暴", f.Texts[1], TextPipeline.CurrentVersion);
        f.Repo.Progress[f.BookId] = new ReaderProgressRecord
        {
            BookId = f.BookId,
            ChapterIndex = anchor.ChapterIndex,
            ChapterTitle = anchor.ChapterTitle,
            CharOffset = anchor.CharOffset,
            AnchorContext = anchor.AnchorContext,
            PipelineVersion = anchor.PipelineVersion,
        };
        await OpenAndPaginateAsync(f);
        Assert.Equal(1, f.Vm.CurrentChapterIndex);
        Assert.Equal(500, f.Vm.CurrentCharOffset);
        var layout = f.Vm.CurrentLayout!;
        var page = layout.Pages[f.Vm.CurrentPageIndex];
        Assert.True(page.StartOffset <= 500 && 500 <= page.EndOffset);
    }

    [Fact]
    public async Task OpenBook_RelocatesProgress_WhenPipelineVersionDiffers()
    {
        // The stored anchor was written against an older pipeline:
        // its offset (deliberately wrong for the current text) must
        // NOT be applied directly — the relocator finds the excerpt.
        // The anchor sits right after a UNIQUE paragraph so its
        // 32-char leading context occurs exactly once (with repeated
        // prose the relocator would — by design — pick the hit
        // nearest the stale offset instead).
        var f = CreateFixture();
        var paragraphs = f.Texts[1].Split('\n').ToList();
        paragraphs[4] = "紫气东来三万里，函关初度鸡鸣早，唯此一段，绝无重样。";
        var uniqueText = string.Join("\n", paragraphs);
        f.Library.Texts[(f.BookId, 1)] = uniqueText;
        var trueOffset = paragraphs.Take(5).Sum(p => p.Length + 1);
        var anchor = ReaderAnchor.Capture(1, trueOffset, "第2章 风暴", uniqueText, TextPipeline.CurrentVersion);
        f.Repo.Progress[f.BookId] = new ReaderProgressRecord
        {
            BookId = f.BookId,
            ChapterIndex = 1,
            ChapterTitle = "第2章 风暴",
            CharOffset = trueOffset + 400, // stale offset, must not be trusted
            AnchorContext = anchor.AnchorContext,
            PipelineVersion = TextPipeline.CurrentVersion - 1,
        };
        await OpenAndPaginateAsync(f);
        Assert.Equal(1, f.Vm.CurrentChapterIndex);
        Assert.Equal(trueOffset, f.Vm.CurrentCharOffset);
    }

    [Fact]
    public async Task TurnCommitted_MovesTheAnchor_AndBackgroundFlushWritesIt()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        var layout = f.Vm.CurrentLayout!;
        f.Vm.OnTurnCommitted(layout, 2);
        Assert.Equal(layout.Pages[2].StartOffset, f.Vm.CurrentCharOffset);
        Assert.Equal(2, f.Vm.CurrentPageIndex);

        await f.Vm.NotifyBackgroundedAsync();
        var write = Assert.Single(f.Repo.ProgressWrites);
        Assert.Equal(layout.Pages[2].StartOffset, write.CharOffset);
        Assert.Equal(0, write.ChapterIndex);
    }

    [Fact]
    public async Task CrossChapterTurn_FlushesProgressImmediately()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        // Paginate chapter 2 through the session's own pump path:
        // jump there first (completes its layout), then come back.
        await f.Vm.GoToChapterAsync(1);
        PumpToCompletion(f.Vm);
        await f.Vm.GoToChapterAsync(0);
        PumpToCompletion(f.Vm);
        f.Repo.ProgressWrites.Clear();

        var next = f.Vm.GetAdjacentPage(1);
        Assert.NotNull(next);
        // Walk to the last page of chapter 1, then commit the
        // cross-chapter landing.
        var layout = f.Vm.CurrentLayout!;
        f.Vm.OnTurnCommitted(layout, layout.Pages.Count - 1);
        var landing = f.Vm.GetAdjacentPage(1);
        Assert.NotNull(landing);
        Assert.Equal(1, landing!.Value.Layout.ChapterIndex);
        f.Vm.OnTurnCommitted(landing.Value.Layout, landing.Value.PageIndex);

        // Chapter change is an immediate trigger: the write lands
        // without waiting out the 500 ms merge window.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (f.Repo.ProgressWrites.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        var write = Assert.Single(f.Repo.ProgressWrites);
        Assert.Equal(1, write.ChapterIndex);
        Assert.Equal(0, write.CharOffset);
    }

    [Fact]
    public async Task SettingsChange_LandsByAnchor_TheAnchorCharIsOnTheLandingPage()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        var layout = f.Vm.CurrentLayout!;
        f.Vm.OnTurnCommitted(layout, 3);
        var anchorChar = f.Vm.CurrentCharOffset;

        await f.Vm.ApplyDisplaySettingsAsync(f.Vm.DisplaySettings with { FontSize = 24 });
        PumpToCompletion(f.Vm);

        Assert.Equal(anchorChar, f.Vm.CurrentCharOffset);
        var newLayout = f.Vm.CurrentLayout!;
        Assert.NotSame(layout, newLayout);
        var page = newLayout.Pages[f.Vm.CurrentPageIndex];
        Assert.True(page.StartOffset <= anchorChar && anchorChar <= page.EndOffset,
            $"anchor {anchorChar} not on landing page [{page.StartOffset}, {page.EndOffset}]");
    }

    [Fact]
    public async Task ThemeChange_PreservesPageIndexAndAnchor()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        var layout = f.Vm.CurrentLayout!;
        f.Vm.OnTurnCommitted(layout, 3);
        var pageBefore = f.Vm.CurrentPageIndex;
        var anchorBefore = f.Vm.CurrentCharOffset;

        await f.Vm.SetThemeAsync(ReaderTheme.NightId);
        PumpToCompletion(f.Vm);

        Assert.Equal(anchorBefore, f.Vm.CurrentCharOffset);
        Assert.Equal(pageBefore, f.Vm.CurrentPageIndex);
        Assert.NotSame(layout, f.Vm.CurrentLayout);
    }

    [Fact]
    public async Task ScrollMode_MediatesThroughTheAnchorBothWays()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        var layout = f.Vm.CurrentLayout!;
        f.Vm.OnTurnCommitted(layout, 2);
        var anchor = f.Vm.CurrentCharOffset;

        await f.Vm.SetPageModeAsync(ReaderPageMode.Scroll);
        // Stream stack coordinates (B3 fix batch): the anchor line's
        // offset is its stack Y — block start (chapter 0 leads the
        // stream: 0) + MarginTop + AbsoluteY. B2's frame dropped the
        // MarginTop and only round-tripped because a single chapter
        // made the shift constant; the stream accounts it honestly.
        var marginTop = layout.Fingerprint.Settings.MarginTop;
        var expectedY = marginTop + layout.Lines[layout.FindLineIndex(anchor)].AbsoluteY;
        Assert.Equal(expectedY, f.Vm.GetScrollOffsetForAnchor());

        // Scrolling moves the anchor to the top line; switching back
        // lands on the page containing it.
        var targetLine = layout.Lines[Math.Min(layout.Lines.Count - 1, 40)];
        f.Vm.NotifyScrolled(marginTop + targetLine.AbsoluteY);
        Assert.Equal(targetLine.CharStart, f.Vm.CurrentCharOffset);
        await f.Vm.SetPageModeAsync(ReaderPageMode.Slide);
        var page = layout.Pages[f.Vm.CurrentPageIndex];
        Assert.True(page.StartOffset <= targetLine.CharStart && targetLine.CharStart <= page.EndOffset);
    }

    [Fact]
    public async Task Bookmarks_AddListAndJump()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        var layout = f.Vm.CurrentLayout!;
        f.Vm.OnTurnCommitted(layout, 2);
        var anchor = f.Vm.CurrentCharOffset;
        await f.Vm.AddBookmarkAsync();
        var bookmark = Assert.Single(f.Vm.Bookmarks);
        Assert.Equal(anchor, bookmark.CharOffset);

        f.Vm.OnTurnCommitted(layout, 0);
        Assert.Equal(0, f.Vm.CurrentCharOffset);
        await f.Vm.JumpToBookmarkAsync(bookmark);
        PumpToCompletion(f.Vm);
        Assert.Equal(anchor, f.Vm.CurrentCharOffset);

        await f.Vm.DeleteBookmarkAsync(bookmark.Id);
        Assert.Empty(f.Vm.Bookmarks);
    }

    [Fact]
    public async Task ColdOpen_RecordsTimings()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        var timings = f.Vm.LastOpenTimings;
        Assert.NotNull(timings);
        Assert.True(timings!.TextReady <= timings.FirstPageReady);
        Assert.True(timings.FirstPageReady <= timings.ChapterComplete);
        _output.WriteLine(
            $"cold-open VM reference: t1 text ready {timings.TextReady.TotalMilliseconds:F1} ms, " +
            $"t2 first page {timings.FirstPageReady.TotalMilliseconds:F1} ms, " +
            $"t3 chapter complete {timings.ChapterComplete.TotalMilliseconds:F1} ms " +
            $"(chapter 0, {f.Texts[0].Length} chars, 390x844)");
    }

    [Fact]
    public async Task Brightness_FollowState_DisablesSlider_AndClearsOverride()
    {
        var f = await OpenAndPaginateAsync(CreateFixture());
        // Default is follow-system: no override applied, slider off.
        Assert.True(f.Vm.BrightnessFollowSystem);
        Assert.False(f.Vm.IsBrightnessSliderEnabled);
        Assert.Equal(0.38, f.Vm.BrightnessSliderOpacity);
        Assert.Null(f.Brightness.LastValue);

        await f.Vm.SetBrightnessFollowAsync(false);
        Assert.True(f.Vm.IsBrightnessSliderEnabled);
        Assert.Equal(f.Vm.BrightnessValue, f.Brightness.LastValue);

        await f.Vm.SetBrightnessValueAsync(0.4);
        Assert.Equal(0.4, f.Brightness.LastValue);

        // The ruled behavior (visual spec §1.3, ruling 2026-12-07):
        // re-enabling follow clears the override; the slider alone
        // can never exit follow mode.
        await f.Vm.SetBrightnessFollowAsync(true);
        Assert.Null(f.Brightness.LastValue);
        Assert.False(f.Vm.IsBrightnessSliderEnabled);
    }
}
