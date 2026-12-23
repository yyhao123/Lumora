using Avalonia.Media;
using Microsoft.Data.Sqlite;
using Shiguang.App.Reader;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;
using Shiguang.Core.Reader.Layout;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// B4 evidence: long-press text selection, copy and excerpts.
/// The pure layers are pinned directly — the initial-unit expansion
/// (what a long-press selects before any dragging), the handle-drag
/// arithmetic (including the role swap at a crossing), and the
/// line-table geometry (pointer X → caret and back, through the
/// real font metrics). Then the migration v7 (table, upgrade,
/// cascade), the repository round trip, and the session VM's
/// selection → excerpt → jump-back flow. Device feel (handle
/// dragging under a real finger) is the user's acceptance round.
/// </summary>
public sealed class ReaderB4SelectionTests
{
    static ReaderB4SelectionTests() => ReaderAvaloniaTestHost.EnsureInitialized();

    // ------------------------------------------------------------ unit expansion

    [Fact]
    public void Unit_CjkSegmentBetweenPunctuation()
    {
        // Pressing inside a clause selects the clause: the maximal
        // run between punctuation marks containing the pressed char.
        var text = "凡人畏惧火，所以产生了火的信仰。";
        var pressed = text.IndexOf('产');
        var (start, end) = ReaderSelectionUnit.Expand(text, pressed);
        Assert.Equal("所以产生了火的信仰", text.Substring(start, end - start));
    }

    [Fact]
    public void Unit_CjkLongSegmentIsCappedWithThePressedCharInside()
    {
        var segment = new string('汉', 40);
        var text = $"前。{segment}。后";
        var pressed = 2 + 20; // deep inside the long segment
        var (start, end) = ReaderSelectionUnit.Expand(text, pressed);
        Assert.Equal(ReaderSelectionUnit.MaxSegmentLength, end - start);
        Assert.True(start <= pressed && pressed < end, "pressed char must sit inside the window");
        Assert.True(start >= 2 && end <= 2 + 40, "window must stay inside the segment");
        // The window leads with SegmentWindowLead chars before the press.
        Assert.Equal(pressed - ReaderSelectionUnit.SegmentWindowLead, start);
    }

    [Fact]
    public void Unit_LatinWordAndDigitRun()
    {
        var text = "the quick brown fox jumps";
        var pressed = text.IndexOf('i', StringComparison.Ordinal); // inside "quick"
        var (start, end) = ReaderSelectionUnit.Expand(text, pressed);
        Assert.Equal("quick", text.Substring(start, end - start));

        var digits = "order 12345 shipped";
        var dPressed = digits.IndexOf('3');
        var (ds, de) = ReaderSelectionUnit.Expand(digits, dPressed);
        Assert.Equal("12345", digits.Substring(ds, de - ds));
    }

    [Fact]
    public void Unit_PunctuationAndWhitespaceSelectSingleChar()
    {
        var text = "你好，世界";
        var comma = text.IndexOf('，');
        var (start, end) = ReaderSelectionUnit.Expand(text, comma);
        Assert.Equal((comma, comma + 1), (start, end));

        var spaced = "a b";
        var (ss, se) = ReaderSelectionUnit.Expand(spaced, 1);
        Assert.Equal((1, 2), (ss, se));
    }

    [Fact]
    public void Unit_CaretAtTextEndSelectsTheLastUnit()
    {
        var text = "凡人畏惧火。";
        var (start, end) = ReaderSelectionUnit.Expand(text, text.Length);
        Assert.Equal((text.Length - 1, text.Length), (start, end));
    }

    [Fact]
    public void Unit_SurrogatePairCountsAsOneCharacter()
    {
        var text = "a😀b";
        var emoji = text.IndexOf("😀", StringComparison.Ordinal);
        var (start, end) = ReaderSelectionUnit.Expand(text, emoji);
        Assert.Equal("😀", text.Substring(start, end - start));
    }

    // ------------------------------------------------------------ drag math

