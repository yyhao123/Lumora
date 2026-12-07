using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>In-memory IReaderRepository for the session tests.</summary>
internal sealed class FakeReaderRepository : IReaderRepository
{
    public Dictionary<Guid, ReaderBookRecord> Books { get; } = [];
    public Dictionary<Guid, List<ReaderChapterRecord>> Chapters { get; } = [];
    public Dictionary<Guid, ReaderProgressRecord> Progress { get; } = [];
    public List<ReaderBookmarkRecord> Bookmarks { get; } = [];
    public List<ReaderProgressRecord> ProgressWrites { get; } = [];

    public Task<IReadOnlyList<ReaderBookRecord>> ListBooksAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReaderBookRecord>>([.. Books.Values]);

    public Task<ReaderBookRecord?> GetBookAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Books.GetValueOrDefault(bookId));

    public Task SaveBookAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlyList<ReaderChapterRecord>> GetChaptersAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReaderChapterRecord>>(
            Chapters.TryGetValue(bookId, out var list) ? [.. list.OrderBy(c => c.Ordinal)] : []);

    public Task<ReaderProgressRecord?> GetProgressAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Progress.GetValueOrDefault(bookId));

    /// <summary>
    /// B2 fix round 4: when armed, SaveProgressAsync throws — the
    /// stand-in for a progress flush that fails on device, used to
    /// prove the reader's exit chain completes anyway.
    /// </summary>
    public bool ThrowOnSaveProgress { get; set; }

    public Task SaveProgressAsync(ReaderProgressRecord progress, CancellationToken cancellationToken = default)
    {
        if (ThrowOnSaveProgress)
        {
            throw new InvalidOperationException("Injected progress-save failure (B2 fix round 4 test).");
        }

        Progress[progress.BookId] = progress;
        ProgressWrites.Add(progress);
        return Task.CompletedTask;
    }

    public Task DeleteProgressAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Progress.Remove(bookId));

    public Task<IReadOnlyList<ReaderBookmarkRecord>> ListBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReaderBookmarkRecord>>([.. Bookmarks.Where(b => b.BookId == bookId)]);

    public Task SaveBookmarkAsync(ReaderBookmarkRecord bookmark, CancellationToken cancellationToken = default)
    {
        Bookmarks.RemoveAll(b => b.Id == bookmark.Id);
        Bookmarks.Add(bookmark);
        return Task.CompletedTask;
    }

    public Task DeleteBookmarkAsync(Guid bookmarkId, CancellationToken cancellationToken = default)
    {
        Bookmarks.RemoveAll(b => b.Id == bookmarkId);
        return Task.CompletedTask;
    }

    public Task DeleteBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        Bookmarks.RemoveAll(b => b.BookId == bookId);
        return Task.CompletedTask;
    }

    public List<ReaderExcerptRecord> Excerpts { get; } = [];

    public Task<IReadOnlyList<ReaderExcerptRecord>> ListExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReaderExcerptRecord>>(
            [.. Excerpts.Where(e => e.BookId == bookId).OrderByDescending(e => e.CreatedAt)]);

    public Task<IReadOnlyList<ReaderExcerptRecord>> ListAllExcerptsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ReaderExcerptRecord>>(
            [.. Excerpts
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new ReaderExcerptRecord
                {
                    Id = e.Id,
                    BookId = e.BookId,
                    ChapterIndex = e.ChapterIndex,
                    StartOffset = e.StartOffset,
                    EndOffset = e.EndOffset,
                    ChapterTitle = e.ChapterTitle,
                    BookTitle = e.BookTitle,
                    Text = e.Text,
                    Note = e.Note,
                    NoteUpdatedAt = e.NoteUpdatedAt,
                    PipelineVersion = e.PipelineVersion,
                    CreatedAt = e.CreatedAt,
                    BookExists = Books.ContainsKey(e.BookId),
                })]);

    public Task SaveExcerptAsync(ReaderExcerptRecord excerpt, CancellationToken cancellationToken = default)
    {
        Excerpts.RemoveAll(e => e.Id == excerpt.Id);
        Excerpts.Add(excerpt);
        return Task.CompletedTask;
    }

    public Task DeleteExcerptAsync(Guid excerptId, CancellationToken cancellationToken = default)
    {
        Excerpts.RemoveAll(e => e.Id == excerptId);
        return Task.CompletedTask;
    }

    public Task DeleteExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        Excerpts.RemoveAll(e => e.BookId == bookId);
        return Task.CompletedTask;
    }
}

/// <summary>In-memory chapter-text source for the session tests.</summary>
internal sealed class FakeReaderLibrary : IReaderLibraryService
{
    public Dictionary<(Guid BookId, int Ordinal), string> Texts { get; } = [];

    public Task<string> ReadChapterTextAsync(Guid bookId, int chapterOrdinal, CancellationToken cancellationToken = default) =>
        Task.FromResult(Texts[(bookId, chapterOrdinal)]);

    public Task<string> StagePickedFileAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task DiscardStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ReaderImportPreview> AnalyzeAsync(string stagedPath, ReaderImportOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ReaderBookRecord> ImportAsync(string stagedPath, string originalFileName, ReaderImportOptions options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ReaderBookRecord> ReprocessAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<ReaderBookRecord> ReidentifyEncodingAsync(Guid bookId, string encodingWebName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

// FakeSettingsService is shared with the mobile view-model tests
// (MobileViewModelFakes.cs) — same dictionary-backed behavior.

internal sealed class FakeBrightnessService : IWindowBrightnessService
{
    public bool SupportsWindowBrightness => true;
    public bool IsFollowingSystem => LastValue is null;
    public double? LastValue { get; private set; } = null;
    public int Calls { get; private set; }

    public void SetBrightness(double? brightness)
    {
        LastValue = brightness;
        Calls++;
    }
}

internal sealed class FakeKeepScreenOnService : IKeepScreenOnService
{
    public bool LastValue { get; private set; }
    public void SetKeepScreenOn(bool keepOn) => LastValue = keepOn;
}

internal sealed class FakeImmersiveService : IImmersiveModeService
{
    public bool LastValue { get; private set; }
    public void SetImmersive(bool immersive) => LastValue = immersive;
}
