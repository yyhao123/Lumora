using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B1, schema v5: a fresh database lands on v5 with the
/// SshKnownHosts table and the PasswordEntries.EntryType column; a v4
/// database (the shipped vault schema) upgrades in place with its
/// entries preserved and defaulted to 'login'. On top of that, the
/// vault stores ssh-host entries under the type discriminator, the
/// repository filters by type WITHOUT decrypting, and no ssh-host
/// content field ever appears as plaintext in the database file
/// (the plan's B1 acceptance spot-check).
/// </summary>
public sealed class SshMigrationV5Tests
{
    private const string MasterPassword = "master password ssh";

    [Fact]
    public async Task FreshDatabase_MigratesToV5_WithKnownHostsTableAndEntryTypeColumn()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(databasePath));

        Assert.Empty(await repository.ListAsync());
        Assert.Equal(21L, await GetUserVersionAsync(databasePath)); // v21 = single-file data package

        var tables = await GetTableNamesAsync(databasePath);
        Assert.Contains("SshKnownHosts", tables);

        var entryColumns = await GetColumnNamesAsync(databasePath, "PasswordEntries");
        Assert.Contains("EntryType", entryColumns);

        var hostColumns = await GetColumnNamesAsync(databasePath, "SshKnownHosts");
        Assert.Contains("Host", hostColumns);
        Assert.Contains("Port", hostColumns);
        Assert.Contains("KeyType", hostColumns);
        Assert.Contains("FingerprintSha256", hostColumns);
        Assert.Contains("FirstSeenAt", hostColumns);
        Assert.Contains("LastSeenAt", hostColumns);
    }

    [Fact]
    public async Task V4Database_UpgradesToV5_PreservingEntriesAsLogin()
    {
        var databasePath = NewDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        var entryId = Guid.NewGuid();

        // Build a v4-shaped database: the vault tables exactly as the
        // v4 migration created them (no EntryType, no SshKnownHosts),
        // one entry row, user_version stamped 4.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE PasswordVaultMeta (
                    Id INTEGER NOT NULL PRIMARY KEY CHECK (Id = 1),
                    FormatVersion INTEGER NOT NULL,
                    KdfParameters TEXT NOT NULL,
                    WrappedVaultKey BLOB NOT NULL,
                    VerificationBlob BLOB NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );

                CREATE TABLE PasswordEntries (
                    Id TEXT NOT NULL PRIMARY KEY,
                    CipherBlob BLOB NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL,
                    DeletedAt TEXT NULL
                );

                PRAGMA user_version = 4;
                """;
            await command.ExecuteNonQueryAsync();

            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO PasswordEntries (Id, CipherBlob, CreatedAt, UpdatedAt, DeletedAt)
                VALUES ($id, $blob, $now, $now, NULL);
                """;
            insert.Parameters.AddWithValue("$id", entryId.ToString());
            insert.Parameters.AddWithValue("$blob", new byte[] { 7, 8, 9 });
            insert.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await insert.ExecuteNonQueryAsync();
        }

        // First vault use runs the v5 step only.
        var repository = new SqlitePasswordVaultRepository(new StorageOptions(databasePath));
        var entries = await repository.ListEntriesAsync();

        Assert.Equal(21L, await GetUserVersionAsync(databasePath)); // v21 = single-file data package
        var entry = Assert.Single(entries);
        Assert.Equal(entryId, entry.Id);
        Assert.Equal(VaultEntryTypes.Login, entry.EntryType);
        Assert.Equal(new byte[] { 7, 8, 9 }, entry.CipherBlob);
        Assert.Contains("SshKnownHosts", await GetTableNamesAsync(databasePath));
        Assert.Contains("EntryType", await GetColumnNamesAsync(databasePath, "PasswordEntries"));

        // And the type filter sees the migrated row as a login entry.
        Assert.Single(await repository.ListEntriesByTypeAsync(VaultEntryTypes.Login));
        Assert.Empty(await repository.ListEntriesByTypeAsync(VaultEntryTypes.SshHost));
    }

    [Fact]
    public async Task Vault_StoresSshHostEntries_FilteredByType_AndDecryptable()
    {
        var databasePath = NewDatabasePath();
        var options = new StorageOptions(databasePath);
        var repository = new SqlitePasswordVaultRepository(options);
        var session = new VaultSession(repository);
        await session.InitializeAsync();
        await session.CreateVaultAsync(MasterPassword);

        var loginPayload = new PasswordEntryPayload { Title = "Mail", Username = "leon@example.com", Password = "pw1" };
        var loginRecord = new PasswordEntryRecord
        {
            EntryType = VaultEntryTypes.Login,
            CipherBlob = session.EncryptPayload(loginPayload.Serialize()),
        };
        await repository.SaveEntryAsync(loginRecord);

        var hostPayload = new SshHostEntryPayload
        {
            Name = "Orange Pi",
            Host = "ssh-host-marker.example.com",
            Port = 2222,
            Username = "ssh-user-marker",
            AuthMethod = SshAuthMethod.Password,
            Password = "ssh-password-marker",
        };
        var hostRecord = new PasswordEntryRecord
        {
            EntryType = VaultEntryTypes.SshHost,
            CipherBlob = session.EncryptPayload(hostPayload.Serialize()),
        };
        await repository.SaveEntryAsync(hostRecord);

        // Unfiltered list sees both; type filters see exactly their own.
        Assert.Equal(2, (await repository.ListEntriesAsync()).Count);
        var hosts = await repository.ListEntriesByTypeAsync(VaultEntryTypes.SshHost);
        var host = Assert.Single(hosts);
        Assert.Equal(hostRecord.Id, host.Id);
        Assert.Single(await repository.ListEntriesByTypeAsync(VaultEntryTypes.Login));

        // The stored blob decrypts back to the full payload.
        var restored = SshHostEntryPayload.Deserialize(session.DecryptPayload(host.CipherBlob));
        Assert.Equal(hostPayload.Name, restored.Name);
        Assert.Equal(hostPayload.Host, restored.Host);
        Assert.Equal(hostPayload.Port, restored.Port);
        Assert.Equal(hostPayload.Username, restored.Username);
        Assert.Equal(hostPayload.Password, restored.Password);
    }

    [Fact]
    public async Task SshHostContent_NeverAppearsAsPlaintextInTheDatabaseFile()
    {
        var databasePath = NewDatabasePath();
        var options = new StorageOptions(databasePath);
        var repository = new SqlitePasswordVaultRepository(options);
        var session = new VaultSession(repository);
        await session.InitializeAsync();
        await session.CreateVaultAsync(MasterPassword);

        var hostPayload = new SshHostEntryPayload
        {
            Name = "Marker Host",
            Host = "ssh-host-marker.example.com",
            Port = 2222,
            Username = "ssh-user-marker",
            AuthMethod = SshAuthMethod.Password,
            Password = "ssh-password-marker",
            Notes = "ssh-notes-marker",
        };
        await repository.SaveEntryAsync(new PasswordEntryRecord
        {
            EntryType = VaultEntryTypes.SshHost,
            CipherBlob = session.EncryptPayload(hostPayload.Serialize()),
        });
        session.Lock();

        // Spot-check per the B1 acceptance bar: scan the raw database
        // file for every distinctive content string. Only the type
        // discriminator ('ssh-host') may appear in plaintext — content
        // may not. (The scan is over the whole file, not just the row,
        // so freelist/WAL leftovers would be caught too; the database
        // runs in delete-journal mode here, so the file is complete.)
        await using var file = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var raw = new MemoryStream();
        await file.CopyToAsync(raw);
        var fileBytes = raw.ToArray();
        foreach (var marker in new[]
        {
            "ssh-host-marker.example.com",
            "ssh-user-marker",
            "ssh-password-marker",
            "ssh-notes-marker",
            "Marker Host",
        })
        {
            Assert.False(
                ContainsSubsequence(fileBytes, Encoding.UTF8.GetBytes(marker)),
                $"Plaintext leak: '{marker}' found in the database file.");
        }

        Assert.True(ContainsSubsequence(fileBytes, Encoding.UTF8.GetBytes(VaultEntryTypes.SshHost)));
    }

    private static bool ContainsSubsequence(byte[] haystack, byte[] needle)
    {
        return haystack.AsSpan().IndexOf(needle) >= 0;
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
