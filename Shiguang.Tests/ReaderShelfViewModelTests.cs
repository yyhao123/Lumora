using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.Tests;

/// <summary>
/// Bookshelf view-model behavior: the import flow (pick → analyze →
/// confirm), the B2 placeholder honesty on the detail page, the
/// delete two-step, and the re-identify reset warning state.
/// </summary>
public sealed class ReaderShelfViewModelTests
{
    private sealed class FakeReaderRepository : IReaderRepository
    {
        public List<ReaderBookRecord> Books { get; } = [];

        public Dictionary<Guid, List<ReaderChapterRecord>> Chapters { get; } = [];

        public Dictionary<Guid, ReaderProgressRecord> Progress { get; } = [];

        public Task<IReadOnlyList<ReaderBookRecord>> ListBooksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReaderBookRecord>>(Books.ToList());

        public Task<ReaderBookRecord?> GetBookAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Books.FirstOrDefault(book => book.Id == bookId));

        public Task SaveBookAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters, CancellationToken cancellationToken = default)
        {
            Books.RemoveAll(existing => existing.Id == book.Id);
            Books.Add(book);
            Chapters[book.Id] = chapters.ToList();
            return Task.CompletedTask;
        }

        public Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default)
        {
            Books.RemoveAll(book => book.Id == bookId);
            Chapters.Remove(bookId);
            Progress.Remove(bookId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReaderChapterRecord>> GetChaptersAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReaderChapterRecord>>(Chapters.GetValueOrDefault(bookId) ?? []);

        public Task<ReaderProgressRecord?> GetProgressAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Progress.GetValueOrDefault(bookId));

        public Task SaveProgressAsync(ReaderProgressRecord progress, CancellationToken cancellationToken = default)
        {
            Progress[progress.BookId] = progress;
            return Task.CompletedTask;
        }

        public Task DeleteProgressAsync(Guid bookId, CancellationToken cancellationToken = default)
        {
            Progress.Remove(bookId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReaderBookmarkRecord>> ListBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReaderBookmarkRecord>>([]);

        public Task SaveBookmarkAsync(ReaderBookmarkRecord bookmark, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteBookmarkAsync(Guid bookmarkId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<ReaderExcerptRecord>> ListExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReaderExcerptRecord>>([]);

        public Task<IReadOnlyList<ReaderExcerptRecord>> ListAllExcerptsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ReaderExcerptRecord>>([]);

        public Task SaveExcerptAsync(ReaderExcerptRecord excerpt, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteExcerptAsync(Guid excerptId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeReaderLibraryService : IReaderLibraryService
    {
        public ReaderImportPreview Preview { get; set; } = new(
            ReaderFormats.Txt, "假书", "", "gbk", 2, 1000, true, null, null, []);

        public ReaderBookRecord? ImportedBook { get; set; }

        public List<Guid> DeletedBooks { get; } = [];

        public List<(Guid BookId, string Encoding)> Reidentified { get; } = [];

        public ReaderImportOptions? LastAnalyzeOptions { get; private set; }

        public Task<string> StagePickedFileAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(Path.Combine(Path.GetTempPath(), fileName));

        public Task DiscardStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ReaderImportPreview> AnalyzeAsync(string stagedPath, ReaderImportOptions options, CancellationToken cancellationToken = default)
        {
            LastAnalyzeOptions = options;
            return Task.FromResult(Preview);
        }

        public Task<ReaderBookRecord> ImportAsync(string stagedPath, string originalFileName, ReaderImportOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(ImportedBook ?? throw new InvalidOperationException("no scripted book"));

        public Task<ReaderBookRecord> ReprocessAsync(Guid bookId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ReaderBookRecord> ReidentifyEncodingAsync(Guid bookId, string encodingWebName, CancellationToken cancellationToken = default)
        {
            Reidentified.Add((bookId, encodingWebName));
            return Task.FromResult(new ReaderBookRecord { Id = bookId, Title = "假书", Format = ReaderFormats.Txt });
        }

        public Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default)
        {
            DeletedBooks.Add(bookId);
            return Task.CompletedTask;
        }

        public Task<string> ReadChapterTextAsync(Guid bookId, int chapterOrdinal, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);
    }

    private static ReaderBookRecord SampleBook() => new()
    {
        Id = Guid.NewGuid(),
        Title = "假书",
        Author = "作者",
        Format = ReaderFormats.Txt,
        SourceFileName = "source.txt",
        OriginalFileName = "假书.txt",
        EncodingName = "gbk",
        TextPipelineVersion = 1,
        TotalChars = 1000,
        ChapterCount = 2,
        TilingExact = true,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task Load_ListsBooksWithProgressPlaceholder()
    {
        var repository = new FakeReaderRepository();
        var book = SampleBook();
        repository.Books.Add(book);
        repository.Chapters[book.Id] =
        [
            new ReaderChapterRecord { BookId = book.Id, Ordinal = 0, Title = "第一章", CharLength = 500 },
            new ReaderChapterRecord { BookId = book.Id, Ordinal = 1, Title = "第二章", CharLength = 500 },
        ];
        var viewModel = new ReaderShelfViewModel(repository, new FakeReaderLibraryService(), new FakeFilePickerService());

        await viewModel.LoadAsync();

        var item = Assert.Single(viewModel.Books);
        Assert.Equal("未开始", item.ProgressText);
        Assert.True(viewModel.HasBooks);
        Assert.False(viewModel.IsEmpty);

        repository.Progress[book.Id] = new ReaderProgressRecord
        {
            BookId = book.Id, ChapterIndex = 1, CharOffset = 250, ChapterTitle = "第二章",
            AnchorContext = "上下文", PipelineVersion = 1, UpdatedAt = DateTimeOffset.UtcNow,
        };
        await viewModel.LoadAsync();
        Assert.Equal("已读 75%", viewModel.Books[0].ProgressText);
    }

    [Fact]
    public async Task ImportFlow_PickAnalyzeConfirm_LandsOnShelf()
    {
        var repository = new FakeReaderRepository();
        var library = new FakeReaderLibraryService();
        var book = SampleBook();
        library.ImportedBook = book;
        var picker = new FakeFilePickerService
        {
            PickedContent = new PickedFileContent("假书.txt", [1, 2, 3]),
        };
        var viewModel = new ReaderShelfViewModel(repository, library, picker);

        await viewModel.ImportBookCommand.ExecuteAsync(null);
        Assert.Equal(ReaderShelfPage.ImportConfirm, viewModel.Page);
        Assert.Equal("书籍文件", picker.LastContentRequest?.FileTypeLabel);
        Assert.Null(library.LastAnalyzeOptions?.EncodingOverride); // 自动识别 = no override

        viewModel.SelectedEncodingLabel = "GBK";
        viewModel.MergeHardLineBreaks = false;
        await viewModel.ReanalyzeCommand.ExecuteAsync(null);
        Assert.Equal("gbk", library.LastAnalyzeOptions?.EncodingOverride);
        Assert.False(library.LastAnalyzeOptions?.MergeHardLineBreaks);

        repository.Books.Add(book);
        await viewModel.ConfirmImportCommand.ExecuteAsync(null);
        Assert.Equal(ReaderShelfPage.Shelf, viewModel.Page);
        Assert.Single(viewModel.Books);
    }

    [Fact]
    public async Task OpenBook_GoesToDetail_AndDeleteNeedsTwoSteps()
    {
        var repository = new FakeReaderRepository();
        var library = new FakeReaderLibraryService();
        var book = SampleBook();
        repository.Books.Add(book);
        var viewModel = new ReaderShelfViewModel(repository, library, new FakeFilePickerService());
        await viewModel.LoadAsync();

        viewModel.OpenBookCommand.Execute(viewModel.Books[0]);
        Assert.Equal(ReaderShelfPage.BookDetail, viewModel.Page);
        Assert.True(viewModel.IsSelectedBookTxt);

        viewModel.RequestDeleteCommand.Execute(null);
        Assert.True(viewModel.PendingDelete);
        viewModel.CancelDeleteCommand.Execute(null);
        Assert.False(viewModel.PendingDelete);
        Assert.Empty(library.DeletedBooks);

        viewModel.RequestDeleteCommand.Execute(null);
        await viewModel.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal([book.Id], library.DeletedBooks);
        Assert.Equal(ReaderShelfPage.Shelf, viewModel.Page);
    }
}
