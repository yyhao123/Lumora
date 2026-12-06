using Microsoft.Data.Sqlite;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Versioned SQLite schema migrations, tracked with <c>PRAGMA user_version</c>.
///
/// History:
/// - v1 (implicit, user_version 0 with existing tables): DiaryEntries with
///   only Id/Title/Content/CreatedAt/UpdatedAt, plus DiaryTags,
///   DiaryEntryTags and DiaryAttachments. The original code created these
///   with CREATE TABLE IF NOT EXISTS and never set user_version.
/// - v2 (Phase 0): DiaryEntries gains DiaryDate, BookId, CategoryId, Mood,
///   Weather, IsPinned, IsFavorite, DeletedAt, WordCount; new tables
///   DiaryBooks, DiaryCategories, AppSettings.
///
/// Rules: migrations run in place, never drop or recreate user tables, and
/// are idempotent (column existence is checked before ALTER TABLE) so a
/// half-migrated database can be migrated again safely.
/// </summary>
internal static class DatabaseMigrator
{
    public const int CurrentVersion = 2;

    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>Ensures the database behind an open connection is at <see cref="CurrentVersion"/>.</summary>
    public static async Task EnsureMigratedAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var version = await GetUserVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (version >= CurrentVersion)
            {
                // Cheap safety net: aux tables added in v2 might be missing if
                // the database was created by an early v2 build.
                await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (await TableExistsAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false))
            {
                await MigrateToV2Async(connection, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await CreateV2SchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, $"PRAGMA user_version = {CurrentVersion};", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Convenience overload that opens (and migrates) a database file.</summary>
    public static async Task EnsureMigratedAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the id of the first diary book, creating the default book when
    /// the DiaryBooks table is empty. Used by the v1→v2 backfill and by the
    /// repository when saving an entry that has no book yet.
    /// </summary>
    public static async Task<string> GetOrCreateDefaultBookIdAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Id FROM DiaryBooks ORDER BY CreatedAt ASC LIMIT 1;";
            var existing = await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (existing is string id && !string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        var bookId = Guid.NewGuid().ToString();
        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO DiaryBooks (Id, Name, CreatedAt)
            VALUES ($id, $name, $createdAt);
            """;
        insert.Parameters.AddWithValue("$id", bookId);
        insert.Parameters.AddWithValue("$name", "My Diary");
        insert.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return bookId;
    }

    private static async Task CreateV2SchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryBooks (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DiaryEntries (
                Id TEXT NOT NULL PRIMARY KEY,
                Title TEXT NOT NULL,
                Content TEXT NOT NULL,
                DiaryDate TEXT NOT NULL,
                BookId TEXT NOT NULL,
                CategoryId TEXT NULL,
                Mood TEXT NULL,
                Weather TEXT NULL,
                IsPinned INTEGER NOT NULL DEFAULT 0,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                DeletedAt TEXT NULL,
                WordCount INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_DiaryEntries_DiaryDate ON DiaryEntries (DiaryDate);
            """, cancellationToken).ConfigureAwait(false);

        await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        _ = await GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task MigrateToV2Async(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryBooks (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);

        var defaultBookId = await GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);

        var columns = await GetColumnNamesAsync(connection, "DiaryEntries", cancellationToken).ConfigureAwait(false);
        var additions = new (string Name, string Definition)[]
        {
            ("DiaryDate", "TEXT NULL"),
            ("BookId", "TEXT NULL"),
            ("CategoryId", "TEXT NULL"),
            ("Mood", "TEXT NULL"),
            ("Weather", "TEXT NULL"),
            ("IsPinned", "INTEGER NOT NULL DEFAULT 0"),
            ("IsFavorite", "INTEGER NOT NULL DEFAULT 0"),
            ("DeletedAt", "TEXT NULL"),
            ("WordCount", "INTEGER NOT NULL DEFAULT 0")
        };

        foreach (var (name, definition) in additions)
        {
            if (!columns.Contains(name))
            {
                await ExecuteAsync(connection, $"ALTER TABLE DiaryEntries ADD COLUMN {name} {definition};", cancellationToken).ConfigureAwait(false);
            }
        }

        // Backfill DiaryDate from the entry's CreatedAt as stored (its local
        // date in its own offset — the same rule the old ListByDateAsync used
        // with substr(CreatedAt, 1, 10)).
        await ExecuteAsync(connection, """
            UPDATE DiaryEntries
            SET DiaryDate = substr(CreatedAt, 1, 10)
            WHERE DiaryDate IS NULL OR DiaryDate = '';
            """, cancellationToken).ConfigureAwait(false);

        await using (var updateBook = connection.CreateCommand())
        {
            updateBook.CommandText = """
                UPDATE DiaryEntries
                SET BookId = $bookId
                WHERE BookId IS NULL OR BookId = '';
                """;
            updateBook.Parameters.AddWithValue("$bookId", defaultBookId);
            await updateBook.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await BackfillWordCountsAsync(connection, cancellationToken).ConfigureAwait(false);

        await ExecuteAsync(connection, """
            CREATE INDEX IF NOT EXISTS IX_DiaryEntries_DiaryDate ON DiaryEntries (DiaryDate);
            """, cancellationToken).ConfigureAwait(false);

        await CreateAuxTablesAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateAuxTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE IF NOT EXISTS DiaryTags (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL UNIQUE
            );

            CREATE TABLE IF NOT EXISTS DiaryEntryTags (
                EntryId TEXT NOT NULL,
                TagId TEXT NOT NULL,
                PRIMARY KEY (EntryId, TagId)
            );

            CREATE TABLE IF NOT EXISTS DiaryAttachments (
                Id TEXT NOT NULL PRIMARY KEY,
                DiaryEntryId TEXT NOT NULL,
                FileName TEXT NOT NULL,
                LocalPath TEXT NOT NULL,
                ContentType TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS DiaryCategories (
                Id TEXT NOT NULL PRIMARY KEY,
                BookId TEXT NOT NULL,
                Name TEXT NOT NULL,
                SortOrder INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT NOT NULL PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """, cancellationToken).ConfigureAwait(false);
    }

    private static async Task BackfillWordCountsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var rows = new List<(string Id, string Content)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Id, Content FROM DiaryEntries WHERE WordCount = 0 AND Content <> '';";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var (id, content) in rows)
        {
            var wordCount = TextStatistics.CountWords(content);
            if (wordCount == 0)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE DiaryEntries SET WordCount = $wordCount WHERE Id = $id;";
            update.Parameters.AddWithValue("$wordCount", wordCount);
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> GetUserVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(result);
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", tableName);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result) > 0;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
