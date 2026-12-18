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

    public async Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Kind, VersionId, ParentVersionId, AncestorsJson,
                   LogicalClock, DeviceId, Deleted, UpdatedAt, Cipher
            FROM AccountingRecords;
            """;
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
        await using var command = connection.CreateCommand();
        command.CommandText = """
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
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
