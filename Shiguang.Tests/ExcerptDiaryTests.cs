using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Excerpt-diary batch （书摘进日记流）: migration v8 (BookTitle
/// snapshot + backfill, NoteUpdatedAt), the re-ruled book-delete
/// behaviour (excerpts survive as orphans), the cross-book query,
/// the stream merge (same-day interleaving, month counts, tag-filter
/// exclusion), the detail page's note save discipline (debounce /
/// flush / cap), the orphan jump gate, and the shell's jump
/// coordination. Repository tests run against real SQLite files,
/// mirroring the B4 excerpt tests.
/// </summary>
public sealed class ExcerptDiaryTests
{
    // ------------------------------------------------------------ migration v8 + repository

    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"shiguang-excerpt-diary-{Guid.NewGuid():N}.db");

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static ReaderBookRecord Book(Guid id, string title) => new()
    {
        Id = id,
        Title = title,
        Format = ReaderFormats.Txt,
    };

    private static ReaderChapterRecord Chapter(Guid bookId) => new()
    {
        BookId = bookId,
        Ordinal = 0,
        Title = "第一章",
        TitleSource = ReaderTitleSources.Toc,
        CharLength = 100,
        TextFileName = "000000.txt",
    };

    private static ReaderExcerptRecord Excerpt(Guid bookId, string text, DateTimeOffset createdAt, string bookTitle = "") => new()
    {
        Id = Guid.NewGuid(),
        BookId = bookId,
        ChapterIndex = 0,
        StartOffset = 0,
        EndOffset = text.Length,
        ChapterTitle = "第一章",
        BookTitle = bookTitle,
        Text = text,
        PipelineVersion = TextPipeline.CurrentVersion,
        CreatedAt = createdAt,
    };

    [Fact]
    public async Task Migration_V8FromV7Database_BackfillsBookTitle_OrphanStaysEmpty()
    {
        var databasePath = NewDatabasePath();
        var bookId = Guid.NewGuid();
        var orphanBookId = Guid.NewGuid();

        // Build a v7-shaped database by hand: excerpt table WITHOUT
        // the v8 columns, user_version stamped 7.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE ReaderBooks (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Author TEXT NOT NULL,
                    Format TEXT NOT NULL,
                    SourceFileName TEXT NOT NULL,
                    OriginalFileName TEXT NOT NULL,
                    SourceBytes INTEGER NOT NULL,
                    EncodingName TEXT NULL,
                    TextPipelineVersion INTEGER NOT NULL,
                    MergeHardLineBreaks INTEGER NOT NULL DEFAULT 1,
                    TotalChars INTEGER NOT NULL,
                    ChapterCount INTEGER NOT NULL,
                    TilingExact INTEGER NOT NULL DEFAULT 1,
                    TocEntryCount INTEGER NULL,
                    TocMatchedCount INTEGER NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    LastReadAt TEXT NULL
                );
                CREATE TABLE ReaderExcerpts (
                    Id TEXT NOT NULL PRIMARY KEY,
                    BookId TEXT NOT NULL,
                    ChapterIndex INTEGER NOT NULL,
                    StartOffset INTEGER NOT NULL,
                    EndOffset INTEGER NOT NULL,
                    ChapterTitle TEXT NOT NULL,
                    Text TEXT NOT NULL,
                    Note TEXT NULL,
                    PipelineVersion INTEGER NOT NULL,
                    CreatedAt TEXT NOT NULL
                );
                PRAGMA user_version = 7;
                """;
            await command.ExecuteNonQueryAsync();

            await using var insertBook = connection.CreateCommand();
            insertBook.CommandText = """
                INSERT INTO ReaderBooks (Id, Title, Author, Format, SourceFileName, OriginalFileName, SourceBytes,
                    TextPipelineVersion, TotalChars, ChapterCount, CreatedAt, UpdatedAt)
                VALUES ($id, '旧书', '', 'txt', 'a.txt', 'a.txt', 10, 1, 100, 1, '2026-01-01T00:00:00+00:00', '2026-01-01T00:00:00+00:00');
                """;
            insertBook.Parameters.AddWithValue("$id", bookId.ToString());
            await insertBook.ExecuteNonQueryAsync();

            foreach (var (id, owner, text) in new[]
            {
                (Guid.NewGuid(), bookId, "有书的摘录"),
                (Guid.NewGuid(), orphanBookId, "无书的摘录"),
            })
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO ReaderExcerpts (Id, BookId, ChapterIndex, StartOffset, EndOffset, ChapterTitle, Text, Note, PipelineVersion, CreatedAt)
                    VALUES ($id, $bookId, 0, 0, 5, '第一章', $text, NULL, 1, '2026-01-02T00:00:00+00:00');
                    """;
                insert.Parameters.AddWithValue("$id", id.ToString());
                insert.Parameters.AddWithValue("$bookId", owner.ToString());
                insert.Parameters.AddWithValue("$text", text);
                await insert.ExecuteNonQueryAsync();
            }
        }

        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));
        var all = await repository.ListAllExcerptsAsync();

        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)
        Assert.Equal(2, all.Count);
        var withBook = Assert.Single(all, excerpt => excerpt.Text == "有书的摘录");
        Assert.Equal("旧书", withBook.BookTitle);
        Assert.True(withBook.BookExists);
        var orphan = Assert.Single(all, excerpt => excerpt.Text == "无书的摘录");
        Assert.Equal(string.Empty, orphan.BookTitle);
        Assert.False(orphan.BookExists);
    }

    [Fact]
    public async Task Repository_ListAllExcerpts_CrossBookNewestFirst_WithNoteRoundTrip()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));
        var bookA = Guid.NewGuid();
        var bookB = Guid.NewGuid();
        await repository.SaveBookAsync(Book(bookA, "甲书"), [Chapter(bookA)]);
        await repository.SaveBookAsync(Book(bookB, "乙书"), [Chapter(bookB)]);

        var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var first = Excerpt(bookA, "甲书摘录一", now, "甲书");
        var second = Excerpt(bookB, "乙书摘录", now.AddMinutes(5), "乙书");
        var third = Excerpt(bookA, "甲书摘录二", now.AddMinutes(10), "甲书");
        await repository.SaveExcerptAsync(first);
        await repository.SaveExcerptAsync(second);
        await repository.SaveExcerptAsync(third);

        var all = await repository.ListAllExcerptsAsync();
        Assert.Equal(new[] { third.Id, second.Id, first.Id }, all.Select(excerpt => excerpt.Id).ToArray());
        Assert.All(all, excerpt => Assert.True(excerpt.BookExists));

        // Note + NoteUpdatedAt round-trip through the upsert.
        var noted = await repository.ListExcerptsAsync(bookA);
        var target = noted.Single(excerpt => excerpt.Id == first.Id);
        target.Note = "读后感";
        target.NoteUpdatedAt = now.AddHours(1);
        await repository.SaveExcerptAsync(target);

        var reloaded = Assert.Single(await repository.ListAllExcerptsAsync(), excerpt => excerpt.Id == first.Id);
        Assert.Equal("读后感", reloaded.Note);
        Assert.Equal(now.AddHours(1), reloaded.NoteUpdatedAt);
    }

    // ------------------------------------------------------------ stream merge (pure logic)

    private static DiaryEntry Entry(string title, DateTimeOffset updatedAt)
    {
        return new DiaryEntry
        {
            Title = title,
            Content = $"<p>{title}正文</p>",
            DiaryDate = DateOnly.FromDateTime(updatedAt.LocalDateTime),
            CreatedAt = updatedAt,
            UpdatedAt = updatedAt,
        };
    }

    [Fact]
    public void Merger_SameDayInterleavesEntriesAndExcerptsByTimestamp()
    {
        var day = new DateOnly(2026, 12, 7);
        var t1 = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        var t2 = t1.AddHours(1);
        var t3 = t1.AddHours(2);

        var diaryDay = new MobileTimelineDayViewModel(day,
        [
            new MobileEntryCardViewModel(Entry("早", t1)),
            new MobileEntryCardViewModel(Entry("晚", t3)),
        ]);
        // The day VM sorts its own entries newest-first only through
        // the merged Items; Entries keeps construction order.
        var merged = DiaryStreamMerger.Merge([diaryDay], [Excerpt(Guid.NewGuid(), "中段摘录", t2, "某书")]);

        var single = Assert.Single(merged);
        Assert.Equal(3, single.Items.Count);
        Assert.IsType<MobileEntryCardViewModel>(single.Items[0]);
        Assert.IsType<MobileExcerptCardViewModel>(single.Items[1]);
        Assert.IsType<MobileEntryCardViewModel>(single.Items[2]);
        Assert.Equal("中段摘录", ((MobileExcerptCardViewModel)single.Items[1]).QuoteText);
    }

    [Fact]
    public void Merger_ExcerptOnlyDayAppears_AndMonthCountsStaySplit()
    {
        var excerptDay = new DateOnly(2026, 12, 5);
        var created = new DateTimeOffset(2026, 12, 5, 21, 30, 0, TimeSpan.Zero);
        var merged = DiaryStreamMerger.Merge([], [Excerpt(Guid.NewGuid(), "只有摘录的一天", created, "某书")]);

        var day = Assert.Single(merged);
        Assert.Equal(excerptDay, day.Date);
        Assert.Empty(day.Entries);
        Assert.Single(day.Excerpts);

        var months = MobileDiaryViewModel.GroupDaysIntoMonths(merged);
        var month = Assert.Single(months);
        Assert.Equal(0, month.EntryCount);
        Assert.Equal(1, month.ExcerptCount);
        Assert.Equal("2026年12月（0篇 · 1条书摘）", month.HeaderText);
    }

    [Fact]
    public void Merger_MonthWithoutExcerpts_KeepsPlainHeader()
    {
        var day = new DateOnly(2026, 12, 7);
        var t = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        var diaryDay = new MobileTimelineDayViewModel(day, [new MobileEntryCardViewModel(Entry("一篇", t))]);

        var months = MobileDiaryViewModel.GroupDaysIntoMonths(DiaryStreamMerger.Merge([diaryDay], []));
        var month = Assert.Single(months);
        Assert.Equal(1, month.EntryCount);
        Assert.Equal(0, month.ExcerptCount);
        Assert.Equal("2026年12月（1篇）", month.HeaderText);
    }

    [Fact]
    public void ExcerptCard_EmptyBookTitleSnapshot_RendersYiming()
    {
        var card = new MobileExcerptCardViewModel(Excerpt(Guid.NewGuid(), "佚名摘录", DateTimeOffset.UtcNow));
        Assert.StartsWith("《佚名》", card.SourceText);

        var named = new MobileExcerptCardViewModel(Excerpt(Guid.NewGuid(), "有名摘录", DateTimeOffset.UtcNow, "黎明之剑"));
        Assert.StartsWith("《黎明之剑》 · 第一章", named.SourceText);
    }

    // ------------------------------------------------------------ diary VM: stream + tag filter

    private static MobileDiaryViewModel CreateDiary(FakeReaderRepository readerRepository, FakeTagRepository tagRepository)
    {
        var diaryRepository = new FakeDiaryRepository();
        return new MobileDiaryViewModel(
            new DiaryListViewModel(diaryRepository),
            new TimelinePanelViewModel(new FakeTimelineService()),
            new StatisticsPanelViewModel(new FakeStatisticsService()),
            diaryRepository,
            new FakeAttachmentRepository(),
            tagRepository,
            readerRepository,
            new RecordingClipboardService());
    }

    [Fact]
    public async Task DiaryStream_RefreshMergesExcerpts_TagFilterExcludesThem()
    {
        var readerRepository = new FakeReaderRepository();
        readerRepository.Excerpts.Add(Excerpt(Guid.NewGuid(), "流里的摘录", DateTimeOffset.UtcNow, "某书"));
        var tagRepository = new FakeTagRepository();
        var diary = CreateDiary(readerRepository, tagRepository);

        await diary.RefreshDiaryAsync();
        var month = Assert.Single(diary.DiaryMonths);
        Assert.Equal(1, month.ExcerptCount);
        var day = Assert.Single(month.Days);
        Assert.Single(day.Excerpts);

        // Activating a tag filter switches the stream to the diary
        // list pipeline — excerpts (which carry no tags) disappear.
        var tag = new DiaryTag { Name = "工作" };
        tagRepository.Tags.Add(tag);
        await diary.OpenTagSheetCommand.ExecuteAsync(null);
        var option = diary.TagOptions.Single(candidate => candidate.Id == tag.Id);
        await diary.SelectTagCommand.ExecuteAsync(option);

        Assert.True(diary.HasTagFilter);
        Assert.All(diary.DiaryMonths, m => Assert.Equal(0, m.ExcerptCount));
    }

    // ------------------------------------------------------------ excerpt actions sheet

    [Fact]
    public async Task Actions_DeleteNeedsConfirm_ThenDeletesAndRaisesMutated()
    {
        var readerRepository = new FakeReaderRepository();
        var excerpt = Excerpt(Guid.NewGuid(), "待删摘录", DateTimeOffset.UtcNow, "某书");
        readerRepository.Excerpts.Add(excerpt);
        var actions = new MobileExcerptActionsViewModel(readerRepository, new RecordingClipboardService());
        var mutated = false;
        actions.Mutated += () =>
        {
            mutated = true;
            return Task.CompletedTask;
        };

        var card = new MobileExcerptCardViewModel(excerpt);
        actions.OpenSheetCommand.Execute(card);
        Assert.True(actions.IsSheetOpen);
        Assert.False(actions.IsConfirmingDelete);

        actions.RequestDeleteCommand.Execute(null);
        Assert.True(actions.IsConfirmingDelete);
        Assert.Single(readerRepository.Excerpts);

        await actions.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Empty(readerRepository.Excerpts);
        Assert.True(mutated);
        Assert.False(actions.IsSheetOpen);
    }

    [Fact]
    public async Task Actions_CopyQuote_UsesPlainClipboard_AndSuppressionConsumesOnce()
    {
        var readerRepository = new FakeReaderRepository();
        var clipboard = new RecordingClipboardService();
        var excerpt = Excerpt(Guid.NewGuid(), "要复制的引文", DateTimeOffset.UtcNow, "某书");
        var actions = new MobileExcerptActionsViewModel(readerRepository, clipboard);
        actions.OpenSheetCommand.Execute(new MobileExcerptCardViewModel(excerpt));

        await actions.CopyQuoteCommand.ExecuteAsync(null);
        Assert.Equal(["要复制的引文"], clipboard.PlainCopies);
        Assert.Empty(clipboard.SensitiveCopies);
        Assert.False(actions.IsSheetOpen);

        actions.SuppressNextOpen(excerpt.Id);
        Assert.True(actions.TryConsumeSuppression(excerpt.Id));
        Assert.False(actions.TryConsumeSuppression(excerpt.Id));
    }

    [Fact]
    public void Actions_Suppression_LivesForTheMenuSession_AndDiesWhenTheSheetCloses()
    {
        var readerRepository = new FakeReaderRepository();
        var clipboard = new RecordingClipboardService();
        var excerpt = Excerpt(Guid.NewGuid(), "会话抑制引文", DateTimeOffset.UtcNow, "某书");
        var actions = new MobileExcerptActionsViewModel(readerRepository, clipboard);
        var card = new MobileExcerptCardViewModel(excerpt);

        // Same session contract as the diary card actions: arming
        // then opening keeps the suppression for the release click
        // (no wall-clock window), and a sheet that closes without
        // the click ever arriving takes the suppression with it.
        actions.SuppressNextOpen(excerpt.Id);
        actions.OpenSheetCommand.Execute(card);
        Assert.True(actions.IsSheetOpen);
        Assert.True(actions.TryConsumeSuppression(excerpt.Id));

        actions.SuppressNextOpen(excerpt.Id);
        actions.OpenSheetCommand.Execute(card);
        actions.CloseExcerptSheetCommand.Execute(null);
        Assert.False(actions.IsSheetOpen);
        Assert.False(actions.TryConsumeSuppression(excerpt.Id));
    }

    // ------------------------------------------------------------ detail page: note discipline + jump gate

    private static MobileExcerptDetailViewModel CreateDetail(
        FakeReaderRepository readerRepository,
        RecordingClipboardService? clipboard = null,
        TimeSpan? debounce = null)
    {
        return new MobileExcerptDetailViewModel(
            readerRepository,
            clipboard ?? new RecordingClipboardService(),
            debounce ?? TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task Detail_NoteDebounceSavesWithTimestamp()
    {
        var readerRepository = new FakeReaderRepository();
        var excerpt = Excerpt(Guid.NewGuid(), "引文", DateTimeOffset.UtcNow, "某书");
        readerRepository.Excerpts.Add(excerpt);
        var detail = CreateDetail(readerRepository);
        detail.Load(excerpt);

        detail.NoteText = "这是我的批注";
        await MobileShellFixture.WaitUntilAsync(
            () => readerRepository.Excerpts.Single().Note == "这是我的批注", "the debounced note save");
        Assert.NotNull(readerRepository.Excerpts.Single().NoteUpdatedAt);
        Assert.Equal("批注已保存", detail.NoteStatusText);
    }

    [Fact]
    public async Task Detail_FlushOnCloseSavesImmediately()
    {
        var readerRepository = new FakeReaderRepository();
        var excerpt = Excerpt(Guid.NewGuid(), "引文", DateTimeOffset.UtcNow, "某书");
        readerRepository.Excerpts.Add(excerpt);
        var detail = CreateDetail(readerRepository, debounce: TimeSpan.FromSeconds(30));
        detail.Load(excerpt);

        detail.NoteText = "离页前写完";
        Assert.Null(readerRepository.Excerpts.Single().Note);
        await detail.FlushNoteAsync();
        Assert.Equal("离页前写完", readerRepository.Excerpts.Single().Note);
    }

    [Fact]
    public async Task Detail_NoteOverCapIsTruncatedWithToast()
    {
        var readerRepository = new FakeReaderRepository();
        var excerpt = Excerpt(Guid.NewGuid(), "引文", DateTimeOffset.UtcNow, "某书");
        readerRepository.Excerpts.Add(excerpt);
        var detail = CreateDetail(readerRepository);
        var toasts = new List<string>();
        detail.ToastRequested += toasts.Add;
        detail.Load(excerpt);

        detail.NoteText = new string('注', MobileExcerptDetailViewModel.MaxNoteLength + 100);
        await detail.SaveNoteAsync();

        Assert.Equal(MobileExcerptDetailViewModel.MaxNoteLength, readerRepository.Excerpts.Single().Note!.Length);
        Assert.Contains(toasts, toast => toast.Contains("上限"));
    }

    [Fact]
    public void Detail_OrphanCannotJump_LiveExcerptRaisesJump()
    {
        var readerRepository = new FakeReaderRepository();
        var detail = CreateDetail(readerRepository);
        ReaderExcerptRecord? jumped = null;
        detail.JumpRequested += record => jumped = record;

        var orphan = Excerpt(Guid.NewGuid(), "孤儿引文", DateTimeOffset.UtcNow, "佚名之书");
        orphan.BookExists = false;
        detail.Load(orphan);
        Assert.False(detail.CanJump);
        Assert.True(detail.ShowBookDeleted);
        detail.JumpToSourceCommand.Execute(null);
        Assert.Null(jumped);

        var live = Excerpt(Guid.NewGuid(), "活引文", DateTimeOffset.UtcNow, "某书");
        detail.Load(live);
        Assert.True(detail.CanJump);
        Assert.False(detail.ShowBookDeleted);
        detail.JumpToSourceCommand.Execute(null);
        Assert.Same(live, jumped);
    }

    // ------------------------------------------------------------ shell coordination

    [Fact]
    public async Task Shell_JumpFromExcerptDetail_OpensBookAndLandsOnExcerpt()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(3);
        var excerpt = new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(),
            BookId = bookId,
            ChapterIndex = 1,
            StartOffset = 3,
            EndOffset = 9,
            ChapterTitle = "第2章 风暴",
            BookTitle = "测试之书",
            Text = "第2章正文",
            PipelineVersion = TextPipeline.CurrentVersion,
            CreatedAt = DateTimeOffset.UtcNow,
            BookExists = true,
        };
        fixture.ReaderRepository.Excerpts.Add(excerpt);

        fixture.Shell.OpenExcerptDetailCommand.Execute(new MobileExcerptCardViewModel(excerpt));
        Assert.True(fixture.Shell.IsExcerptDetailOpen);

        fixture.Shell.ExcerptDetail.JumpToSourceCommand.Execute(null);
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Session.IsBookOpen && fixture.Shell.IsReadingOpen, "the jump to open the book");
        await MobileShellFixture.WaitUntilAsync(
            () => fixture.Session.TransientHighlight is not null, "the jump to land with the transient highlight");

        Assert.False(fixture.Shell.IsExcerptDetailOpen);
        Assert.Equal(1, fixture.Session.CurrentChapterIndex);
        Assert.Equal(1, fixture.Session.TransientHighlight!.ChapterIndex);
    }

    [Fact]
    public async Task Shell_CloseExcerptDetail_FlushesNoteAndRefreshesStream()
    {
        var fixture = MobileShellFixture.Create();
        var bookId = fixture.SeedBook(1);
        var excerpt = Excerpt(bookId, "壳层引文", DateTimeOffset.UtcNow, "测试之书");
        fixture.ReaderRepository.Excerpts.Add(excerpt);

        fixture.Shell.OpenExcerptDetailCommand.Execute(new MobileExcerptCardViewModel(excerpt));
        Assert.True(fixture.Shell.IsExcerptDetailOpen);

        fixture.Shell.ExcerptDetail.NoteText = "在详情页写的批注";
        await fixture.Shell.CloseExcerptDetailCommand.ExecuteAsync(null);

        Assert.False(fixture.Shell.IsExcerptDetailOpen);
        Assert.Equal("在详情页写的批注", fixture.ReaderRepository.Excerpts.Single().Note);
        // The refreshed stream shows the note preview on the card.
        var day = Assert.Single(Assert.Single(fixture.Shell.Diary.DiaryMonths).Days);
        var card = Assert.Single(day.Excerpts);
        Assert.True(card.HasNote);
        Assert.Contains("在详情页写的批注", card.NotePreviewText);
    }
}
