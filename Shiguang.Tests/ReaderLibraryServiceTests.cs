using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Infrastructure.Reader;

namespace Shiguang.Tests;

/// <summary>
/// The library service end to end: staged import lands the book row,
/// the chapter index and the per-chapter files; re-identify resets
/// anchors (ruling 4.2); reprocess relocates them; delete removes
/// rows AND files (direct delete, no recycle bin).
/// </summary>
public sealed class ReaderLibraryServiceTests
{
    static ReaderLibraryServiceTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private sealed class Fixture : IDisposable
    {
        public Fixture()
        {
            DirectoryInfo = Directory.CreateTempSubdirectory("shiguang-reader-library-");
            Options = new StorageOptions(Path.Combine(DirectoryInfo.FullName, "shiguang.db"));
            Repository = new SqliteReaderRepository(Options);
            Service = new ReaderLibraryService(Repository, Options);
        }

        public DirectoryInfo DirectoryInfo { get; }

        public StorageOptions Options { get; }

        public SqliteReaderRepository Repository { get; }

        public ReaderLibraryService Service { get; }

        public string LibraryDirectory => Path.Combine(DirectoryInfo.FullName, "ReaderBooks");

        public void Dispose()
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = Options.DatabasePath }.ToString());
            SqliteConnection.ClearPool(connection);
            DirectoryInfo.Delete(recursive: true);
        }
    }

    private static string GbkBookText()
    {
        var builder = new StringBuilder();
        builder.Append("第一章 开始\n");
        builder.Append("　　他推开门，走了进去，屋里很暗。\n");
        builder.Append("　　第二天一早，他就出门了。\n");
        builder.Append("第二章 继续\n");
        builder.Append("　　故事继续向前发展，没有停下的意思。\n");
        return builder.ToString();
    }

    private static async Task<ReaderBookRecord> ImportGbkBookAsync(Fixture fixture)
    {
        var bytes = Encoding.GetEncoding("GBK").GetBytes(GbkBookText());
        var staged = await fixture.Service.StagePickedFileAsync("测试书.txt", bytes);
        return await fixture.Service.ImportAsync(staged, "测试书.txt", new ReaderImportOptions());
    }

    [Fact]
    public async Task Import_TxtBook_LandsRowIndexAndChapterFiles()
    {
        using var fixture = new Fixture();
        var book = await ImportGbkBookAsync(fixture);

        Assert.Equal("测试书", book.Title);
        Assert.Equal(ReaderFormats.Txt, book.Format);
        Assert.Equal("gbk", book.EncodingName);
        Assert.Equal(2, book.ChapterCount);
        Assert.True(book.TilingExact);
        Assert.Equal(TextPipeline.CurrentVersion, book.TextPipelineVersion);

        var chapters = await fixture.Repository.GetChaptersAsync(book.Id);
        Assert.Equal(2, chapters.Count);
        Assert.Equal("第一章 开始", chapters[0].Title);
        Assert.Equal(ReaderTitleSources.Heading, chapters[0].TitleSource);

        var bookDirectory = Path.Combine(fixture.LibraryDirectory, book.Id.ToString("N"));
        Assert.True(File.Exists(Path.Combine(bookDirectory, "source.txt")));
        Assert.True(File.Exists(Path.Combine(bookDirectory, "chapters", "000000.txt")));
        Assert.True(File.Exists(Path.Combine(bookDirectory, "chapters", "000001.txt")));

        var text = await fixture.Service.ReadChapterTextAsync(book.Id, 0);
        Assert.Contains("他推开门", text);
    }

    [Fact]
    public async Task Analyze_ReportsDetectionWithoutStoring()
    {
        using var fixture = new Fixture();
        var bytes = Encoding.GetEncoding("GBK").GetBytes(GbkBookText());
        var staged = await fixture.Service.StagePickedFileAsync("测试书.txt", bytes);

        var preview = await fixture.Service.AnalyzeAsync(staged, new ReaderImportOptions());
        Assert.Equal("gbk", preview.DetectedEncodingName);
        Assert.Equal(2, preview.ChapterCount);
        Assert.True(preview.TilingExact);
        Assert.Empty(await fixture.Repository.ListBooksAsync());

        await fixture.Service.DiscardStagedFileAsync(staged);
        Assert.False(File.Exists(staged));
    }

    [Fact]
    public async Task UnsupportedFormat_IsRejectedAtStaging()
    {
        using var fixture = new Fixture();
        var exception = await Assert.ThrowsAsync<ReaderImportException>(() =>
            fixture.Service.StagePickedFileAsync("book.mobi", [1, 2, 3]));
        Assert.Contains("只支持", exception.Message);
    }

    [Fact]
    public async Task Reidentify_WrongThenRightEncoding_ResetsProgressAndBookmarks()
    {
        using var fixture = new Fixture();
        // Import a UTF-8 book FORCED to GBK: mojibake, headings lost.
        var utf8Bytes = new UTF8Encoding(false).GetBytes(GbkBookText());
        var staged = await fixture.Service.StagePickedFileAsync("认错的书.txt", utf8Bytes);
        var book = await fixture.Service.ImportAsync(staged, "认错的书.txt",
            new ReaderImportOptions { EncodingOverride = "gbk" });
        Assert.Equal("gbk", book.EncodingName);

        await fixture.Repository.SaveProgressAsync(new ReaderProgressRecord
        {
            BookId = book.Id,
            ChapterIndex = 0,
            CharOffset = 3,
            ChapterTitle = "乱码标题",
            AnchorContext = "乱码上下文",
            PipelineVersion = TextPipeline.CurrentVersion,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await fixture.Repository.SaveBookmarkAsync(new ReaderBookmarkRecord
        {
            BookId = book.Id,
            ChapterIndex = 0,
            CharOffset = 1,
            ChapterTitle = "乱码标题",
            AnchorContext = "乱码",
            PipelineVersion = TextPipeline.CurrentVersion,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var fixed_ = await fixture.Service.ReidentifyEncodingAsync(book.Id, "utf-8");
        Assert.Equal("utf-8", fixed_.EncodingName);
        Assert.Equal(2, fixed_.ChapterCount);

        // Ruling 4.2: positions under the wrong encoding are garbage.
        Assert.Null(await fixture.Repository.GetProgressAsync(book.Id));
        Assert.Empty(await fixture.Repository.ListBookmarksAsync(book.Id));

        var chapters = await fixture.Repository.GetChaptersAsync(book.Id);
        Assert.Equal("第一章 开始", chapters[0].Title);
    }

    [Fact]
    public async Task Reprocess_RelocatesProgressInsteadOfCopyingOffsets()
    {
        using var fixture = new Fixture();
        var book = await ImportGbkBookAsync(fixture);
        var chapterText = await fixture.Service.ReadChapterTextAsync(book.Id, 0);
        var anchor = ReaderAnchor.Capture(
            0, chapterText.IndexOf("第二天", StringComparison.Ordinal), "第一章 开始", chapterText, TextPipeline.CurrentVersion);
        await fixture.Repository.SaveProgressAsync(new ReaderProgressRecord
        {
            BookId = book.Id,
            ChapterIndex = anchor.ChapterIndex,
            CharOffset = anchor.CharOffset,
            ChapterTitle = anchor.ChapterTitle,
            AnchorContext = anchor.AnchorContext,
            PipelineVersion = anchor.PipelineVersion,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        var reprocessed = await fixture.Service.ReprocessAsync(book.Id);
        Assert.Equal(TextPipeline.CurrentVersion, reprocessed.TextPipelineVersion);

        var progress = await fixture.Repository.GetProgressAsync(book.Id);
        Assert.NotNull(progress);
        Assert.Equal(0, progress.ChapterIndex);
        var newText = await fixture.Service.ReadChapterTextAsync(book.Id, 0);
        Assert.Equal(newText.IndexOf("第二天", StringComparison.Ordinal), progress.CharOffset);
    }

    [Fact]
    public async Task Delete_RemovesRowsAndDirectory()
    {
        using var fixture = new Fixture();
        var book = await ImportGbkBookAsync(fixture);
        var bookDirectory = Path.Combine(fixture.LibraryDirectory, book.Id.ToString("N"));
        Assert.True(Directory.Exists(bookDirectory));

        await fixture.Service.DeleteBookAsync(book.Id);

        Assert.Null(await fixture.Repository.GetBookAsync(book.Id));
        Assert.Empty(await fixture.Repository.GetChaptersAsync(book.Id));
        Assert.False(Directory.Exists(bookDirectory));
    }

    [Fact]
    public async Task Repository_ProgressAndBookmarkRoundTrip()
    {
        using var fixture = new Fixture();
        var book = await ImportGbkBookAsync(fixture);

        await fixture.Repository.SaveBookmarkAsync(new ReaderBookmarkRecord
        {
            BookId = book.Id,
            ChapterIndex = 1,
            CharOffset = 5,
            ChapterTitle = "第二章 继续",
            AnchorContext = "故事继续向前",
            PipelineVersion = 1,
            CreatedAt = DateTimeOffset.UtcNow,
        });

        var bookmarks = await fixture.Repository.ListBookmarksAsync(book.Id);
        var bookmark = Assert.Single(bookmarks);
        Assert.Equal("第二章 继续", bookmark.ChapterTitle);

        await fixture.Repository.DeleteBookmarkAsync(bookmark.Id);
        Assert.Empty(await fixture.Repository.ListBookmarksAsync(book.Id));
    }

    [Fact]
    public void RetainedChapterMetadata_CarriesNoText()
    {
        // Review M1: once a chapter is written to disk the service may
        // retain only its metadata — the retained shape must not even
        // have a member that could hold the chapter text, so a
        // whole-book residency cannot creep back in unnoticed.
        Assert.Null(typeof(ReaderChapterMetadata).GetProperty("Text"));

        var draft = new ReaderChapterDraft(
            "第一章", ReaderTitleSources.Heading, "正文内容",
            new Dictionary<string, int> { ["images/a.png"] = 2 });
        var metadata = ReaderChapterMetadata.FromDraft(draft);
        Assert.Equal("第一章", metadata.Title);
        Assert.Equal(ReaderTitleSources.Heading, metadata.TitleSource);
        Assert.Equal(draft.Text.Length, metadata.CharLength);
        Assert.Equal(2, metadata.ImageCount);
    }

    [Fact]
    public async Task Import_ChapterIndexLengthsMatchPersistedTexts()
    {
        // The index rows are built from the retained metadata, so
        // their lengths must match the chapter files actually written.
        using var fixture = new Fixture();
        var book = await ImportGbkBookAsync(fixture);

        var chapters = await fixture.Repository.GetChaptersAsync(book.Id);
        Assert.Equal(2, chapters.Count);
        foreach (var chapter in chapters)
        {
            var text = await fixture.Service.ReadChapterTextAsync(book.Id, chapter.Ordinal);
            Assert.Equal(text.Length, chapter.CharLength);
        }
    }

    [Fact]
    public async Task Import_EpubWithoutToc_SourceFileBytesUnchanged()
    {
        using var fixture = new Fixture();
        // A TOC-less EPUB makes the extractor patch a throwaway copy
        // (empty-NCX injection, review condition 3). The stored source
        // must stay byte-exact — pinned by hash, not by code reading.
        var corpusBook = ReaderCorpus.EpubBooks().Single(book => book.Name == "epub-headings-no-toc");
        var originalPath = Path.Combine(fixture.DirectoryInfo.FullName, corpusBook.FileName);
        corpusBook.Write(originalPath);
        var originalBytes = await File.ReadAllBytesAsync(originalPath);
        var expectedHash = SHA256.HashData(originalBytes);

        var staged = await fixture.Service.StagePickedFileAsync(corpusBook.FileName, originalBytes);
        var book = await fixture.Service.ImportAsync(staged, corpusBook.FileName, new ReaderImportOptions());
        Assert.Equal(3, book.ChapterCount);

        var storedSource = Path.Combine(fixture.LibraryDirectory, book.Id.ToString("N"), "source.epub");
        var actualHash = SHA256.HashData(await File.ReadAllBytesAsync(storedSource));
        Assert.Equal(expectedHash, actualHash);
    }
}
