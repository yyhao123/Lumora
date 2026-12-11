using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

public sealed class DiaryRepositoryTests
{
    [Fact]
    public async Task SaveAndListAsync_ReturnsPersistedEntry()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        var entry = new DiaryEntry
        {
            Title = "Test entry",
            Content = "Content"
        };

        await repository.SaveAsync(entry);

        var entries = await repository.ListAsync();

        Assert.Contains(entries, item => item.Id == entry.Id && item.Title == "Test entry");
    }

    [Fact]
    public async Task Migration_FromV1Database_PreservesRowsAndBackfillsDiaryDateAndBookId()
    {
        var databasePath = NewDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        // Build a v1-shaped database exactly as the pre-Phase-0 code created it.
        var tokyoEntryId = Guid.NewGuid();
        var utcEntryId = Guid.NewGuid();
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE DiaryEntries (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Content TEXT NOT NULL,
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
                """;
            await command.ExecuteNonQueryAsync();

            await InsertV1EntryAsync(connection, tokyoEntryId, "Tokyo entry", "one two three",
                "2026-04-10T09:34:18.0000000+08:00");
            await InsertV1EntryAsync(connection, utcEntryId, "Utc entry", "hello world",
                "2026-01-02T23:30:00.0000000+00:00");
        }

        // First repository use runs the v1 -> v2 migration in place.
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var entries = await repository.ListAsync();

        Assert.Equal(2, entries.Count);

        var tokyo = Assert.Single(entries, entry => entry.Id == tokyoEntryId);
        Assert.Equal(new DateOnly(2026, 4, 10), tokyo.DiaryDate);
        Assert.Equal(3, tokyo.WordCount);

        var utc = Assert.Single(entries, entry => entry.Id == utcEntryId);
        Assert.Equal(new DateOnly(2026, 1, 2), utc.DiaryDate);
        Assert.Equal(2, utc.WordCount);

        // Both rows backfilled to the same (default) diary book, which exists.
        Assert.NotEqual(Guid.Empty, tokyo.BookId);
        Assert.Equal(tokyo.BookId, utc.BookId);

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();

            await using var versionCommand = connection.CreateCommand();
            versionCommand.CommandText = "PRAGMA user_version;";
            Assert.Equal(13L, (long)(await versionCommand.ExecuteScalarAsync())!);

            await using var bookCommand = connection.CreateCommand();
            bookCommand.CommandText = "SELECT COUNT(*) FROM DiaryBooks WHERE Id = $id;";
            bookCommand.Parameters.AddWithValue("$id", tokyo.BookId.ToString());
            Assert.Equal(1L, (long)(await bookCommand.ExecuteScalarAsync())!);

            await using var categoryCommand = connection.CreateCommand();
            categoryCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'DiaryCategories';";
            Assert.Equal(1L, (long)(await categoryCommand.ExecuteScalarAsync())!);
        }

        // And the migrated rows are found through the new DiaryDate filter.
        var aprilEntries = await repository.ListByDateAsync(new DateOnly(2026, 4, 10));
        Assert.Contains(aprilEntries, entry => entry.Id == tokyoEntryId);
    }

    [Fact]
    public async Task ListByDateAsync_UsesDiaryDate_NotCreatedAt_AndAllowsMultipleEntriesPerDay()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var diaryDate = new DateOnly(2026, 5, 1);

        var first = new DiaryEntry
        {
            Title = "Morning",
            Content = "first entry",
            DiaryDate = diaryDate,
            CreatedAt = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero)
        };
        var second = new DiaryEntry
        {
            Title = "Evening",
            Content = "second entry",
            DiaryDate = diaryDate,
            CreatedAt = new DateTimeOffset(2026, 5, 1, 21, 0, 0, TimeSpan.Zero)
        };
        // Created on May 1st but belongs to May 2nd (back/forward-dated entry).
        var otherDay = new DiaryEntry
        {
            Title = "Dated May 2nd",
            Content = "created on the 1st, dated the 2nd",
            DiaryDate = new DateOnly(2026, 5, 2),
            CreatedAt = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero)
        };

        await repository.SaveAsync(first);
        await repository.SaveAsync(second);
        await repository.SaveAsync(otherDay);

        var mayFirst = await repository.ListByDateAsync(diaryDate);
        Assert.Equal(2, mayFirst.Count);
        Assert.Contains(mayFirst, entry => entry.Id == first.Id);
        Assert.Contains(mayFirst, entry => entry.Id == second.Id);

        var maySecond = await repository.ListByDateAsync(new DateOnly(2026, 5, 2));
        Assert.Contains(maySecond, entry => entry.Id == otherDay.Id);
        Assert.DoesNotContain(maySecond, entry => entry.Id == first.Id);

        // New fields round-trip and WordCount is maintained on save.
        var savedFirst = Assert.Single(mayFirst, entry => entry.Id == first.Id);
        Assert.Equal(2, savedFirst.WordCount);
        Assert.NotEqual(Guid.Empty, savedFirst.BookId);
        Assert.Equal(diaryDate, savedFirst.DiaryDate);
    }

    [Fact]
    public async Task DeleteAsync_SoftDeletes_EntryDisappearsFromLists()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        var entry = new DiaryEntry
        {
            Title = "To delete",
            Content = "soft delete me",
            DiaryDate = new DateOnly(2026, 6, 15)
        };
        await repository.SaveAsync(entry);
        await repository.DeleteAsync(entry.Id);

        Assert.Empty(await repository.ListAsync());
        Assert.Empty(await repository.ListByDateAsync(new DateOnly(2026, 6, 15)));
        Assert.Null(await repository.GetByIdAsync(entry.Id));

        // The row itself is still in the database, marked with DeletedAt.
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DeletedAt FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", entry.Id.ToString());
        var deletedAt = await command.ExecuteScalarAsync();
        Assert.IsType<string>(deletedAt);
    }

    private static string NewDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
    }

    private static async Task InsertV1EntryAsync(
        SqliteConnection connection, Guid id, string title, string content, string createdAt)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryEntries (Id, Title, Content, CreatedAt, UpdatedAt)
            VALUES ($id, $title, $content, $createdAt, $createdAt);
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$content", content);
        command.Parameters.AddWithValue("$createdAt", createdAt);
        await command.ExecuteNonQueryAsync();
    }
}