    [Fact]
    public void DragMath_MovesTheDraggedEnd()
    {
        var range = new ReaderSelectionRange(0, 10, 20);
        var (moved, handle) = ReaderSelectionDragMath.ApplyDrag(range, ReaderSelectionHandle.End, 35);
        Assert.Equal(new ReaderSelectionRange(0, 10, 35), moved);
        Assert.Equal(ReaderSelectionHandle.End, handle);

        (moved, handle) = ReaderSelectionDragMath.ApplyDrag(range, ReaderSelectionHandle.Start, 4);
        Assert.Equal(new ReaderSelectionRange(0, 4, 20), moved);
        Assert.Equal(ReaderSelectionHandle.Start, handle);
    }

    [Fact]
    public void DragMath_CrossingSwapsTheHandleRole()
    {
        var range = new ReaderSelectionRange(0, 10, 20);
        // Dragging the START handle past the end: the span flips and
        // the pointer now holds the END handle.
        var (moved, handle) = ReaderSelectionDragMath.ApplyDrag(range, ReaderSelectionHandle.Start, 28);
        Assert.Equal(new ReaderSelectionRange(0, 20, 28), moved);
        Assert.Equal(ReaderSelectionHandle.End, handle);

        // And back: dragging that same handle left past the start
        // restores the span with the START role again.
        (moved, handle) = ReaderSelectionDragMath.ApplyDrag(moved, handle, 6);
        Assert.Equal(new ReaderSelectionRange(0, 6, 20), moved);
        Assert.Equal(ReaderSelectionHandle.Start, handle);
    }

    // ------------------------------------------------------------ geometry over a real line table

    private static ChapterLayout BuildLayout(string text)
    {
        var fingerprint = LayoutFingerprint.Capture(new ReaderLayoutSettings(), 390, 844);
        return ReaderLayoutEngine.BuildChapter(0, text, fingerprint, Brushes.Black, Brushes.Gray, false);
    }

    [Fact]
    public void Geometry_CaretRoundTripsThroughTheFontMetrics()
    {
        var text = string.Join("\n", Enumerable.Range(1, 12).Select(
            i => $"第{i}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰。"));
        using var layout = BuildLayout(text);

        foreach (var line in layout.Lines.Where(l => l.CharLength > 4).Take(6))
        {
            foreach (var offset in new[] { line.CharStart, line.CharStart + 2, line.CharStart + line.CharLength - 1, line.CharEnd })
            {
                var x = ReaderSelectionGeometry.XFromOffset(line, offset);
                var caret = ReaderSelectionGeometry.CaretFromLineX(line, x);
                Assert.Equal(offset, caret);
            }
        }
    }

    [Fact]
    public void Geometry_CaretClampsToTheLineEnds()
    {
        using var layout = BuildLayout("凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义。");
        var line = layout.Lines[0];
        Assert.Equal(line.CharStart, ReaderSelectionGeometry.CaretFromLineX(line, -50));
        Assert.Equal(line.CharEnd, ReaderSelectionGeometry.CaretFromLineX(line, 100_000));
    }

    [Fact]
    public void Geometry_PagePointFindsThePressedChar()
    {
        var text = string.Join("\n", Enumerable.Range(1, 30).Select(
            i => $"第{i}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义。"));
        using var layout = BuildLayout(text);
        var page = layout.Pages[0];
        var pageLine = page.Lines[1];
        var target = pageLine.Line.CharStart + 3;

        var x = ReaderSelectionGeometry.XFromOffset(pageLine.Line, target);
        var y = pageLine.Y + pageLine.Line.Height / 2;
        var caret = ReaderSelectionGeometry.CaretFromPagePoint(layout, 0, x, y);
        Assert.Equal(target, caret);
    }

    [Fact]
    public void Geometry_LineSpanClipsTheSelectionToEachLine()
    {
        using var layout = BuildLayout("凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰。");
        var first = layout.Lines[0];
        var second = layout.Lines[1];

        // A selection covering the whole first line and half the second.
        var spanFirst = ReaderSelectionGeometry.LineSpan(first, first.CharStart, second.CharStart + 2);
        Assert.Equal((first.CharStart, first.CharEnd), spanFirst);
        var spanSecond = ReaderSelectionGeometry.LineSpan(second, first.CharStart, second.CharStart + 2);
        Assert.Equal((second.CharStart, second.CharStart + 2), spanSecond);
        // A line outside the selection has no span.
        Assert.Null(ReaderSelectionGeometry.LineSpan(first, second.CharStart, second.CharEnd));
    }

