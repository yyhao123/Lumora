using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteDiaryRepository : IDiaryRepository
{
    private const string EntryColumns = """
        Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
        IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode
        """;

    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public SqliteDiaryRepository(StorageOptions options)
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

    public async Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE DeletedAt IS NULL
            ORDER BY IsPinned DESC, UpdatedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var bookId = await DatabaseMigrator.GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, CreatedAt FROM DiaryBooks WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", bookId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new DiaryBook
        {
            Id = Guid.Parse(reader.GetString(0)),
            Name = reader.GetString(1),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(2))
        };
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE DiaryDate = $date AND DeletedAt IS NULL
            ORDER BY IsPinned DESC, UpdatedAt DESC;
            """;
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var conditions = new List<string> { "DeletedAt IS NULL" };
        if (filter.Date is { } date)
        {
            conditions.Add("DiaryDate = $date");
            command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));
        }

        if (filter.UncategorizedOnly)
        {
            conditions.Add("CategoryId IS NULL");
        }
        else if (filter.CategoryId is { } categoryId)
        {
            conditions.Add("CategoryId = $categoryId");
            command.Parameters.AddWithValue("$categoryId", categoryId.ToString());
        }

        if (filter.TagId is { } tagId)
        {
            conditions.Add("EXISTS (SELECT 1 FROM DiaryEntryTags et WHERE et.EntryId = DiaryEntries.Id AND et.TagId = $tagId)");
            command.Parameters.AddWithValue("$tagId", tagId.ToString());
        }

        if (!string.IsNullOrWhiteSpace(filter.Mood))
        {
            conditions.Add("Mood = $mood");
            command.Parameters.AddWithValue("$mood", filter.Mood);
        }

        if (filter.FavoritesOnly)
        {
            conditions.Add("IsFavorite = 1");
        }

        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY IsPinned DESC, UpdatedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE Id = $id AND DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    public async Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        if (entry.CreatedAt == default)
        {
            entry.CreatedAt = now;
        }

        entry.UpdatedAt = now;

        if (entry.DiaryDate == default)
        {
            entry.DiaryDate = DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime);
        }

        entry.WordCount = TextStatistics.CountWords(entry.Content);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        if (entry.BookId == Guid.Empty)
        {
            var defaultBookId = await DatabaseMigrator.GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);
            entry.BookId = Guid.Parse(defaultBookId);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryEntries (
                Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
                IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt, EditorMode)
            VALUES (
                $id, $title, $content, $diaryDate, $bookId, $categoryId, $mood, $weather,
                $isPinned, $isFavorite, $deletedAt, $wordCount, $createdAt, $updatedAt, $editorMode)
            ON CONFLICT(Id) DO UPDATE SET
                Title = excluded.Title,
                Content = excluded.Content,
                DiaryDate = excluded.DiaryDate,
                BookId = excluded.BookId,
                CategoryId = excluded.CategoryId,
                Mood = excluded.Mood,
                Weather = excluded.Weather,
                IsPinned = excluded.IsPinned,
                IsFavorite = excluded.IsFavorite,
                DeletedAt = excluded.DeletedAt,
                WordCount = excluded.WordCount,
                UpdatedAt = excluded.UpdatedAt,
                EditorMode = excluded.EditorMode;
            """;
        command.Parameters.AddWithValue("$editorMode", (int)entry.EditorMode);
        command.Parameters.AddWithValue("$id", entry.Id.ToString());
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$content", entry.Content);
        command.Parameters.AddWithValue("$diaryDate", entry.DiaryDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$bookId", entry.BookId.ToString());
        command.Parameters.AddWithValue("$categoryId", entry.CategoryId is { } categoryId ? categoryId.ToString() : DBNull.Value);
        command.Parameters.AddWithValue("$mood", entry.Mood is not null ? entry.Mood : DBNull.Value);
        command.Parameters.AddWithValue("$weather", entry.Weather is not null ? entry.Weather : DBNull.Value);
        command.Parameters.AddWithValue("$isPinned", entry.IsPinned ? 1 : 0);
        command.Parameters.AddWithValue("$isFavorite", entry.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$deletedAt", entry.DeletedAt is { } deletedAt ? deletedAt.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$wordCount", entry.WordCount);
        command.Parameters.AddWithValue("$createdAt", entry.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", entry.UpdatedAt.ToString("O"));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Keep the FTS search index in sync on the same connection.
        await SearchIndexUpdater.SyncEntryAsync(connection, entry.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // Soft delete (Phase 0): the row stays in the database with DeletedAt
        // set and disappears from all normal lists; the recycle-bin UI that
        // can restore it arrives in a later phase.
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET DeletedAt = $deletedAt WHERE Id = $id AND DeletedAt IS NULL;";
        command.Parameters.AddWithValue("$deletedAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", id.ToString());

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await SearchIndexUpdater.RemoveEntryAsync(connection, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {EntryColumns}
            FROM DiaryEntries
            WHERE DeletedAt IS NOT NULL
            ORDER BY DeletedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task RestoreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET DeletedAt = NULL WHERE Id = $id AND DeletedAt IS NOT NULL;";
        command.Parameters.AddWithValue("$id", id.ToString());

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // The entry is live again: put it back into the search index
        // (SyncEntryAsync recomputes the row and skips deleted entries).
        await SearchIndexUpdater.SyncEntryAsync(connection, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Guard: only a recycled entry may be purged. The DELETE below is
        // conditional on DeletedAt being set, and the dependent rows are
        // only cleaned up when the entry row was actually removed.
        await SearchIndexUpdater.RemoveEntryAsync(connection, id, cancellationToken).ConfigureAwait(false);

        await using var deleteCommand = connection.CreateCommand();
        deleteCommand.CommandText = "DELETE FROM DiaryEntries WHERE Id = $id AND DeletedAt IS NOT NULL;";
        deleteCommand.Parameters.AddWithValue("$id", id.ToString());
        var removed = await deleteCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (removed == 0)
        {
            return;
        }

        await using var tagCommand = connection.CreateCommand();
        tagCommand.CommandText = "DELETE FROM DiaryEntryTags WHERE EntryId = $id;";
        tagCommand.Parameters.AddWithValue("$id", id.ToString());
        await tagCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Attachment records go with the entry — and so do their
        // files (Phase 2 package C clears the old orphan-file debt):
        // capture the paths before the rows go, then delete the
        // files best-effort and drop the entry's folder if it ends
        // up empty. Soft delete deliberately does none of this —
        // a restored entry needs its files back.
        var attachmentPaths = new List<string>();
        await using (var pathCommand = connection.CreateCommand())
        {
            pathCommand.CommandText = "SELECT LocalPath FROM DiaryAttachments WHERE DiaryEntryId = $id;";
            pathCommand.Parameters.AddWithValue("$id", id.ToString());
            await using var pathReader = await pathCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await pathReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                attachmentPaths.Add(pathReader.GetString(0));
            }
        }

        await using var attachmentCommand = connection.CreateCommand();
        attachmentCommand.CommandText = "DELETE FROM DiaryAttachments WHERE DiaryEntryId = $id;";
        attachmentCommand.Parameters.AddWithValue("$id", id.ToString());
        await attachmentCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        string? entryFolder = null;
        foreach (var path in attachmentPaths)
        {
            entryFolder ??= Path.GetDirectoryName(path);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // A file that refuses to die must not fail the purge;
                // it stays inert without a DiaryAttachments row.
            }
        }

        if (entryFolder is not null)
        {
            try
            {
                if (Directory.Exists(entryFolder) && !Directory.EnumerateFileSystemEntries(entryFolder).Any())
                {
                    Directory.Delete(entryFolder);
                }
            }
            catch
            {
                // Folder cleanup is cosmetic; ignore failures.
            }
        }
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

    private static DiaryEntry ReadEntry(SqliteDataReader reader)
    {
        return new DiaryEntry
        {
            Id = Guid.Parse(reader.GetString(0)),
            Title = reader.GetString(1),
            Content = reader.GetString(2),
            DiaryDate = DateOnly.Parse(reader.GetString(3)),
            BookId = Guid.Parse(reader.GetString(4)),
            CategoryId = reader.IsDBNull(5) ? null : Guid.Parse(reader.GetString(5)),
            Mood = reader.IsDBNull(6) ? null : reader.GetString(6),
            Weather = reader.IsDBNull(7) ? null : reader.GetString(7),
            IsPinned = reader.GetInt32(8) != 0,
            IsFavorite = reader.GetInt32(9) != 0,
            DeletedAt = reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10)),
            WordCount = reader.GetInt32(11),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(12)),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(13)),
            EditorMode = (EntryEditorMode)reader.GetInt32(14)
        };
    }
}
