using Shiguang.App.Reader;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// B3 fix batch evidence. Problem 1 (auto-scroll judder): the frame
/// clock's pure arithmetic — offsets linear in time, no step larger
/// than one frame's worth (the 50 ms timer's staircase is what the
/// device felt). Problem 2 (seamless cross-chapter flow): the stream
/// geometry (blocks, separators, locate ownership, drop/insert
/// compensation keeping visible lines stationary) and the session
/// VM's adoption behaviour on top of it — the visible chapter, the
/// top-bar title and the saved progress all follow the top line
/// across the seam, in both directions, with no chapter jump.
/// Device smoothness itself is the user's acceptance round;
/// everything decidable without a surface is pinned here.
/// </summary>
public sealed class ReaderB3FixStreamTests
{
    static ReaderB3FixStreamTests() => ReaderAvaloniaTestHost.EnsureInitialized();

    // ------------------------------------------------------------ stream geometry

    private static ReaderScrollStream ThreeChapterStream() => ReaderScrollStream.Build(
        [(10, 1000), (11, 2000), (12, 1500)], marginTop: 24, marginBottom: 24);

    [Fact]
    public void StreamGeometry_BlocksSeparatorsAndTotalHeight()
    {
        var stream = ThreeChapterStream();

        Assert.Equal(10, stream.BaseChapter);
        Assert.Equal(12, stream.TopChapter);
        Assert.Equal(3, stream.Count);
        // Block = MarginTop + content + MarginBottom; a 72-DIP
        // separator joins consecutive blocks.
        Assert.Equal(0, stream.BlockStart(10));
        Assert.Equal(24 + 1000 + 24 + 72, stream.BlockStart(11));
        Assert.Equal(1120 + 24 + 2000 + 24 + 72, stream.BlockStart(12));
        Assert.Equal(3240 + 24 + 1500 + 24, stream.TotalHeight);
        // A line's stack Y: block start + MarginTop + its AbsoluteY.
        Assert.Equal(1120 + 24 + 100, stream.LineStackY(11, 100));
        Assert.True(stream.Contains(11));
        Assert.False(stream.Contains(13));
    }

    [Fact]
    public void StreamLocate_OwnershipFollowsTheTopLine()
    {
        var stream = ThreeChapterStream();

        // Above the first line (inside the top margin): chapter 10,
        // a local Y at or below zero — the line search clamps to 0.
        var (ch, local) = stream.Locate(0);
        Assert.Equal(10, ch);
        Assert.True(local <= 0);

        // Exactly at chapter 11's first line: ownership flips.
        (ch, local) = stream.Locate(1120 + 24);
        Assert.Equal(11, ch);
        Assert.Equal(0, local);

        // One DIP earlier, in the separator under chapter 10: the
        // chapter above still owns the position, its local Y running
        // past its content end (the search clamps to its last line).
        (ch, local) = stream.Locate(1120 + 24 - 1);
        Assert.Equal(10, ch);
        Assert.Equal(1119, local);

        // The last chapter's content end, and the stream's very
        // bottom (which sits in that chapter's bottom margin, past
        // its content end — the line search clamps to the last line).
        (ch, local) = stream.Locate(stream.BlockStart(12) + 24 + 1500);
        Assert.Equal(12, ch);
        Assert.Equal(1500, local);
        (ch, local) = stream.Locate(stream.TotalHeight);
        Assert.Equal(12, ch);
        Assert.Equal(1500 + 24, local);
    }

    [Fact]
    public void StreamShift_DroppingTheTopChapterKeepsVisibleLinesStationary()
    {
        var before = ThreeChapterStream();
        var after = ReaderScrollStream.Build([(11, 2000), (12, 1500)], marginTop: 24, marginBottom: 24);

        // A line of chapter 12 at AbsoluteY 300, read at offset 3000.
        var lineStackBefore = before.LineStackY(12, 300);
        const double offsetBefore = 3000;
        var viewportBefore = lineStackBefore - offsetBefore;

        var shift = ReaderScrollStream.ShiftBetween(before, after, 12);
        Assert.Equal(-(24 + 1000 + 24 + 72), shift);

        var offsetAfter = offsetBefore + shift;
        var viewportAfter = after.LineStackY(12, 300) - offsetAfter;
        Assert.Equal(viewportBefore, viewportAfter);
    }

    [Fact]
    public void StreamShift_InsertingAbovePushesContentAndOffsetTogether()
    {
        var before = ReaderScrollStream.Build([(11, 2000), (12, 1500)], marginTop: 24, marginBottom: 24);
        var after = ThreeChapterStream();

        var shift = ReaderScrollStream.ShiftBetween(before, after, 11);
        Assert.Equal(24 + 1000 + 24 + 72, shift);
        // Chapter 11's own lines move down by the inserted block;
        // the offset follows by the same shift, so nothing the
        // reader sees moves.
        Assert.Equal(
            before.LineStackY(11, 0) + shift,
            after.LineStackY(11, 0));
    }

