using System.Text.Json;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Accounting;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite envelope store for accounting (schema v18). Rows are
/// sync bookkeeping + whole-payload ciphertext only — there is
/// no plaintext amount/category/date column to leak, index or
/// FTS. Ancestors travel as a JSON array (STJ source-gen).
/// </summary>
public sealed class SqliteAccountingStore : IAccountingStore
{
    private readonly string _connectionString;

    public SqliteAccountingStore(StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = options.DatabasePath,
        }.ToString();
    }

    private const string SelectColumns = """
        SELECT Id, Kind, VersionId, ParentVersionId, AncestorsJson,
               LogicalClock, DeviceId, Deleted, UpdatedAt, Cipher
        FROM AccountingRecords
        """;

    private const string UpsertSql = """
        INSERT INTO AccountingRecords
            (Id, Kind, VersionId, ParentVersionId, AncestorsJson,
             LogicalClock, DeviceId, Deleted, UpdatedAt, Cipher)
        VALUES
            ($id, $kind, $version, $parent, $ancestors,
             $clock, $device, $deleted, $updated, $cipher)
        ON CONFLICT(Id) DO UPDATE SET
            Kind = excluded.Kind,
            VersionId = excluded.VersionId,
            ParentVersionId = excluded.ParentVersionId,
            AncestorsJson = excluded.AncestorsJson,
            LogicalClock = excluded.LogicalClock,
            DeviceId = excluded.DeviceId,
            Deleted = excluded.Deleted,
            UpdatedAt = excluded.UpdatedAt,
            Cipher = excluded.Cipher;
        """;

    public async Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = SelectColumns + ";";
        return await ReadEnvelopesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asset-save fast path: two rows by primary key, not the whole table.</summary>
    public async Task<IReadOnlyList<AccountingEnvelopeDto>> LoadEnvelopesAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        var names = ids.Select((_, i) => $"$id{i}").ToList();
        command.CommandText = SelectColumns
            + $" WHERE Id IN ({string.Join(", ", names)});";
        var index = 0;
        foreach (var id in ids)
        {
            command.Parameters.AddWithValue(names[index++], id.ToString());
        }

        return await ReadEnvelopesAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> MaxLogicalClockAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COALESCE(MAX(LogicalClock), 0) FROM AccountingRecords;";
        var value = await command.ExecuteScalarAsync(cancellationToken)
            .ConfigureAwait(false);
        return value is long clock ? clock : 0;
    }

    private static async Task<List<AccountingEnvelopeDto>> ReadEnvelopesAsync(
        SqliteCommand command, CancellationToken cancellationToken)
    {
        var result = new List<AccountingEnvelopeDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new AccountingEnvelopeDto
            {
                Id = Guid.Parse(reader.GetString(0)),
                Kind = (AccountingRecordKind)reader.GetInt32(1),
                VersionId = reader.GetString(2),
                ParentVersionId = reader.IsDBNull(3) ? null : reader.GetString(3),
                Ancestors = JsonSerializer.Deserialize(
                                reader.GetString(4),
                                AccountingStoreJsonContext.Default.ListString) ?? [],
                LogicalClock = reader.GetInt64(5),
                DeviceId = reader.GetString(6),
                Deleted = reader.GetInt32(7) != 0,
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(8)),
                Cipher = reader.GetString(9),
            });
        }

        return result;
    }

    public async Task UpsertAsync(
        AccountingEnvelopeDto envelope, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = BuildUpsertCommand(connection, null, envelope);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One connection + one transaction for the whole batch: the
    /// asset save writes category + history point with a single
    /// journal commit/fsync instead of two, and the pair is atomic
    /// (a kill mid-save can no longer leave one without the other).
    /// </summary>
    public async Task UpsertManyAsync(
        IReadOnlyList<AccountingEnvelopeDto> envelopes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelopes);
        if (envelopes.Count == 0)
        {
            return;
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var envelope in envelopes)
        {
            await using var command = BuildUpsertCommand(connection, transaction, envelope);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static SqliteCommand BuildUpsertCommand(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        AccountingEnvelopeDto envelope)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = UpsertSql;
        command.Parameters.AddWithValue("$id", envelope.Id.ToString());
        command.Parameters.AddWithValue("$kind", (int)envelope.Kind);
        command.Parameters.AddWithValue("$version", envelope.VersionId);
        command.Parameters.AddWithValue(
            "$parent", (object?)envelope.ParentVersionId ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "$ancestors",
            JsonSerializer.Serialize(
                envelope.Ancestors, AccountingStoreJsonContext.Default.ListString));
        command.Parameters.AddWithValue("$clock", envelope.LogicalClock);
        command.Parameters.AddWithValue("$device", envelope.DeviceId);
        command.Parameters.AddWithValue("$deleted", envelope.Deleted ? 1 : 0);
        command.Parameters.AddWithValue("$updated", envelope.UpdatedAt.ToString("O"));
        command.Parameters.AddWithValue("$cipher", envelope.Cipher);
        return command;
    }

    public async Task<string?> GetKvAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM AccountingKv WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value as string;
    }

    public async Task SetKvAsync(
        string key, string value, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AccountingKv (Key, Value) VALUES ($key, $value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        return connection;
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(List<string>))]
internal sealed partial class AccountingStoreJsonContext
    : System.Text.Json.Serialization.JsonSerializerContext;
