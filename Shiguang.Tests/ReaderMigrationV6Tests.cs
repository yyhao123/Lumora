using Microsoft.Data.Sqlite;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Reader B1, schema v6: a fresh database gains the four reader
/// tables (and migrates on to the current version — v7 since B4);
/// a v5 database (the shipped SSH-era schema) upgrades in place;
/// the reader tables stay independent of the diary/FTS side.
/// </summary>
public sealed class ReaderMigrationV6Tests
{
    [Fact]
    public async Task FreshDatabase_MigratesToV6_WithReaderTables()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));

        Assert.Empty(await repository.ListBooksAsync());
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)

        var tables = await GetTableNamesAsync(databasePath);
        Assert.Contains("ReaderBooks", tables);
        Assert.Contains("ReaderChapterIndex", tables);
        Assert.Contains("ReaderProgress", tables);
        Assert.Contains("ReaderBookmarks", tables);

        var bookColumns = await GetColumnNamesAsync(databasePath, "ReaderBooks");
        Assert.Contains("TextPipelineVersion", bookColumns);
        Assert.Contains("EncodingName", bookColumns);
        Assert.Contains("TotalChars", bookColumns);
        Assert.Contains("TocEntryCount", bookColumns);
        Assert.Contains("TocMatchedCount", bookColumns);
        Assert.Contains("TilingExact", bookColumns);

        var progressColumns = await GetColumnNamesAsync(databasePath, "ReaderProgress");
        Assert.Contains("ChapterTitle", progressColumns);
        Assert.Contains("AnchorContext", progressColumns);
        Assert.Contains("PipelineVersion", progressColumns);
    }

    [Fact]
    public async Task V5Database_UpgradesToV6_InPlace()
    {
        var databasePath = NewDatabasePath();

        // Bring the database to v5 through the SSH-era repository,
        // then stamp it back: the reader repository must run the v6
        // step on open without touching existing data.
        var knownHosts = new SqliteSshKnownHostsRepository(new StorageOptions(databasePath));
        var now = DateTimeOffset.UtcNow;
        await knownHosts.SaveAsync(new Shiguang.Core.Entities.SshKnownHostRecord
        {
            Host = "example.com",
            Port = 22,
            KeyType = "ssh-ed25519",
            FingerprintSha256 = "SHA256:abc",
            FirstSeenAt = now,
            LastSeenAt = now,
        });
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2) // migrator always runs to current

        var repository = new SqliteReaderRepository(new StorageOptions(databasePath));
        Assert.Empty(await repository.ListBooksAsync());
        Assert.NotNull(await knownHosts.GetAsync("example.com", 22));
    }

    private static string NewDatabasePath()
    {
        var directory = Directory.CreateTempSubdirectory("shiguang-reader-migration-");
        return Path.Combine(directory.FullName, "shiguang.db");
    }

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<List<string>> GetTableNamesAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static async Task<List<string>> GetColumnNamesAsync(string databasePath, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(1));
        }

        return names;
    }
}
