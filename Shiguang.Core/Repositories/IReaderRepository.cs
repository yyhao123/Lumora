using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>
/// Persistence for the novel reader (schema v6): books, their chapter
/// index, reading progress and bookmarks. Deliberately independent of
/// every other repository — the reader domain shares nothing with the
/// diary, the vault or SSH (plan B1 scope). Chapter TEXTS are not in
/// the database; they live in per-chapter files managed by
/// <see cref="Shiguang.Core.Services.IReaderLibraryService"/>.
/// </summary>
public interface IReaderRepository
{
    Task<IReadOnlyList<ReaderBookRecord>> ListBooksAsync(CancellationToken cancellationToken = default);

    Task<ReaderBookRecord?> GetBookAsync(Guid bookId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Inserts or replaces a book together with its full chapter
    /// index, atomically: a reprocess swaps the index in one
    /// transaction, never leaving a half-written catalogue.
    /// </summary>
    Task SaveBookAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters, CancellationToken cancellationToken = default);

    /// <summary>Deletes the book row and cascades to chapters, progress and bookmarks.</summary>
    Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReaderChapterRecord>> GetChaptersAsync(Guid bookId, CancellationToken cancellationToken = default);

    Task<ReaderProgressRecord?> GetProgressAsync(Guid bookId, CancellationToken cancellationToken = default);

    Task SaveProgressAsync(ReaderProgressRecord progress, CancellationToken cancellationToken = default);

    Task DeleteProgressAsync(Guid bookId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ReaderBookmarkRecord>> ListBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default);

    Task SaveBookmarkAsync(ReaderBookmarkRecord bookmark, CancellationToken cancellationToken = default);

    Task DeleteBookmarkAsync(Guid bookmarkId, CancellationToken cancellationToken = default);

    /// <summary>Drops every bookmark of a book (the re-identify path: wrong-encoding anchors are garbage).</summary>
    Task DeleteBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default);

    /// <summary>The book's saved excerpts （书摘）, newest first (schema v7).</summary>
    Task<IReadOnlyList<ReaderExcerptRecord>> ListExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default);

    Task SaveExcerptAsync(ReaderExcerptRecord excerpt, CancellationToken cancellationToken = default);

    Task DeleteExcerptAsync(Guid excerptId, CancellationToken cancellationToken = default);

    /// <summary>Drops every excerpt of a book (the book-delete cascade goes through DeleteBookAsync; this is the standalone form).</summary>
    Task DeleteExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default);
}
