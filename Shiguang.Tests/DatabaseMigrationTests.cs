using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Guards the registry-based migration dispatch in DatabaseMigrator:
/// every registered step runs exactly when the database is below its
/// target version, and re-running migrations is a no-op.
/// </summary>
public sealed class DatabaseMigrationTests
{
    [Fact]
    public async Task FreshDatabase_IsMigratedToCurrentVersion()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        await repository.SaveAsync(new DiaryEntry { Title = "Fresh", Content = "new database" });

        Assert.Equal(21L, await GetUserVersionAsync(databasePath)); // v21 = single-file data package

        // The v2 columns exist on a fresh database.
        var columns = await GetColumnNamesAsync(databasePath, "DiaryEntries");
        Assert.Contains("DiaryDate", columns);
        Assert.Contains("BookId", columns);
        Assert.Contains("DeletedAt", columns);
        Assert.Contains("WordCount", columns);
        // The v11 column (Phase 2 package D) exists too.
        Assert.Contains("EditorMode", columns);
    }

    [Fact]
    public async Task DatabaseAtV2_RunsOnlyTheV3Step_AndSearchFindsBackfilledEntries()
    {
        var databasePath = NewDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        var entryId = Guid.NewGuid();
        var bookId = Guid.NewGuid();

        // Build a v2-shaped database: full v2 entry columns and aux
        // tables, one entry, user_version stamped 2, no FTS index yet.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE DiaryBooks (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE DiaryEntries (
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

                CREATE TABLE DiaryTags (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL UNIQUE
                );

                CREATE TABLE DiaryEntryTags (
                    EntryId TEXT NOT NULL,
                    TagId TEXT NOT NULL,
                    PRIMARY KEY (EntryId, TagId)
                );

                CREATE TABLE DiaryAttachments (
                    Id TEXT NOT NULL PRIMARY KEY,
                    DiaryEntryId TEXT NOT NULL,
                    FileName TEXT NOT NULL,
                    LocalPath TEXT NOT NULL,
                    ContentType TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE DiaryCategories (
                    Id TEXT NOT NULL PRIMARY KEY,
                    BookId TEXT NOT NULL,
                    Name TEXT NOT NULL,
                    SortOrder INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE AppSettings (
                    Key TEXT NOT NULL PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                INSERT INTO DiaryBooks (Id, Name, CreatedAt)
                VALUES ($bookId, 'My Diary', '2026-01-01T00:00:00.0000000+00:00');

                PRAGMA user_version = 2;
                """;
            command.Parameters.AddWithValue("$bookId", bookId.ToString());
            await command.ExecuteNonQueryAsync();

            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO DiaryEntries
                    (Id, Title, Content, DiaryDate, BookId, WordCount, CreatedAt, UpdatedAt)
                VALUES
                    ($id, 'V2 entry', 'searchable migration content', '2026-03-03', $bookId, 3,
                     '2026-03-03T10:00:00.0000000+00:00', '2026-03-03T10:00:00.0000000+00:00');
                """;
            insert.Parameters.AddWithValue("$id", entryId.ToString());
            insert.Parameters.AddWithValue("$bookId", bookId.ToString());
            await insert.ExecuteNonQueryAsync();
        }

        // First use runs the remaining (v3) step only.
        var options = new StorageOptions(databasePath);
        var repository = new SqliteDiaryRepository(options);
        var entries = await repository.ListAsync();
        Assert.Contains(entries, entry => entry.Id == entryId);
        Assert.Equal(21L, await GetUserVersionAsync(databasePath)); // v21 = single-file data package

        // The v3 step backfilled the search index (or the LIKE fallback):
        // either way the pre-migration entry is findable by content.
        var search = new SqliteDiarySearchService(options);
        var results = await search.SearchAsync(new Shiguang.Core.Entries.DiarySearchQuery("searchable"));
        Assert.Contains(results, result => result.EntryId == entryId);
    }

    [Fact]
    public async Task Migration_IsIdempotent_AcrossRepositoryInstances()
    {
        var databasePath = NewDatabasePath();
        var options = new StorageOptions(databasePath);
        var entry = new DiaryEntry { Title = "Keep me", Content = "idempotent content" };

        var first = new SqliteDiaryRepository(options);
        await first.SaveAsync(entry);

        // A second instance re-runs EnsureMigratedAsync against the
        // already-current database: no error, no data change.
        var second = new SqliteDiaryRepository(options);
        var entries = await second.ListAsync();

        Assert.Contains(entries, item => item.Id == entry.Id && item.Title == "Keep me");
        Assert.Equal(21L, await GetUserVersionAsync(databasePath)); // v21 = single-file data package
    }

    [Fact]
    public async Task MigratedCache_SkipsSafetyNet_ButRecreatedDatabaseMigrates()
    {
        // 2026-12-23 exit freeze: after the first full ensure in
        // this process, later opens skip the gate + safety-net
        // DDL (only a PRAGMA user_version guard remains). A
        // database deleted and recreated at the same path must
        // still migrate from scratch — the guard sees
        // user_version 0 and the cache cannot skip it.
        var databasePath = NewDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        await DatabaseMigrator.EnsureMigratedAsync(databasePath);
        Assert.Equal(21L, await GetUserVersionAsync(databasePath));

        // Cache hit: dropping an aux table is NOT repaired by the
        // next ensure (proves gate + DDL were skipped)…
        await ExecuteAsync(databasePath, "DROP TABLE AppSettings;");
        await DatabaseMigrator.EnsureMigratedAsync(databasePath);
        Assert.False(await TableExistsAsync(databasePath, "AppSettings"));

        // …until the cache entry is invalidated.
        DatabaseMigrator.InvalidateMigratedCache(databasePath);
        await DatabaseMigrator.EnsureMigratedAsync(databasePath);
        Assert.True(await TableExistsAsync(databasePath, "AppSettings"));

        // Same path, brand-new file: full migration runs again.
        SqliteConnection.ClearAllPools();
        File.Delete(databasePath);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            if (File.Exists(databasePath + suffix))
            {
                File.Delete(databasePath + suffix);
            }
        }

        await DatabaseMigrator.EnsureMigratedAsync(databasePath);
        Assert.Equal(21L, await GetUserVersionAsync(databasePath));
        Assert.True(await TableExistsAsync(databasePath, "DiaryEntries"));
        Assert.True(await TableExistsAsync(databasePath, "AccountingRecords"));
    }

    private static async Task ExecuteAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TableExistsAsync(string databasePath, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", table);
        return (long)(await command.ExecuteScalarAsync())! > 0;
    }

    [Fact]
    public async Task CurrentVersionDatabase_RelaunchEnsure_DoesNotWriteFile()
    {
        // Startup fast path (2026-12-23): relaunching an
        // already-migrated package must not re-run the
        // safety-net DDL. Simulate a fresh process by dropping
        // the migrated cache, then prove the file is untouched
        // (hash + mtime) and the ensure is quick.
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        await repository.SaveAsync(new DiaryEntry { Title = "Fast", Content = "relaunch" });
        SqliteConnection.ClearAllPools();

        var before = await File.ReadAllBytesAsync(databasePath);
        var beforeWrite = File.GetLastWriteTimeUtc(databasePath);
        DatabaseMigrator.InvalidateMigratedCache(databasePath);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await DatabaseMigrator.EnsureMigratedAsync(databasePath);
        watch.Stop();
        SqliteConnection.ClearAllPools();

        Assert.Equal(before, await File.ReadAllBytesAsync(databasePath));
        Assert.Equal(beforeWrite, File.GetLastWriteTimeUtc(databasePath));
        Assert.True(watch.ElapsedMilliseconds < 1000,
            $"relaunch ensure took {watch.ElapsedMilliseconds}ms");
    }

    private static string NewDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
    }

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(string databasePath, string tableName)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }
}