    [Fact]
    public void StreamBuild_RejectsEmptyAndNonContiguous()
    {
        Assert.Throws<ArgumentException>(() =>
            ReaderScrollStream.Build([], 24, 24));
        Assert.Throws<ArgumentException>(() =>
            ReaderScrollStream.Build([(0, 100), (2, 100)], 24, 24));
    }

    // ------------------------------------------------------------ frame clock

    [Fact]
    public void FrameClock_FirstStampIsZero_StallsClamp_BackwardsIsZero()
    {
        var clock = new ReaderFrameClock();
        var t0 = TimeSpan.FromSeconds(100);

        Assert.Equal(TimeSpan.Zero, clock.Advance(t0));
        Assert.Equal(TimeSpan.FromMilliseconds(16.7), clock.Advance(t0 + TimeSpan.FromMilliseconds(16.7)));
        // A 2 s stall contributes the cap, never the whole gap.
        Assert.Equal(ReaderFrameClock.MaxFrameDelta, clock.Advance(t0 + TimeSpan.FromSeconds(3)));
        // Non-monotonic stamps (clock adjustments) yield no motion.
        Assert.Equal(TimeSpan.Zero, clock.Advance(t0));

        clock.Reset();
        Assert.Equal(TimeSpan.Zero, clock.Advance(t0 + TimeSpan.FromSeconds(9)));
    }

    [Fact]
    public void FrameAdvance_OffsetIsLinearInTime_AndNoStepExceedsOneFrame()
    {
        // Irregular but realistic frame intervals (8–33 ms), the
        // shape a 60/120 Hz panel with occasional long frames makes.
        var intervalsMs = new[] { 16.7, 16.7, 8.3, 25.0, 16.7, 33.3, 16.7, 12.5, 20.8, 16.7 };
        const double velocity = 24; // the Medium tier, DIP/s
        var clock = new ReaderFrameClock();
        var stamp = TimeSpan.Zero;
        var offset = 0.0;
        var total = TimeSpan.Zero;

        clock.Advance(stamp); // prime: zero
        foreach (var ms in intervalsMs)
        {
            var interval = TimeSpan.FromMilliseconds(ms);
            stamp += interval;
            total += interval;
            var dt = clock.Advance(stamp);
            Assert.Equal(interval, dt);
            var step = velocity * dt.TotalSeconds;
            // One frame's worth at most: the step is exactly this
            // frame's interval at the tier velocity — contrast the
            // old drive, where EVERY step was a full ~50 ms worth
            // (velocity × 0.05 = 1.2 DIP at this tier) regardless of
            // when the frame actually landed.
            Assert.Equal(velocity * interval.TotalSeconds, step, precision: 10);
            Assert.True(step <= velocity * TimeSpan.FromMilliseconds(33.4).TotalSeconds,
                $"step {step} exceeded one long frame");
            offset += step;
        }

        // Linear in total elapsed time, to the digit.
        Assert.Equal(velocity * total.TotalSeconds, offset, precision: 10);
    }

    // ------------------------------------------------------------ session VM: seamless adoption

    private sealed class Fixture
    {
        public required FakeReaderRepository Repo { get; init; }
        public required ReaderSessionViewModel Vm { get; init; }
        public required Guid BookId { get; init; }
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
        var bookId = Guid.NewGuid();
        var chapters = new List<ReaderChapterRecord>();
        for (var i = 0; i < chapterCount; i++)
        {
            var text = ChapterText($"第{i + 1}章");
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
            repo, library, settings, new FakeBrightnessService(), new FakeKeepScreenOnService(), new FakeImmersiveService());
        return new Fixture { Repo = repo, Vm = vm, BookId = bookId };
    }

