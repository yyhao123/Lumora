using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Stage-2 vault data layer: the v4 migration creates the vault tables
/// (on fresh databases and on v3 databases alike), and the repository
/// round-trips key material and cipher blobs verbatim — it must never
/// need to know what is inside a blob.
/// </summary>
public sealed class PasswordVaultRepositoryTests
{
    [Fact]
    public async Task FreshDatabase_MigratesToCurrentVersion_WithVaultTables()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqlitePasswordVaultRepository(new StorageOptions(databasePath));

        Assert.Null(await repository.GetMetaAsync());
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)

        var tables = await GetTableNamesAsync(databasePath);
        Assert.Contains("PasswordVaultMeta", tables);
        Assert.Contains("PasswordEntries", tables);
    }

    [Fact]
    public async Task Meta_RoundTrips_AndSaveReplacesTheSingleRow()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqlitePasswordVaultRepository(new StorageOptions(databasePath));
        var now = DateTimeOffset.UtcNow;
        var meta = new PasswordVaultMetaRecord(
            FormatVersion: 1,
            KdfParameters: VaultKdfParameters.CreateDefault().Serialize(),
            WrappedVaultKey: [1, 2, 3, 4],
            VerificationBlob: [5, 6, 7, 8],
            CreatedAt: now,
            UpdatedAt: now);

        await repository.SaveMetaAsync(meta);
        var loaded = await repository.GetMetaAsync();

        Assert.NotNull(loaded);
        Assert.Equal(meta.KdfParameters, loaded!.KdfParameters);
        Assert.Equal(meta.WrappedVaultKey, loaded.WrappedVaultKey);
        Assert.Equal(meta.VerificationBlob, loaded.VerificationBlob);

        // A master-password change saves new material over the same row.
        var replaced = meta with { WrappedVaultKey = [9, 9, 9], UpdatedAt = now.AddMinutes(1) };
        await repository.SaveMetaAsync(replaced);
        var reloaded = await repository.GetMetaAsync();
        Assert.Equal([9, 9, 9], reloaded!.WrappedVaultKey);
        Assert.Equal(meta.CreatedAt, reloaded.CreatedAt);
    }

    [Fact]
    public async Task Entries_SaveListGet_AndSoftDelete()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqlitePasswordVaultRepository(new StorageOptions(databasePath));
        var first = new PasswordEntryRecord { CipherBlob = [10, 20, 30] };
        var second = new PasswordEntryRecord { CipherBlob = [40, 50] };

        await repository.SaveEntryAsync(first);
        await repository.SaveEntryAsync(second);

        var listed = await repository.ListEntriesAsync();
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, entry => entry.Id == first.Id && entry.CipherBlob.SequenceEqual(first.CipherBlob));

        // Upsert: same id, new blob.
        first.CipherBlob = [99];
        first.UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(5);
        await repository.SaveEntryAsync(first);
        var fetched = await repository.GetEntryAsync(first.Id);
        Assert.NotNull(fetched);
        Assert.Equal([99], fetched!.CipherBlob);

        await repository.SoftDeleteEntryAsync(second.Id, DateTimeOffset.UtcNow);
        Assert.Null(await repository.GetEntryAsync(second.Id));
        Assert.Single(await repository.ListEntriesAsync());
    }

    [Fact]
    public async Task DatabaseAtV3_GainsVaultTables_AndKeepsDiaryData()
    {
        var databasePath = NewDatabasePath();

        // Bring a database to v3 through the diary repository, then stamp
        // it back to 3 explicitly (it already is) and add a diary entry.
        var options = new StorageOptions(databasePath);
        var diaryRepository = new SqliteDiaryRepository(options);
        var entry = new DiaryEntry { Title = "Before vault", Content = "diary body" };
        await diaryRepository.SaveAsync(entry);
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)

        // Simulate a pre-v4 database: drop the vault tables and rewind
        // the version stamp, as a real v3-era install would look.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE PasswordVaultMeta;
                DROP TABLE PasswordEntries;
                PRAGMA user_version = 3;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var vaultRepository = new SqlitePasswordVaultRepository(options);
        Assert.Null(await vaultRepository.GetMetaAsync());
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)

        var tables = await GetTableNamesAsync(databasePath);
        Assert.Contains("PasswordVaultMeta", tables);
        Assert.Contains("PasswordEntries", tables);

        // The diary side is untouched by the v4 step.
        var entries = await diaryRepository.ListAsync();
        Assert.Contains(entries, item => item.Id == entry.Id);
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

    private static async Task<HashSet<string>> GetTableNamesAsync(string databasePath)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }
}
