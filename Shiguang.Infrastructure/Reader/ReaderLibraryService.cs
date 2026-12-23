using Microsoft.Data.Sqlite;
using Shiguang.Infrastructure.Data;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Reader;

/// <summary>
/// File-owning half of the reader library. Layout, all under the
/// database's directory:
///   ReaderBooks/&lt;bookId:N&gt;/source.txt|epub  — the imported source, kept
///     so a pipeline upgrade or an encoding correction can re-run the
///     pipeline without asking the user for the file again;
///   ReaderBooks/&lt;bookId:N&gt;/chapters/000000.txt … — normalized chapter
///     texts, written as the pipeline produces them (per-chapter, never
///     whole-book in memory);
///   ReaderBooks/_staging/ — picked files land here first (the picker
///     returns bytes, not paths).
/// </summary>
public sealed class ReaderLibraryService : IReaderLibraryService
{
    private const string LibraryFolderName = "ReaderBooks";
    private const string StagingFolderName = "_staging";
    private const string ChaptersFolderName = "chapters";

    private readonly IReaderRepository _repository;
    private readonly string _libraryDirectory;
    private readonly StorageOptions _options;

    public ReaderLibraryService(IReaderRepository repository, StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);
        _repository = repository;

        _options = options;
        _libraryDirectory = Path.Combine(options.DataDirectory, LibraryFolderName);
    }

    public async Task<string> StagePickedFileAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(bytes);

        // Validate the extension up front so an unsupported pick fails
        // before anything touches disk.
        _ = ReaderBookPipeline.FormatFromFileName(fileName);

        var stagingDirectory = Path.Combine(_libraryDirectory, StagingFolderName);
        Directory.CreateDirectory(stagingDirectory);
        var stagedPath = Path.Combine(stagingDirectory, $"{Guid.NewGuid():N}{Path.GetExtension(fileName)}");
        await File.WriteAllBytesAsync(stagedPath, bytes, cancellationToken).ConfigureAwait(false);
        return stagedPath;
    }

    public Task DiscardStagedFileAsync(string stagedPath, CancellationToken cancellationToken = default)
    {
        TryDeleteFile(stagedPath);
        return Task.CompletedTask;
    }

    public async Task<ReaderImportPreview> AnalyzeAsync(string stagedPath, ReaderImportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var chapterCount = 0;
        long totalChars = 0;
        var result = await ReaderBookPipeline.RunAsync(stagedPath, options, draft =>
        {
            chapterCount++;
            totalChars += draft.Text.Length;
        }, cancellationToken).ConfigureAwait(false);

        return new ReaderImportPreview(
            result.Format,
            result.Title,
            result.Author,
            result.EncodingName,
            chapterCount,
            (int)totalChars,
            result.TilingExact,
            result.TocEntryCount,
            result.TocMatchedCount,
            result.Warnings);
    }

    public async Task<ReaderBookRecord> ImportAsync(
        string stagedPath, string originalFileName, ReaderImportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var bookId = Guid.NewGuid();
        var bookDirectory = WorkDirectory(bookId);
        try
        {
            Directory.CreateDirectory(Path.Combine(bookDirectory, ChaptersFolderName));
            var format = ReaderBookPipeline.FormatFromFileName(stagedPath);
            var sourceFileName = format == ReaderFormats.Txt ? "source.txt" : "source.epub";
            var sourcePath = Path.Combine(bookDirectory, sourceFileName);
            File.Move(stagedPath, sourcePath, overwrite: true);

            var now = DateTimeOffset.UtcNow;
            var book = new ReaderBookRecord
            {
                Id = bookId,
                Title = string.Empty,
                Author = string.Empty,
                Format = format,
                SourceFileName = sourceFileName,
                OriginalFileName = originalFileName,
                SourceBytes = new FileInfo(sourcePath).Length,
                TextPipelineVersion = TextPipeline.CurrentVersion,
                MergeHardLineBreaks = options.MergeHardLineBreaks,
                CreatedAt = now,
                UpdatedAt = now,
            };
            options = options with { TitleHint = Path.GetFileNameWithoutExtension(originalFileName) };

            var chapters = await RunAndPersistAsync(book, sourcePath, options, cancellationToken).ConfigureAwait(false);
            await SaveBookAsync(book, chapters, bookDirectory, cancellationToken).ConfigureAwait(false);
            return book;
        }
        catch
        {
            // A failed import leaves no half-book behind.
            TryDeleteDirectory(bookDirectory);
            TryDeleteFile(stagedPath);
            throw;
        }
        finally
        {
            if (_options.IsPackage)
            {
                TryDeleteDirectory(bookDirectory);
            }
        }
    }

    public async Task<ReaderBookRecord> ReprocessAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        var book = await RequireBookAsync(bookId, cancellationToken).ConfigureAwait(false);
        var options = new ReaderImportOptions
        {
            EncodingOverride = null,
            MergeHardLineBreaks = book.MergeHardLineBreaks,
            TitleHint = Path.GetFileNameWithoutExtension(book.OriginalFileName),
        };

        // Old anchors must be read against the OLD chapter texts before
        // anything is overwritten: relocation needs the new chapters,
        // the old titles ride along in the stored records themselves.
        var oldProgress = await _repository.GetProgressAsync(bookId, cancellationToken).ConfigureAwait(false);
        var oldBookmarks = await _repository.ListBookmarksAsync(bookId, cancellationToken).ConfigureAwait(false);

        book.TextPipelineVersion = TextPipeline.CurrentVersion;
        var updated = book;
        var chapters = await RebuildBookAsync(updated, options, cancellationToken).ConfigureAwait(false);

        var newChapterTexts = new List<ReaderChapterText>(chapters.Count);
        foreach (var chapter in chapters)
        {
            newChapterTexts.Add(new ReaderChapterText(
                chapter.Title,
                await ReadChapterTextAsync(bookId, chapter.Ordinal, cancellationToken).ConfigureAwait(false)));
        }

        if (oldProgress is not null)
        {
            var relocated = ReaderAnchorRelocator.Relocate(
                ToAnchor(oldProgress), newChapterTexts, TextPipeline.CurrentVersion);
            await _repository.SaveProgressAsync(new ReaderProgressRecord
            {
                BookId = bookId,
                ChapterIndex = relocated.ChapterIndex,
                CharOffset = relocated.CharOffset,
                ChapterTitle = relocated.ChapterTitle,
                AnchorContext = relocated.AnchorContext,
                PipelineVersion = relocated.PipelineVersion,
                UpdatedAt = DateTimeOffset.UtcNow,
            }, cancellationToken).ConfigureAwait(false);
        }

        foreach (var bookmark in oldBookmarks)
        {
            var relocated = ReaderAnchorRelocator.Relocate(
                ToAnchor(bookmark), newChapterTexts, TextPipeline.CurrentVersion);
            await _repository.SaveBookmarkAsync(new ReaderBookmarkRecord
            {
                Id = bookmark.Id,
                BookId = bookmark.BookId,
                ChapterIndex = relocated.ChapterIndex,
                CharOffset = relocated.CharOffset,
                ChapterTitle = relocated.ChapterTitle,
                AnchorContext = relocated.AnchorContext,
                PipelineVersion = relocated.PipelineVersion,
                CreatedAt = bookmark.CreatedAt,
            }, cancellationToken).ConfigureAwait(false);
        }

        return updated;
    }

    public async Task<ReaderBookRecord> ReidentifyEncodingAsync(Guid bookId, string encodingWebName, CancellationToken cancellationToken = default)
    {
        var book = await RequireBookAsync(bookId, cancellationToken).ConfigureAwait(false);
        if (book.Format != ReaderFormats.Txt)
        {
            throw ReaderImportException.ForKey(ReaderUserText.TxtOnly);
        }

        var options = new ReaderImportOptions
        {
            EncodingOverride = encodingWebName,
            MergeHardLineBreaks = book.MergeHardLineBreaks,
            TitleHint = Path.GetFileNameWithoutExtension(book.OriginalFileName),
        };
        var updated = book;
        await RebuildBookAsync(updated, options, cancellationToken).ConfigureAwait(false);

        // Ruling 4.2: positions decoded under the wrong encoding are
        // garbage — reset them rather than relocate nonsense.
        await _repository.DeleteProgressAsync(bookId, cancellationToken).ConfigureAwait(false);
        await _repository.DeleteBookmarksAsync(bookId, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await _repository.DeleteBookAsync(bookId, cancellationToken).ConfigureAwait(false);
        if (!_options.IsPackage)
        {
            TryDeleteDirectory(BookDirectory(bookId));
        }
    }

    public async Task<string> ReadChapterTextAsync(Guid bookId, int chapterOrdinal, CancellationToken cancellationToken = default)
    {
        if (_options.IsPackage)
        {
            using var connection = DataPackageService.Open(_options.DatabasePath, SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ChapterText FROM ReaderChapterIndex WHERE BookId = $id AND Ordinal = $ordinal;";
            command.Parameters.AddWithValue("$id", bookId.ToString());
            command.Parameters.AddWithValue("$ordinal", chapterOrdinal);
            return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string
                ?? throw new InvalidDataException("Reader chapter text is missing.");
        }

        var path = ChapterPath(bookId, chapterOrdinal);
        return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the pipeline over a stored source, writing each chapter
    /// file as its draft arrives, and finalizes the book record +
    /// chapter index rows. Image accounting needs the whole run, so
    /// each draft is projected to <see cref="ReaderChapterMetadata"/>
    /// the moment its text is on disk and only that metadata is
    /// retained — chapter texts are never held service-side for the
    /// length of a run (review condition 4).
    /// </summary>
    private async Task<IReadOnlyList<ReaderChapterRecord>> RunAndPersistAsync(
        ReaderBookRecord book, string sourcePath, ReaderImportOptions options, CancellationToken cancellationToken)
    {
        var bookDirectory = Path.GetDirectoryName(sourcePath)!;
        var chaptersDirectory = Path.Combine(bookDirectory, ChaptersFolderName);
        Directory.CreateDirectory(chaptersDirectory);

        var retained = new List<ReaderChapterMetadata>();
        var result = await ReaderBookPipeline.RunAsync(sourcePath, options, draft =>
        {
            var fileName = $"{retained.Count:D6}.txt";
            File.WriteAllText(Path.Combine(chaptersDirectory, fileName), draft.Text);
            retained.Add(ReaderChapterMetadata.FromDraft(draft));
        }, cancellationToken).ConfigureAwait(false);

        // Chapter files from a longer previous edition must not linger.
        foreach (var stale in Directory.EnumerateFiles(chaptersDirectory))
        {
            var name = Path.GetFileName(stale);
            if (int.TryParse(name.AsSpan(0, name.Length - 4), out var ordinal) && ordinal >= retained.Count)
            {
                TryDeleteFile(stale);
            }
        }

        var bookWideRefs = ReaderImageClassifier.AggregateBookWideRefs(retained);
        var chapters = new List<ReaderChapterRecord>(retained.Count);
        for (var i = 0; i < retained.Count; i++)
        {
            var chapter = retained[i];
            chapters.Add(new ReaderChapterRecord
            {
                BookId = book.Id,
                Ordinal = i,
                Title = chapter.Title,
                TitleSource = chapter.TitleSource,
                CharLength = chapter.CharLength,
                TextFileName = $"{i:D6}.txt",
                ImageCount = chapter.ImageCount,
                SubstantiveImageCount = ReaderImageClassifier.SubstantiveCount(chapter, bookWideRefs),
            });
        }

        book.Title = result.Title;
        book.Author = result.Author;
        book.EncodingName = result.EncodingName;
        book.TotalChars = result.TotalChars;
        book.ChapterCount = result.ChapterCount;
        book.TilingExact = result.TilingExact;
        book.TocEntryCount = result.TocEntryCount;
        book.TocMatchedCount = result.TocMatchedCount;
        book.UpdatedAt = DateTimeOffset.UtcNow;
        return chapters;
    }

    private async Task<ReaderBookRecord> RequireBookAsync(Guid bookId, CancellationToken cancellationToken)
    {
        return await _repository.GetBookAsync(bookId, cancellationToken).ConfigureAwait(false)
            ?? throw ReaderImportException.ForKey(ReaderUserText.BookGone);
    }

    private string BookDirectory(Guid bookId) => Path.Combine(_libraryDirectory, bookId.ToString("N"));

    private string WorkDirectory(Guid bookId) => _options.IsPackage
        ? Path.Combine(_libraryDirectory, StagingFolderName, Guid.NewGuid().ToString("N"))
        : BookDirectory(bookId);

    private Task SaveBookAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters,
        string workDirectory, CancellationToken cancellationToken) => _options.IsPackage
        ? ((SqliteReaderRepository)_repository).SavePackagedBookAsync(book, chapters, workDirectory, cancellationToken)
        : _repository.SaveBookAsync(book, chapters, cancellationToken);

    private async Task<IReadOnlyList<ReaderChapterRecord>> RebuildBookAsync(
        ReaderBookRecord book, ReaderImportOptions options, CancellationToken cancellationToken)
    {
        var directory = WorkDirectory(book.Id);
        var sourceName = book.Format == ReaderFormats.Txt ? "source.txt" : "source.epub";
        var sourcePath = Path.Combine(directory, _options.IsPackage ? sourceName : book.SourceFileName);
        try
        {
            if (_options.IsPackage)
            {
                using var connection = DataPackageService.Open(_options.DatabasePath, SqliteOpenMode.ReadOnly);
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT SourcePayload FROM ReaderBooks WHERE Id = $id;";
                command.Parameters.AddWithValue("$id", book.Id.ToString());
                var source = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as byte[]
                    ?? throw new InvalidDataException("Reader source is missing.");
                Directory.CreateDirectory(directory);
                await File.WriteAllBytesAsync(sourcePath, source, cancellationToken).ConfigureAwait(false);
                book.SourceFileName = sourceName;
            }

            var chapters = await RunAndPersistAsync(book, sourcePath, options, cancellationToken).ConfigureAwait(false);
            await SaveBookAsync(book, chapters, directory, cancellationToken).ConfigureAwait(false);
            return chapters;
        }
        finally
        {
            if (_options.IsPackage)
            {
                TryDeleteDirectory(directory);
            }
        }
    }

    private string ChapterPath(Guid bookId, int ordinal) =>
        Path.Combine(BookDirectory(bookId), ChaptersFolderName, $"{ordinal:D6}.txt");

    private static ReaderAnchor ToAnchor(ReaderProgressRecord progress) => new(
        progress.ChapterIndex, progress.CharOffset, progress.ChapterTitle, progress.AnchorContext, progress.PipelineVersion);

    private static ReaderAnchor ToAnchor(ReaderBookmarkRecord bookmark) => new(
        bookmark.ChapterIndex, bookmark.CharOffset, bookmark.ChapterTitle, bookmark.AnchorContext, bookmark.PipelineVersion);

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort: a locked file must not mask the real error.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
