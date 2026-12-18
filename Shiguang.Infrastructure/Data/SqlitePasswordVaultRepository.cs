using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite backing for the password vault (schema v5). Stores the wrapped
/// key material and per-entry cipher blobs verbatim — this class never
/// decrypts, logs or indexes entry content.
/// </summary>
public sealed class SqlitePasswordVaultRepository : IPasswordVaultRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public SqlitePasswordVaultRepository(StorageOptions options)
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

    public async Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT FormatVersion, KdfParameters, WrappedVaultKey, VerificationBlob, CreatedAt, UpdatedAt
            FROM PasswordVaultMeta
            WHERE Id = 1;
            """;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new PasswordVaultMetaRecord(
            reader.GetInt32(0),
            reader.GetString(1),
            (byte[])reader.GetValue(2),
            (byte[])reader.GetValue(3),
            DateTimeOffset.Parse(reader.GetString(4)),
            DateTimeOffset.Parse(reader.GetString(5)));
    }

    public async Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PasswordVaultMeta (Id, FormatVersion, KdfParameters, WrappedVaultKey, VerificationBlob, CreatedAt, UpdatedAt)
            VALUES (1, $formatVersion, $kdfParameters, $wrappedVaultKey, $verificationBlob, $createdAt, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                FormatVersion = excluded.FormatVersion,
                KdfParameters = excluded.KdfParameters,
                WrappedVaultKey = excluded.WrappedVaultKey,
                VerificationBlob = excluded.VerificationBlob,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$formatVersion", meta.FormatVersion);
        command.Parameters.AddWithValue("$kdfParameters", meta.KdfParameters);
        command.Parameters.AddWithValue("$wrappedVaultKey", meta.WrappedVaultKey);
        command.Parameters.AddWithValue("$verificationBlob", meta.VerificationBlob);
        command.Parameters.AddWithValue("$createdAt", meta.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", meta.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, EntryType, CipherBlob, CreatedAt, UpdatedAt, DeletedAt
            FROM PasswordEntries
            WHERE DeletedAt IS NULL
            ORDER BY UpdatedAt DESC;
            """;

        var entries = new List<PasswordEntryRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(string entryType, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryType);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, EntryType, CipherBlob, CreatedAt, UpdatedAt, DeletedAt
            FROM PasswordEntries
            WHERE DeletedAt IS NULL AND EntryType = $entryType
            ORDER BY UpdatedAt DESC;
            """;
        command.Parameters.AddWithValue("$entryType", entryType);

        var entries = new List<PasswordEntryRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, EntryType, CipherBlob, CreatedAt, UpdatedAt, DeletedAt
            FROM PasswordEntries
            WHERE Id = $id AND DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    public async Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PasswordEntries (Id, EntryType, CipherBlob, CreatedAt, UpdatedAt, DeletedAt)
            VALUES ($id, $entryType, $cipherBlob, $createdAt, $updatedAt, $deletedAt)
            ON CONFLICT(Id) DO UPDATE SET
                EntryType = excluded.EntryType,
                CipherBlob = excluded.CipherBlob,
                UpdatedAt = excluded.UpdatedAt,
                DeletedAt = excluded.DeletedAt;
            """;
        command.Parameters.AddWithValue("$id", entry.Id.ToString());
        command.Parameters.AddWithValue("$entryType", entry.EntryType);
        command.Parameters.AddWithValue("$cipherBlob", entry.CipherBlob);
        command.Parameters.AddWithValue("$createdAt", entry.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", entry.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$deletedAt", entry.DeletedAt?.ToString("O") ?? (object)DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE PasswordEntries
            SET DeletedAt = $deletedAt, UpdatedAt = $deletedAt
            WHERE Id = $id AND DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        command.Parameters.AddWithValue("$deletedAt", deletedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PasswordEntryRecord>> ListAllEntriesAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, EntryType, CipherBlob, CreatedAt, UpdatedAt, DeletedAt
            FROM PasswordEntries
            ORDER BY UpdatedAt DESC;
            """;

        var entries = new List<PasswordEntryRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task DestroyVaultAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            DELETE FROM PasswordEntries;
            DELETE FROM PasswordVaultMeta;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static PasswordEntryRecord ReadEntry(SqliteDataReader reader)
    {
        return new PasswordEntryRecord
        {
            Id = Guid.Parse(reader.GetString(0)),
            EntryType = reader.GetString(1),
            CipherBlob = (byte[])reader.GetValue(2),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(3)),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(4)),
            DeletedAt = reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5)),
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
