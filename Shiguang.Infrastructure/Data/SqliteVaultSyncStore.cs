using System.Text.Json;
using Microsoft.Data.Sqlite;
using Shiguang.Core.VaultSync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite backing for vault sync (schema v16). Version/conflict
/// records are stored as source-generated JSON; the apply path
/// commits entry rows + sync states + conflicts + KV + meta in
/// ONE transaction (see <see cref="VaultSyncApply"/> for why
/// atomicity is a correctness requirement, not a nicety).
/// </summary>
public sealed class SqliteVaultSyncStore : IVaultSyncLocalStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public SqliteVaultSyncStore(StorageOptions options)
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

    public async Task<VaultSyncLocalState> LoadAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var states = new List<VaultEntryVersionDto>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT VersionJson FROM VaultSyncEntryState;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var version = JsonSerializer.Deserialize(
                    reader.GetString(0), VaultSyncJsonContext.Default.VaultEntryVersionDto);
                if (version is not null)
                {
                    states.Add(version);
                }
            }
        }

        var conflicts = new List<VaultConflictDto>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT ConflictJson FROM VaultSyncConflicts;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var conflict = JsonSerializer.Deserialize(
                    reader.GetString(0), VaultSyncJsonContext.Default.VaultConflictDto);
                if (conflict is not null)
                {
                    conflicts.Add(conflict);
                }
            }
        }

        var kv = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Key, Value FROM VaultSyncKv;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                kv[reader.GetString(0)] = reader.GetString(1);
            }
        }

        return new VaultSyncLocalState(states, conflicts, kv);
    }

    public async Task ApplyAsync(VaultSyncApply apply, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(apply);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        async Task ExecAsync(string sql, params (string Name, object Value)[] parameters)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                command.Parameters.AddWithValue(name, value);
            }

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (apply.WipeVaultFirst)
        {
            await ExecAsync("""
                DELETE FROM PasswordEntries;
                DELETE FROM PasswordVaultMeta;
                DELETE FROM VaultSyncEntryState;
                DELETE FROM VaultSyncConflicts;
                DELETE FROM VaultSyncKv;
                """).ConfigureAwait(false);
        }

        foreach (var row in apply.EntryRows)
        {
            await ExecAsync("""
                INSERT INTO PasswordEntries (Id, EntryType, CipherBlob, CreatedAt, UpdatedAt, DeletedAt)
                VALUES ($id, $entryType, $cipherBlob, $createdAt, $updatedAt, $deletedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    EntryType = excluded.EntryType,
                    CipherBlob = excluded.CipherBlob,
                    UpdatedAt = excluded.UpdatedAt,
                    DeletedAt = excluded.DeletedAt;
                """,
                ("$id", row.Id.ToString()),
                ("$entryType", row.EntryType),
                ("$cipherBlob", row.CipherBlob),
                ("$createdAt", row.CreatedAt.ToString("O")),
                ("$updatedAt", row.UpdatedAt.ToString("O")),
                ("$deletedAt", row.DeletedAt?.ToString("O") ?? (object)DBNull.Value))
                .ConfigureAwait(false);
        }

        foreach (var state in apply.EntryStates)
        {
            await ExecAsync("""
                INSERT INTO VaultSyncEntryState (EntryId, VersionJson)
                VALUES ($entryId, $json)
                ON CONFLICT(EntryId) DO UPDATE SET VersionJson = excluded.VersionJson;
                """,
                ("$entryId", state.EntryId.ToString()),
                ("$json", JsonSerializer.Serialize(
                    state, VaultSyncJsonContext.Default.VaultEntryVersionDto)))
                .ConfigureAwait(false);
        }

        foreach (var conflict in apply.Conflicts)
        {
            await ExecAsync("""
                INSERT INTO VaultSyncConflicts (ConflictId, EntryId, State, ConflictJson)
                VALUES ($conflictId, $entryId, $state, $json)
                ON CONFLICT(ConflictId) DO UPDATE SET
                    State = excluded.State,
                    ConflictJson = excluded.ConflictJson;
                """,
                ("$conflictId", conflict.ConflictId),
                ("$entryId", conflict.EntryId.ToString()),
                ("$state", (int)conflict.State),
                ("$json", JsonSerializer.Serialize(
                    conflict, VaultSyncJsonContext.Default.VaultConflictDto)))
                .ConfigureAwait(false);
        }

        if (apply.Meta is { } meta)
        {
            await ExecAsync("""
                INSERT INTO PasswordVaultMeta (Id, FormatVersion, KdfParameters, WrappedVaultKey, VerificationBlob, CreatedAt, UpdatedAt)
                VALUES (1, $formatVersion, $kdfParameters, $wrappedVaultKey, $verificationBlob, $createdAt, $updatedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    FormatVersion = excluded.FormatVersion,
                    KdfParameters = excluded.KdfParameters,
                    WrappedVaultKey = excluded.WrappedVaultKey,
                    VerificationBlob = excluded.VerificationBlob,
                    UpdatedAt = excluded.UpdatedAt;
                """,
                ("$formatVersion", meta.FormatVersion),
                ("$kdfParameters", meta.KdfParameters),
                ("$wrappedVaultKey", meta.WrappedVaultKey),
                ("$verificationBlob", meta.VerificationBlob),
                ("$createdAt", meta.CreatedAt.ToString("O")),
                ("$updatedAt", meta.UpdatedAt.ToString("O")))
                .ConfigureAwait(false);
        }

        foreach (var (key, value) in apply.Kv)
        {
            if (value is null)
            {
                await ExecAsync(
                    "DELETE FROM VaultSyncKv WHERE Key = $key;", ("$key", key))
                    .ConfigureAwait(false);
            }
            else
            {
                await ExecAsync("""
                    INSERT INTO VaultSyncKv (Key, Value) VALUES ($key, $value)
                    ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                    """,
                    ("$key", key), ("$value", value)).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SetKvAsync(
        IReadOnlyDictionary<string, string?> values,
        CancellationToken cancellationToken = default) =>
        ApplyAsync(
            new VaultSyncApply
            {
                Kv = new Dictionary<string, string?>(values, StringComparer.Ordinal),
            },
            cancellationToken);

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
