using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite backing for the novel reader (schema v6). Plaintext by
/// design (plan D5: books are not secrets), fully independent of the
/// diary/vault/SSH tables. Chapter texts are files, not rows — this
/// repository only ever handles metadata and anchors.
/// </summary>
public sealed class SqliteReaderRepository : IReaderRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public SqliteReaderRepository(StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString();
    }

    public async Task<IReadOnlyList<ReaderBookRecord>> ListBooksAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {BookColumns}
            FROM ReaderBooks
            ORDER BY COALESCE(LastReadAt, CreatedAt) DESC;
            """;

        var books = new List<ReaderBookRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            books.Add(ReadBook(reader));
        }

        return books;
    }

    public async Task<ReaderBookRecord?> GetBookAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {BookColumns}
            FROM ReaderBooks
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", bookId.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadBook(reader) : null;
    }

    public Task SaveBookAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters, CancellationToken cancellationToken = default) =>
        SaveBookCoreAsync(book, chapters, null, cancellationToken);

    internal Task SavePackagedBookAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters,
        string workDirectory, CancellationToken cancellationToken) =>
        SaveBookCoreAsync(book, chapters, workDirectory, cancellationToken);

    private async Task SaveBookCoreAsync(ReaderBookRecord book, IReadOnlyList<ReaderChapterRecord> chapters,
        string? workDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(chapters);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO ReaderBooks (
                    Id, Title, Author, Format, SourceFileName, OriginalFileName, SourceBytes,
                    EncodingName, TextPipelineVersion, MergeHardLineBreaks, TotalChars, ChapterCount,
                    TilingExact, TocEntryCount, TocMatchedCount, CreatedAt, UpdatedAt, LastReadAt, SourcePayload)
                VALUES (
                    $id, $title, $author, $format, $sourceFileName, $originalFileName, $sourceBytes,
                    $encodingName, $pipelineVersion, $merge, $totalChars, $chapterCount,
                    $tilingExact, $tocEntries, $tocMatched, $createdAt, $updatedAt, $lastReadAt, $sourcePayload)
                ON CONFLICT(Id) DO UPDATE SET
                    Title = excluded.Title,
                    Author = excluded.Author,
                    Format = excluded.Format,
                    SourceFileName = excluded.SourceFileName,
                    OriginalFileName = excluded.OriginalFileName,
                    SourceBytes = excluded.SourceBytes,
                    EncodingName = excluded.EncodingName,
                    TextPipelineVersion = excluded.TextPipelineVersion,
                    MergeHardLineBreaks = excluded.MergeHardLineBreaks,
                    TotalChars = excluded.TotalChars,
                    ChapterCount = excluded.ChapterCount,
                    TilingExact = excluded.TilingExact,
                    TocEntryCount = excluded.TocEntryCount,
                    TocMatchedCount = excluded.TocMatchedCount,
                    UpdatedAt = excluded.UpdatedAt,
                    LastReadAt = excluded.LastReadAt,
                    SourcePayload = COALESCE(excluded.SourcePayload, ReaderBooks.SourcePayload);
                """;
            upsert.Parameters.AddWithValue("$id", book.Id.ToString());
            upsert.Parameters.AddWithValue("$title", book.Title);
            upsert.Parameters.AddWithValue("$author", book.Author);
            upsert.Parameters.AddWithValue("$format", book.Format);
            upsert.Parameters.AddWithValue("$sourceFileName", book.SourceFileName);
            upsert.Parameters.AddWithValue("$originalFileName", book.OriginalFileName);
            upsert.Parameters.AddWithValue("$sourceBytes", book.SourceBytes);
            upsert.Parameters.AddWithValue("$encodingName", (object?)book.EncodingName ?? DBNull.Value);
            upsert.Parameters.AddWithValue("$pipelineVersion", book.TextPipelineVersion);
            upsert.Parameters.AddWithValue("$merge", book.MergeHardLineBreaks ? 1 : 0);
            upsert.Parameters.AddWithValue("$totalChars", book.TotalChars);
            upsert.Parameters.AddWithValue("$chapterCount", book.ChapterCount);
            upsert.Parameters.AddWithValue("$tilingExact", book.TilingExact ? 1 : 0);
            upsert.Parameters.AddWithValue("$tocEntries", (object?)book.TocEntryCount ?? DBNull.Value);
            upsert.Parameters.AddWithValue("$tocMatched", (object?)book.TocMatchedCount ?? DBNull.Value);
            upsert.Parameters.AddWithValue("$createdAt", book.CreatedAt.ToString("O"));
            upsert.Parameters.AddWithValue("$updatedAt", book.UpdatedAt.ToString("O"));
            upsert.Parameters.AddWithValue("$lastReadAt", (object?)book.LastReadAt?.ToString("O") ?? DBNull.Value);
            upsert.Parameters.Add("$sourcePayload", SqliteType.Blob).Value = workDirectory is null
                ? DBNull.Value
                : await File.ReadAllBytesAsync(Path.Combine(workDirectory, book.SourceFileName), cancellationToken).ConfigureAwait(false);
            await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM ReaderChapterIndex WHERE BookId = $bookId;";
            clear.Parameters.AddWithValue("$bookId", book.Id.ToString());
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var chapter in chapters)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO ReaderChapterIndex (
                    BookId, Ordinal, Title, TitleSource, CharLength, TextFileName,
                    ImageCount, SubstantiveImageCount, ChapterText)
                VALUES ($bookId, $ordinal, $title, $titleSource, $charLength, $textFileName, $images, $substantive, $chapterText);
                """;
            insert.Parameters.AddWithValue("$bookId", book.Id.ToString());
            insert.Parameters.AddWithValue("$ordinal", chapter.Ordinal);
            insert.Parameters.AddWithValue("$title", chapter.Title);
            insert.Parameters.AddWithValue("$titleSource", chapter.TitleSource);
            insert.Parameters.AddWithValue("$charLength", chapter.CharLength);
            insert.Parameters.AddWithValue("$textFileName", chapter.TextFileName);
            insert.Parameters.AddWithValue("$images", chapter.ImageCount);
            insert.Parameters.AddWithValue("$substantive", chapter.SubstantiveImageCount);
            insert.Parameters.Add("$chapterText", SqliteType.Text).Value = workDirectory is null
                ? DBNull.Value
                : await File.ReadAllTextAsync(Path.Combine(workDirectory, "chapters", chapter.TextFileName), cancellationToken).ConfigureAwait(false);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteBookAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Excerpts are NOT in this cascade (user ruling, excerpt-diary
        // batch): they carry the user's own annotations and live on in
        // the diary stream as orphans after their book is gone.
        foreach (var sql in new[]
        {
            "DELETE FROM ReaderChapterIndex WHERE BookId = $id;",
            "DELETE FROM ReaderProgress WHERE BookId = $id;",
            "DELETE FROM ReaderBookmarks WHERE BookId = $id;",
            "DELETE FROM ReaderBooks WHERE Id = $id;",
        })
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", bookId.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReaderChapterRecord>> GetChaptersAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT BookId, Ordinal, Title, TitleSource, CharLength, TextFileName, ImageCount, SubstantiveImageCount
            FROM ReaderChapterIndex
            WHERE BookId = $bookId
            ORDER BY Ordinal;
            """;
        command.Parameters.AddWithValue("$bookId", bookId.ToString());

        var chapters = new List<ReaderChapterRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            chapters.Add(new ReaderChapterRecord
            {
                BookId = Guid.Parse(reader.GetString(0)),
                Ordinal = reader.GetInt32(1),
                Title = reader.GetString(2),
                TitleSource = reader.GetString(3),
                CharLength = reader.GetInt32(4),
                TextFileName = reader.GetString(5),
                ImageCount = reader.GetInt32(6),
                SubstantiveImageCount = reader.GetInt32(7),
            });
        }

        return chapters;
    }

    public async Task<ReaderProgressRecord?> GetProgressAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT BookId, ChapterIndex, CharOffset, ChapterTitle, AnchorContext, PipelineVersion, UpdatedAt
            FROM ReaderProgress
            WHERE BookId = $bookId;
            """;
        command.Parameters.AddWithValue("$bookId", bookId.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new ReaderProgressRecord
        {
            BookId = Guid.Parse(reader.GetString(0)),
            ChapterIndex = reader.GetInt32(1),
            CharOffset = reader.GetInt32(2),
            ChapterTitle = reader.GetString(3),
            AnchorContext = reader.GetString(4),
            PipelineVersion = reader.GetInt32(5),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(6)),
        };
    }

    public async Task SaveProgressAsync(ReaderProgressRecord progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ReaderProgress (BookId, ChapterIndex, CharOffset, ChapterTitle, AnchorContext, PipelineVersion, UpdatedAt)
            VALUES ($bookId, $chapterIndex, $charOffset, $chapterTitle, $anchorContext, $pipelineVersion, $updatedAt)
            ON CONFLICT(BookId) DO UPDATE SET
                ChapterIndex = excluded.ChapterIndex,
                CharOffset = excluded.CharOffset,
                ChapterTitle = excluded.ChapterTitle,
                AnchorContext = excluded.AnchorContext,
                PipelineVersion = excluded.PipelineVersion,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$bookId", progress.BookId.ToString());
        command.Parameters.AddWithValue("$chapterIndex", progress.ChapterIndex);
        command.Parameters.AddWithValue("$charOffset", progress.CharOffset);
        command.Parameters.AddWithValue("$chapterTitle", progress.ChapterTitle);
        command.Parameters.AddWithValue("$anchorContext", progress.AnchorContext);
        command.Parameters.AddWithValue("$pipelineVersion", progress.PipelineVersion);
        command.Parameters.AddWithValue("$updatedAt", progress.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteProgressAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await ExecuteBookScopedAsync("DELETE FROM ReaderProgress WHERE BookId = $bookId;", bookId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReaderBookmarkRecord>> ListBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, BookId, ChapterIndex, CharOffset, ChapterTitle, AnchorContext, PipelineVersion, CreatedAt
            FROM ReaderBookmarks
            WHERE BookId = $bookId
            ORDER BY ChapterIndex, CharOffset;
            """;
        command.Parameters.AddWithValue("$bookId", bookId.ToString());

        var bookmarks = new List<ReaderBookmarkRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            bookmarks.Add(new ReaderBookmarkRecord
            {
                Id = Guid.Parse(reader.GetString(0)),
                BookId = Guid.Parse(reader.GetString(1)),
                ChapterIndex = reader.GetInt32(2),
                CharOffset = reader.GetInt32(3),
                ChapterTitle = reader.GetString(4),
                AnchorContext = reader.GetString(5),
                PipelineVersion = reader.GetInt32(6),
                CreatedAt = DateTimeOffset.Parse(reader.GetString(7)),
            });
        }

        return bookmarks;
    }

    public async Task SaveBookmarkAsync(ReaderBookmarkRecord bookmark, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bookmark);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ReaderBookmarks (Id, BookId, ChapterIndex, CharOffset, ChapterTitle, AnchorContext, PipelineVersion, CreatedAt)
            VALUES ($id, $bookId, $chapterIndex, $charOffset, $chapterTitle, $anchorContext, $pipelineVersion, $createdAt)
            ON CONFLICT(Id) DO UPDATE SET
                ChapterIndex = excluded.ChapterIndex,
                CharOffset = excluded.CharOffset,
                ChapterTitle = excluded.ChapterTitle,
                AnchorContext = excluded.AnchorContext,
                PipelineVersion = excluded.PipelineVersion;
            """;
        command.Parameters.AddWithValue("$id", bookmark.Id.ToString());
        command.Parameters.AddWithValue("$bookId", bookmark.BookId.ToString());
        command.Parameters.AddWithValue("$chapterIndex", bookmark.ChapterIndex);
        command.Parameters.AddWithValue("$charOffset", bookmark.CharOffset);
        command.Parameters.AddWithValue("$chapterTitle", bookmark.ChapterTitle);
        command.Parameters.AddWithValue("$anchorContext", bookmark.AnchorContext);
        command.Parameters.AddWithValue("$pipelineVersion", bookmark.PipelineVersion);
        command.Parameters.AddWithValue("$createdAt", bookmark.CreatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteBookmarkAsync(Guid bookmarkId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ReaderBookmarks WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", bookmarkId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteBookmarksAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await ExecuteBookScopedAsync("DELETE FROM ReaderBookmarks WHERE BookId = $bookId;", bookId, cancellationToken).ConfigureAwait(false);
    }

    private const string ExcerptColumns = """
        Id, BookId, ChapterIndex, StartOffset, EndOffset, ChapterTitle, BookTitle, Text, Note, NoteUpdatedAt, PipelineVersion, CreatedAt
        """;

    private static ReaderExcerptRecord ReadExcerpt(SqliteDataReader reader)
    {
        return new ReaderExcerptRecord
        {
            Id = Guid.Parse(reader.GetString(0)),
            BookId = Guid.Parse(reader.GetString(1)),
            ChapterIndex = reader.GetInt32(2),
            StartOffset = reader.GetInt32(3),
            EndOffset = reader.GetInt32(4),
            ChapterTitle = reader.GetString(5),
            BookTitle = reader.GetString(6),
            Text = reader.GetString(7),
            Note = reader.IsDBNull(8) ? null : reader.GetString(8),
            NoteUpdatedAt = reader.IsDBNull(9) ? null : DateTimeOffset.Parse(reader.GetString(9)),
            PipelineVersion = reader.GetInt32(10),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(11)),
        };
    }

    public async Task<IReadOnlyList<ReaderExcerptRecord>> ListExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {ExcerptColumns}
            FROM ReaderExcerpts
            WHERE BookId = $bookId
            ORDER BY CreatedAt DESC, Id DESC;
            """;
        command.Parameters.AddWithValue("$bookId", bookId.ToString());

        var excerpts = new List<ReaderExcerptRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            excerpts.Add(ReadExcerpt(reader));
        }

        return excerpts;
    }

    public async Task<IReadOnlyList<ReaderExcerptRecord>> ListAllExcerptsAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // The LEFT JOIN computes BookExists: excerpts survive their
        // book (excerpt-diary batch), so an excerpt whose book row is
        // gone comes back as an orphan with the flag off. The columns
        // are table-qualified here — bare names would be ambiguous
        // against ReaderBooks.
        command.CommandText = """
            SELECT e.Id, e.BookId, e.ChapterIndex, e.StartOffset, e.EndOffset, e.ChapterTitle, e.BookTitle,
                   e.Text, e.Note, e.NoteUpdatedAt, e.PipelineVersion, e.CreatedAt,
                   CASE WHEN b.Id IS NULL THEN 0 ELSE 1 END
            FROM ReaderExcerpts e
            LEFT JOIN ReaderBooks b ON b.Id = e.BookId
            ORDER BY e.CreatedAt DESC, e.Id DESC;
            """;

        var excerpts = new List<ReaderExcerptRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var excerpt = ReadExcerpt(reader);
            excerpt.BookExists = reader.GetInt32(12) != 0;
            excerpts.Add(excerpt);
        }

        return excerpts;
    }

    public async Task SaveExcerptAsync(ReaderExcerptRecord excerpt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(excerpt);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ReaderExcerpts (Id, BookId, ChapterIndex, StartOffset, EndOffset, ChapterTitle, BookTitle, Text, Note, NoteUpdatedAt, PipelineVersion, CreatedAt)
            VALUES ($id, $bookId, $chapterIndex, $startOffset, $endOffset, $chapterTitle, $bookTitle, $text, $note, $noteUpdatedAt, $pipelineVersion, $createdAt)
            ON CONFLICT(Id) DO UPDATE SET
                ChapterIndex = excluded.ChapterIndex,
                StartOffset = excluded.StartOffset,
                EndOffset = excluded.EndOffset,
                ChapterTitle = excluded.ChapterTitle,
                BookTitle = excluded.BookTitle,
                Text = excluded.Text,
                Note = excluded.Note,
                NoteUpdatedAt = excluded.NoteUpdatedAt,
                PipelineVersion = excluded.PipelineVersion;
            """;
        command.Parameters.AddWithValue("$id", excerpt.Id.ToString());
        command.Parameters.AddWithValue("$bookId", excerpt.BookId.ToString());
        command.Parameters.AddWithValue("$chapterIndex", excerpt.ChapterIndex);
        command.Parameters.AddWithValue("$startOffset", excerpt.StartOffset);
        command.Parameters.AddWithValue("$endOffset", excerpt.EndOffset);
        command.Parameters.AddWithValue("$chapterTitle", excerpt.ChapterTitle);
        command.Parameters.AddWithValue("$bookTitle", excerpt.BookTitle);
        command.Parameters.AddWithValue("$text", excerpt.Text);
        command.Parameters.AddWithValue("$note", (object?)excerpt.Note ?? DBNull.Value);
        command.Parameters.AddWithValue("$noteUpdatedAt", (object?)excerpt.NoteUpdatedAt?.ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$pipelineVersion", excerpt.PipelineVersion);
        command.Parameters.AddWithValue("$createdAt", excerpt.CreatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteExcerptAsync(Guid excerptId, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM ReaderExcerpts WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", excerptId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteExcerptsAsync(Guid bookId, CancellationToken cancellationToken = default)
    {
        await ExecuteBookScopedAsync("DELETE FROM ReaderExcerpts WHERE BookId = $bookId;", bookId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ExecuteBookScopedAsync(string sql, Guid bookId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$bookId", bookId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string BookColumns = """
        Id, Title, Author, Format, SourceFileName, OriginalFileName, SourceBytes,
        EncodingName, TextPipelineVersion, MergeHardLineBreaks, TotalChars, ChapterCount,
        TilingExact, TocEntryCount, TocMatchedCount, CreatedAt, UpdatedAt, LastReadAt
        """;

    private static ReaderBookRecord ReadBook(SqliteDataReader reader)
    {
        return new ReaderBookRecord
        {
            Id = Guid.Parse(reader.GetString(0)),
            Title = reader.GetString(1),
            Author = reader.GetString(2),
            Format = reader.GetString(3),
            SourceFileName = reader.GetString(4),
            OriginalFileName = reader.GetString(5),
            SourceBytes = reader.GetInt64(6),
            EncodingName = reader.IsDBNull(7) ? null : reader.GetString(7),
            TextPipelineVersion = reader.GetInt32(8),
            MergeHardLineBreaks = reader.GetInt32(9) != 0,
            TotalChars = reader.GetInt32(10),
            ChapterCount = reader.GetInt32(11),
            TilingExact = reader.GetInt32(12) != 0,
            TocEntryCount = reader.IsDBNull(13) ? null : reader.GetInt32(13),
            TocMatchedCount = reader.IsDBNull(14) ? null : reader.GetInt32(14),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(15)),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(16)),
            LastReadAt = reader.IsDBNull(17) ? null : DateTimeOffset.Parse(reader.GetString(17)),
        };
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
