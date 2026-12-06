using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite backing for TOFU host-key trust (schema v5, table
/// SshKnownHosts). The data is public host-key material, so — unlike
/// the vault repository — this class works fully in plaintext and never
/// touches vault state; trust checks can run while the vault is locked.
/// </summary>
public sealed class SqliteSshKnownHostsRepository : ISshKnownHostsRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public SqliteSshKnownHostsRepository(StorageOptions options)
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

    public async Task<SshKnownHostRecord?> GetAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Host, Port, KeyType, FingerprintSha256, FirstSeenAt, LastSeenAt
            FROM SshKnownHosts
            WHERE Host = $host AND Port = $port;
            """;
        command.Parameters.AddWithValue("$host", NormalizeHost(host));
        command.Parameters.AddWithValue("$port", port);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
    }

    public async Task<IReadOnlyList<SshKnownHostRecord>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Host, Port, KeyType, FingerprintSha256, FirstSeenAt, LastSeenAt
            FROM SshKnownHosts
            ORDER BY LastSeenAt DESC;
            """;

        var records = new List<SshKnownHostRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            records.Add(ReadRecord(reader));
        }

        return records;
    }

    public async Task SaveAsync(SshKnownHostRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // FirstSeenAt is deliberately NOT in the UPDATE list: re-seeing
        // (or deliberately re-trusting) a key must not rewrite when
        // trust for this host:port began.
        command.CommandText = """
            INSERT INTO SshKnownHosts (Host, Port, KeyType, FingerprintSha256, FirstSeenAt, LastSeenAt)
            VALUES ($host, $port, $keyType, $fingerprint, $firstSeenAt, $lastSeenAt)
            ON CONFLICT(Host, Port) DO UPDATE SET
                KeyType = excluded.KeyType,
                FingerprintSha256 = excluded.FingerprintSha256,
                LastSeenAt = excluded.LastSeenAt;
            """;
        command.Parameters.AddWithValue("$host", NormalizeHost(record.Host));
        command.Parameters.AddWithValue("$port", record.Port);
        command.Parameters.AddWithValue("$keyType", record.KeyType);
        command.Parameters.AddWithValue("$fingerprint", record.FingerprintSha256);
        command.Parameters.AddWithValue("$firstSeenAt", record.FirstSeenAt.ToString("O"));
        command.Parameters.AddWithValue("$lastSeenAt", record.LastSeenAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReplaceTrustAsync(SshKnownHostRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        // One transaction: delete-then-insert as a single trust
        // replacement. Unlike SaveAsync's upsert, the INSERT here takes
        // the record's FirstSeenAt verbatim — the new key's trust starts
        // now, not when the replaced key was first seen.
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = """
                DELETE FROM SshKnownHosts
                WHERE Host = $host AND Port = $port;
                """;
            delete.Parameters.AddWithValue("$host", NormalizeHost(record.Host));
            delete.Parameters.AddWithValue("$port", record.Port);
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO SshKnownHosts (Host, Port, KeyType, FingerprintSha256, FirstSeenAt, LastSeenAt)
                VALUES ($host, $port, $keyType, $fingerprint, $firstSeenAt, $lastSeenAt);
                """;
            insert.Parameters.AddWithValue("$host", NormalizeHost(record.Host));
            insert.Parameters.AddWithValue("$port", record.Port);
            insert.Parameters.AddWithValue("$keyType", record.KeyType);
            insert.Parameters.AddWithValue("$fingerprint", record.FingerprintSha256);
            insert.Parameters.AddWithValue("$firstSeenAt", record.FirstSeenAt.ToString("O"));
            insert.Parameters.AddWithValue("$lastSeenAt", record.LastSeenAt.ToString("O"));
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM SshKnownHosts
            WHERE Host = $host AND Port = $port;
            """;
        command.Parameters.AddWithValue("$host", NormalizeHost(host));
        command.Parameters.AddWithValue("$port", port);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<SshHostKeyCheck> CheckAsync(string host, int port, string fingerprintSha256, CancellationToken cancellationToken = default)
    {
        var existing = await GetAsync(host, port, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return SshHostKeyCheck.Unknown;
        }

        return string.Equals(existing.FingerprintSha256, fingerprintSha256, StringComparison.Ordinal)
            ? SshHostKeyCheck.Match
            : SshHostKeyCheck.Changed;
    }

    /// <summary>
    /// Host identity is case-insensitive (DNS names) and users type
    /// stray spaces; normalize once here so every lookup agrees.
    /// IP literals are unaffected by the case fold.
    /// </summary>
    private static string NormalizeHost(string host)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        return host.Trim().ToLowerInvariant();
    }

    private static SshKnownHostRecord ReadRecord(SqliteDataReader reader)
    {
        return new SshKnownHostRecord
        {
            Host = reader.GetString(0),
            Port = reader.GetInt32(1),
            KeyType = reader.GetString(2),
            FingerprintSha256 = reader.GetString(3),
            FirstSeenAt = DateTimeOffset.Parse(reader.GetString(4)),
            LastSeenAt = DateTimeOffset.Parse(reader.GetString(5)),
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