    [Fact]
    public void Geometry_EndCaretBelongsToTheLineItTerminates()
    {
        using var layout = BuildLayout("凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰。");
        var boundary = layout.Lines[1].CharStart;
        Assert.Equal(0, ReaderSelectionGeometry.LineIndexForCaret(layout, boundary, endCaret: true));
        Assert.Equal(1, ReaderSelectionGeometry.LineIndexForCaret(layout, boundary, endCaret: false));
    }

    [Fact]
    public void Geometry_FindLineAtContentY()
    {
        using var layout = BuildLayout(string.Join("\n", Enumerable.Range(1, 10).Select(
            i => $"第{i}段：凡人畏惧火，所以产生了火的信仰。")));
        var third = layout.Lines[2];
        Assert.Equal(2, ReaderSelectionGeometry.FindLineIndexAtContentY(layout, third.AbsoluteY + 1));
        Assert.Equal(0, ReaderSelectionGeometry.FindLineIndexAtContentY(layout, -5));
    }

    // ------------------------------------------------------------ migration v7 + repository

    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"shiguang-b4-{Guid.NewGuid():N}.db");

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<string>> GetTableNamesAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    [Fact]
    public async Task Migration_FreshDatabaseLandsOnCurrentVersionWithExcerptTable()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));

        Assert.Empty(await repository.ListBooksAsync());
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)
        Assert.Contains("ReaderExcerpts", await GetTableNamesAsync(databasePath));
    }

    [Fact]
    public async Task Repository_ExcerptRoundTrip_NewestFirst()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));
        var bookId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await repository.SaveBookAsync(
            new ReaderBookRecord { Id = bookId, Title = "摘之书", Format = ReaderFormats.Txt },
            [new ReaderChapterRecord { BookId = bookId, Ordinal = 0, Title = "第一章", TitleSource = ReaderTitleSources.Toc, CharLength = 100, TextFileName = "000000.txt" }]);

        var older = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(), BookId = bookId, ChapterIndex = 0, StartOffset = 3, EndOffset = 9,
            ChapterTitle = "第一章", Text = "凡人畏惧火", PipelineVersion = TextPipeline.CurrentVersion, CreatedAt = now,
        };
        var newer = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(), BookId = bookId, ChapterIndex = 0, StartOffset = 20, EndOffset = 26,
            ChapterTitle = "第一章", Text = "圣光的信仰", PipelineVersion = TextPipeline.CurrentVersion, CreatedAt = now.AddMinutes(1),
        };
        await repository.SaveExcerptAsync(older);
        await repository.SaveExcerptAsync(newer);

        var listed = await repository.ListExcerptsAsync(bookId);
        Assert.Equal(2, listed.Count);
        Assert.Equal(newer.Id, listed[0].Id);
        Assert.Equal("圣光的信仰", listed[0].Text);
        Assert.Equal(20, listed[0].StartOffset);
        Assert.Null(listed[0].Note);

        await repository.DeleteExcerptAsync(older.Id);
        var afterDelete = await repository.ListExcerptsAsync(bookId);
        Assert.Single(afterDelete);
        Assert.Equal(newer.Id, afterDelete[0].Id);
    }

    [Fact]
    public async Task Repository_DeletingABookKeepsItsExcerptsAsOrphans()
    {
        // Re-ruled by the excerpt-diary batch (user ruling 1): B4's
        // cascade deleted excerpts with their book; once excerpts
        // live in the diary stream carrying the user's own notes,
        // deleting a book must keep them as orphans instead.
        var databasePath = NewDatabasePath();
        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));
        var bookId = Guid.NewGuid();
        await repository.SaveBookAsync(
            new ReaderBookRecord { Id = bookId, Title = "摘之书", Format = ReaderFormats.Txt },
            [new ReaderChapterRecord { BookId = bookId, Ordinal = 0, Title = "第一章", TitleSource = ReaderTitleSources.Toc, CharLength = 100, TextFileName = "000000.txt" }]);
        await repository.SaveExcerptAsync(new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(), BookId = bookId, ChapterIndex = 0, StartOffset = 0, EndOffset = 5,
            ChapterTitle = "第一章", BookTitle = "摘之书", Text = "凡人畏惧火", Note = "我的批注",
            PipelineVersion = TextPipeline.CurrentVersion,
        });
        Assert.Single(await repository.ListExcerptsAsync(bookId));

        await repository.DeleteBookAsync(bookId);

        var orphans = await repository.ListAllExcerptsAsync();
        var orphan = Assert.Single(orphans);
        Assert.False(orphan.BookExists);
        Assert.Equal("我的批注", orphan.Note);
        Assert.Equal("摘之书", orphan.BookTitle);
        // Progress and bookmarks still cascade — only excerpts were re-ruled.
        Assert.Empty(await repository.ListBookmarksAsync(bookId));
        Assert.Null(await repository.GetProgressAsync(bookId));
    }

    // ------------------------------------------------------------ session VM flow

    private sealed class Fixture
    {
        public required FakeReaderRepository Repo { get; init; }
        public required RecordingClipboardService Clipboard { get; init; }
        public required ReaderSessionViewModel Vm { get; init; }
        public required Guid BookId { get; init; }
        public required IReadOnlyList<string> Texts { get; init; }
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

    private static async Task<Fixture> OpenFixtureAsync()
    {
        var repo = new FakeReaderRepository();
        var library = new FakeReaderLibrary();
        var settings = new FakeSettingsService();
        var clipboard = new RecordingClipboardService();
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
            repo, library, settings, new FakeBrightnessService(), new FakeKeepScreenOnService(), new FakeImmersiveService(), clipboard);
        vm.SetViewport(390, 844);
        await vm.OpenBookAsync(bookId);
        var guard = 0;
        while (vm.NeedsPaginationPump && guard++ < 100_000)
        {
            vm.PumpPagination();
        }

        return new Fixture { Repo = repo, Clipboard = clipboard, Vm = vm, BookId = bookId, Texts = texts };
    }

    [Fact]
    public async Task Session_BeginSelectionExpandsToTheUnit()
    {
        var fixture = await OpenFixtureAsync();
        var text = fixture.Texts[0];
        var caret = text.IndexOf('产');
        fixture.Vm.BeginSelectionAt(0, caret);

        var selection = fixture.Vm.Selection;
        Assert.NotNull(selection);
        Assert.Equal(0, selection!.ChapterIndex);
        Assert.Equal("所以产生了火的信仰", text.Substring(selection.StartOffset, selection.Length));
        Assert.True(fixture.Vm.IsSelecting);
    }

    [Fact]
    public async Task Session_SaveExcerptPersistsTheSnapshot()
    {
        var fixture = await OpenFixtureAsync();
        var text = fixture.Texts[0];
        fixture.Vm.BeginSelectionAt(0, text.IndexOf('产'));
        var toasts = new List<string>();
        fixture.Vm.ToastRequested += toasts.Add;

        await fixture.Vm.SaveExcerptFromSelectionAsync();

        var saved = Assert.Single(fixture.Repo.Excerpts);
        Assert.Equal(fixture.BookId, saved.BookId);
        Assert.Equal("所以产生了火的信仰", saved.Text);
        Assert.Equal("第1章 风暴", saved.ChapterTitle);
        Assert.Equal(text.IndexOf("所以产生了火的信仰", StringComparison.Ordinal), saved.StartOffset);
        Assert.False(fixture.Vm.IsSelecting);
        Assert.Equal(["已存为书摘"], toasts);
        Assert.Single(fixture.Vm.Excerpts);
    }

    [Fact]
    public async Task Session_CopySelectionWritesTheClipboardAndExits()
    {
        var fixture = await OpenFixtureAsync();
        var text = fixture.Texts[0];
        fixture.Vm.BeginSelectionAt(0, text.IndexOf('产'));
        var toasts = new List<string>();
        fixture.Vm.ToastRequested += toasts.Add;

        await fixture.Vm.CopySelectionAsync();

        Assert.Equal(["所以产生了火的信仰"], fixture.Clipboard.PlainCopies);
        Assert.Empty(fixture.Clipboard.SensitiveCopies);
        Assert.False(fixture.Vm.IsSelecting);
        Assert.Equal(["已复制"], toasts);
    }

    [Fact]
    public async Task Session_JumpToExcerptLandsAndFlashesTheSpan()
    {
        var fixture = await OpenFixtureAsync();
        var text = fixture.Texts[1];
        var start = text.IndexOf("所以产生了火的信仰", StringComparison.Ordinal);
        var excerpt = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(),
            BookId = fixture.BookId,
            ChapterIndex = 1,
            StartOffset = start,
            EndOffset = start + "所以产生了火的信仰".Length,
            ChapterTitle = "第二章 风暴",
            Text = "所以产生了火的信仰",
            PipelineVersion = TextPipeline.CurrentVersion,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        fixture.Repo.Excerpts.Add(excerpt);
        fixture.Vm.OpenExcerpts();
        Assert.True(fixture.Vm.IsExcerptsOpen);

        await fixture.Vm.JumpToExcerptAsync(excerpt);

        Assert.False(fixture.Vm.IsExcerptsOpen);
        Assert.Equal(1, fixture.Vm.CurrentChapterIndex);
        Assert.Equal(start, fixture.Vm.CurrentCharOffset);
        var highlight = fixture.Vm.TransientHighlight;
        Assert.NotNull(highlight);
        Assert.Equal((1, start, start + "所以产生了火的信仰".Length),
            (highlight!.ChapterIndex, highlight.StartOffset, highlight.EndOffset));
    }

    [Fact]
    public async Task Session_JumpToExcerptWithStalePipelineVersionSearchesTheSnapshot()
    {
        var fixture = await OpenFixtureAsync();
        var text = fixture.Texts[0];
        var actualStart = text.IndexOf("所以产生了火的信仰", StringComparison.Ordinal);
        // Offsets written against an older pipeline version, and
        // WRONG for the current text: the jump must not apply them;
        // the snapshot search finds the passage instead.
        var excerpt = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(),
            BookId = fixture.BookId,
            ChapterIndex = 0,
            StartOffset = 2,
            EndOffset = 11,
            ChapterTitle = "第一章 风暴",
            Text = "所以产生了火的信仰",
            PipelineVersion = TextPipeline.CurrentVersion - 1,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await fixture.Vm.JumpToExcerptAsync(excerpt);

        Assert.Equal(actualStart, fixture.Vm.CurrentCharOffset);
        var highlight = fixture.Vm.TransientHighlight;
        Assert.NotNull(highlight);
        Assert.Equal(actualStart, highlight!.StartOffset);
    }

    [Fact]
    public async Task Session_SelectionIsTheTopmostLayer_AndExcerptsJoinTheWalk()
    {
        var fixture = await OpenFixtureAsync();
        var text = fixture.Texts[0];

        // With a selection active, the layer walk spends its first
        // step on the selection alone.
        fixture.Vm.BeginSelectionAt(0, text.IndexOf('产'));
        Assert.True(fixture.Vm.CloseTopmostLayer());
        Assert.False(fixture.Vm.IsSelecting);

        // The excerpts drawer is a layer too, below the menu sheets.
        fixture.Vm.ToggleMenu();
        fixture.Vm.OpenExcerpts();
        Assert.True(fixture.Vm.IsExcerptsOpen);
        Assert.True(fixture.Vm.CloseTopmostLayer());
        Assert.False(fixture.Vm.IsExcerptsOpen);
        Assert.True(fixture.Vm.IsMenuVisible);
    }

    [Fact]
    public async Task Session_BeginSelectionStopsAutoPlay()
    {
        var fixture = await OpenFixtureAsync();
        fixture.Vm.StartAutoPlay();
        Assert.True(fixture.Vm.IsAutoPlayRunning);

        fixture.Vm.BeginSelectionAt(0, fixture.Texts[0].IndexOf('产'));
        Assert.False(fixture.Vm.IsAutoPlayRunning);
        Assert.True(fixture.Vm.IsSelecting);
    }

    [Fact]
    public async Task Session_DeleteExcerptRemovesIt()
    {
        var fixture = await OpenFixtureAsync();
        fixture.Vm.BeginSelectionAt(0, fixture.Texts[0].IndexOf('产'));
        await fixture.Vm.SaveExcerptFromSelectionAsync();
        var saved = Assert.Single(fixture.Vm.Excerpts);

        await fixture.Vm.DeleteExcerptAsync(saved.Id);
        Assert.Empty(fixture.Vm.Excerpts);
        Assert.Empty(fixture.Repo.Excerpts);
    }
}
