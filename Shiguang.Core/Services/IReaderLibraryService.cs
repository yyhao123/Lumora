using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.Core.Services;

/// <summary>
/// The reader library on disk: owns the per-book directories under
/// the app data folder (source copy + one normalized text file per
/// chapter) and orchestrates pipeline runs — import, analysis,
/// reprocess, re-identify, delete. Database rows go through
/// <see cref="Shiguang.Core.Repositories.IReaderRepository"/>; this
/// service is the only component that knows where the files live.
/// </summary>
public interface IReaderLibraryService
{
    /// <summary>
    /// Writes picked file bytes into the library's staging area and
    /// returns the staged path. The picker hands over bytes (Android
    /// content:// has no usable path), so staging is how a picked book
    /// becomes a file the pipeline can stream.
    /// </summary>
    Task<string> StagePickedFileAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default);

    /// <summary>Deletes a staged file the user decided not to import. Best effort.</summary>
    Task DiscardStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default);

    /// <summary>Runs the pipeline over a staged file without storing anything.</summary>
    Task<ReaderImportPreview> AnalyzeAsync(string stagedPath, ReaderImportOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Imports a staged file: copies the source into a new book
    /// directory, streams the pipeline's chapters to disk and saves
    /// the book + index. The staged file is consumed (deleted) on
    /// success and on failure.
    /// </summary>
    Task<ReaderBookRecord> ImportAsync(string stagedPath, string originalFileName, ReaderImportOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-runs the pipeline over the book's stored source with the
    /// book's stored options, at the CURRENT pipeline version.
    /// Progress and bookmarks relocate through the three-level anchor
    /// relocation — never by carrying offsets across.
    /// </summary>
    Task<ReaderBookRecord> ReprocessAsync(Guid bookId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-runs a TXT book with a user-chosen encoding (the shelf's
    /// re-identify entry, review ruling 4.2). Anchors written under
    /// the wrong encoding are meaningless, so progress and bookmarks
    /// are RESET — the UI's confirmation copy says exactly that.
    /// </summary>
    Task<ReaderBookRecord> ReidentifyEncodingAsync(Guid bookId, string encodingWebName, CancellationToken cancellationToken = default);

    /// <summary>Deletes the book's rows and its whole library directory. Direct delete — no recycle bin (plan ruling).</summary>
    Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default);

    /// <summary>Reads one chapter's normalized text (the reader's lazy load in B2).</summary>
    Task<string> ReadChapterTextAsync(Guid bookId, int chapterOrdinal, CancellationToken cancellationToken = default);
}