    private static async Task<Fixture> OpenInScrollModeAsync(Fixture fixture)
    {
        fixture.Vm.SetViewport(390, 844);
        await fixture.Vm.OpenBookAsync(fixture.BookId);
        PumpToCompletion(fixture.Vm);
        await fixture.Vm.SetPageModeAsync(ReaderPageMode.Scroll);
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
    public async Task ScrollStream_PresentsCurrentAndPrefetchedNeighbour()
    {
        var f = await OpenInScrollModeAsync(CreateFixture(chapterCount: 3));
        var presentation = f.Vm.BuildScrollPresentation();

        Assert.NotNull(presentation);
        Assert.Equal([0, 1], presentation!.Chapters.Select(c => c.ChapterIndex).ToArray());
        Assert.Equal(0, presentation.Stream.BaseChapter);
        Assert.Equal(1, presentation.Stream.TopChapter);
        // The stream does not reach the book's last chapter yet.
        Assert.False(f.Vm.ScrollStreamEndsAtBookEnd);
    }

    [Fact]
    public async Task ScrollStream_ScrollingAcrossTheSeamAdoptsTheVisibleChapter()
    {
        var f = await OpenInScrollModeAsync(CreateFixture(chapterCount: 3));
        var vm = f.Vm;
        var before = vm.BuildScrollPresentation()!;
        var chapter1 = before.Chapters.Single(c => c.ChapterIndex == 1).Layout;
        var line = chapter1.Lines[10];
        var stackY = before.Stream.LineStackY(1, line.AbsoluteY);

        // One continuous scroll sample past the seam — no chapter
        // jump, no GoToChapter: adoption is the scroll plumbing's.
        vm.NotifyScrolled(stackY);

        Assert.Equal(1, vm.CurrentChapterIndex);
        Assert.Equal(line.CharStart, vm.CurrentCharOffset);
        Assert.Equal("第2章 风暴", vm.CurrentChapterTitle);

        // Progress followed immediately (chapter change is an
        // immediate-write trigger), recorded against chapter 1 with
        // chapter 1's own offsets — never chapter 0's carried over.
        var saved = f.Repo.Progress[f.BookId];
        Assert.Equal(1, saved.ChapterIndex);
        Assert.Equal(line.CharStart, saved.CharOffset);

        // The window re-centred: chapter 2 is now presented and the
        // stream reaches the book's end.
        PumpToCompletion(vm);
        var after = vm.BuildScrollPresentation()!;
        Assert.Equal([0, 1, 2], after.Chapters.Select(c => c.ChapterIndex).ToArray());
        Assert.True(vm.ScrollStreamEndsAtBookEnd);

        // The anchor offset is expressed in the NEW stream's frame,
        // block start of chapter 1 included.
        Assert.Equal(
            after.Stream.LineStackY(1, chapter1.Lines[chapter1.FindLineIndex(line.CharStart)].AbsoluteY),
            vm.GetScrollOffsetForAnchor());
    }

    [Fact]
    public async Task ScrollStream_ScrollingBackUpAdoptsThePreviousChapter()
    {
        var f = await OpenInScrollModeAsync(CreateFixture(chapterCount: 3));
        var vm = f.Vm;
        var stream = vm.BuildScrollPresentation()!;
        var chapter1 = stream.Chapters.Single(c => c.ChapterIndex == 1).Layout;
        vm.NotifyScrolled(stream.Stream.LineStackY(1, chapter1.Lines[10].AbsoluteY));
        Assert.Equal(1, vm.CurrentChapterIndex);

        var chapter0 = stream.Chapters.Single(c => c.ChapterIndex == 0).Layout;
        var line0 = chapter0.Lines[20];
        vm.NotifyScrolled(stream.Stream.LineStackY(0, line0.AbsoluteY));

        Assert.Equal(0, vm.CurrentChapterIndex);
        Assert.Equal(line0.CharStart, vm.CurrentCharOffset);
        Assert.Equal(0, f.Repo.Progress[f.BookId].ChapterIndex);
    }

    [Fact]
    public async Task ScrollStream_SeparatorZoneStillBelongsToTheChapterAbove()
    {
        var f = await OpenInScrollModeAsync(CreateFixture(chapterCount: 3));
        var vm = f.Vm;
        var stream = vm.BuildScrollPresentation()!.Stream;
        var chapter0 = vm.BuildScrollPresentation()!.Chapters.Single(c => c.ChapterIndex == 0).Layout;

        // A sample inside the separator under chapter 0 (below its
        // last line, above chapter 1's first line): still chapter
        // 0's position, clamped to its last line — the seam does not
        // flip the chapter early.
        var separatorY = stream.BlockStart(1) - 10;
        vm.NotifyScrolled(separatorY);

        Assert.Equal(0, vm.CurrentChapterIndex);
        Assert.Equal(chapter0.Lines[^1].CharStart, vm.CurrentCharOffset);
    }

    [Fact]
    public async Task ScrollStream_LastChapterPresentedMeansBookEnd()
    {
        var f = await OpenInScrollModeAsync(CreateFixture(chapterCount: 2));
        // A two-chapter book: the prefetch presents the final
        // chapter from the start, so the stream already ends the
        // book (auto-scroll's bottom stop condition).
        Assert.True(f.Vm.ScrollStreamEndsAtBookEnd);
    }
}
