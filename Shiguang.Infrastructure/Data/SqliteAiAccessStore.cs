using Microsoft.Data.Sqlite;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Local-only AI access storage (v22): clients (token hashes only),
/// directory grants, audit rows, idempotency keys, master switch.
/// Nothing here is read by the sync engine — authorization and
/// tokens never leave this device.
/// </summary>
public sealed class SqliteAiAccessStore : IAiAccessStore
{
    private const string MasterEnabledKey = "masterEnabled";
    private readonly string _connectionString;

    public SqliteAiAccessStore(StorageOptions options)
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

    public async Task<bool> GetMasterEnabledAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM AiAccessMeta WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", MasterEnabledKey);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        // Default OFF: AI access exists only after the user pairs a
        // client and flips the switch in settings.
        return value == "1";
    }

    public async Task SetMasterEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AiAccessMeta (Key, Value) VALUES ($key, $value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$key", MasterEnabledKey);
        command.Parameters.AddWithValue("$value", enabled ? "1" : "0");
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AiClientRecord>> ListClientsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DisplayName, ProviderName, TokenHash, TokenPrefix,
                   CreatedAt, ExpiresAt, LastUsedAt, RevokedAt
            FROM AiClients ORDER BY CreatedAt ASC;
            """;
        var result = new List<AiClientRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadClient(reader));
        }

        return result;
    }

    public async Task<AiClientRecord?> GetClientAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DisplayName, ProviderName, TokenHash, TokenPrefix,
                   CreatedAt, ExpiresAt, LastUsedAt, RevokedAt
            FROM AiClients WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadClient(reader)
            : null;
    }

    public async Task SaveClientAsync(AiClientRecord client, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AiClients (Id, DisplayName, ProviderName, TokenHash, TokenPrefix,
                                   CreatedAt, ExpiresAt, LastUsedAt, RevokedAt)
            VALUES ($id, $name, $provider, $hash, $prefix, $createdAt, $expiresAt, $lastUsedAt, $revokedAt)
            ON CONFLICT(Id) DO UPDATE SET
                DisplayName = excluded.DisplayName,
                ProviderName = excluded.ProviderName,
                TokenHash = excluded.TokenHash,
                TokenPrefix = excluded.TokenPrefix,
                ExpiresAt = excluded.ExpiresAt,
                LastUsedAt = excluded.LastUsedAt,
                RevokedAt = excluded.RevokedAt;
            """;
        command.Parameters.AddWithValue("$id", client.Id.ToString());
        command.Parameters.AddWithValue("$name", client.DisplayName);
        command.Parameters.AddWithValue("$provider",
            client.ProviderName is null ? DBNull.Value : client.ProviderName);
        command.Parameters.AddWithValue("$hash", client.TokenHash);
        command.Parameters.AddWithValue("$prefix", client.TokenPrefix);
        command.Parameters.AddWithValue("$createdAt", client.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$expiresAt",
            client.ExpiresAt is { } expires ? expires.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$lastUsedAt",
            client.LastUsedAt is { } used ? used.ToString("O") : DBNull.Value);
        command.Parameters.AddWithValue("$revokedAt",
            client.RevokedAt is { } revoked ? revoked.ToString("O") : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task TouchClientAsync(Guid id, DateTimeOffset usedAt, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE AiClients SET LastUsedAt = $usedAt WHERE Id = $id;";
        command.Parameters.AddWithValue("$usedAt", usedAt.ToString("O"));
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<AiDirectoryPermission>> ListPermissionsAsync(
        Guid clientId, CancellationToken cancellationToken = default) =>
        ListPermissionsCoreAsync(clientId, cancellationToken);

    public Task<IReadOnlyList<AiDirectoryPermission>> ListAllPermissionsAsync(
        CancellationToken cancellationToken = default) =>
        ListPermissionsCoreAsync(null, cancellationToken);

    private async Task<IReadOnlyList<AiDirectoryPermission>> ListPermissionsCoreAsync(
        Guid? clientId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = clientId is null
            ? "SELECT DirectoryId, ClientId, Level, UpdatedAt FROM AiDirectoryPermissions WHERE Level <> 0;"
            : "SELECT DirectoryId, ClientId, Level, UpdatedAt FROM AiDirectoryPermissions WHERE ClientId = $clientId AND Level <> 0;";
        if (clientId is { } id)
        {
            command.Parameters.AddWithValue("$clientId", id.ToString());
        }

        var result = new List<AiDirectoryPermission>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new AiDirectoryPermission
            {
                DirectoryId = Guid.Parse(reader.GetString(0)),
                ClientId = Guid.Parse(reader.GetString(1)),
                Level = (AiPermissionLevel)reader.GetInt32(2),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(3)),
            });
        }

        return result;
    }

    public async Task SetPermissionAsync(
        Guid directoryId, Guid clientId, AiPermissionLevel level,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Grants live on top-level directories only (v23 nesting):
        // subdirectories inherit the root grant, so a grant stored
        // on a subdirectory would be a fake authorization the
        // action service never honors. Refuse it here, at the one
        // store every UI path funnels through, judging "top-level"
        // by the same normalized tree the read paths use (an
        // orphan/cycle-broken/over-deep directory that READS as
        // top level may hold a grant). Clearing (Off) is always
        // allowed, so a stale grant left on a directory that
        // became a subdirectory — or was deleted — can be removed
        // instead of resurrecting if it becomes top-level again.
        if (level != AiPermissionLevel.Off)
        {
            var directories = new List<DiaryDirectory>();
            await using (var select = connection.CreateCommand())
            {
                select.CommandText = """
                    SELECT Id, ParentId, Name, Kind FROM DiaryDirectories
                    WHERE DeletedAt IS NULL;
                    """;
                await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    directories.Add(new DiaryDirectory
                    {
                        Id = Guid.Parse(reader.GetString(0)),
                        ParentId = reader.IsDBNull(1)
                                   || !Guid.TryParse(reader.GetString(1), out var parentId)
                            ? null
                            : parentId,
                        Name = reader.GetString(2),
                        Kind = (DirectoryKind)reader.GetInt32(3),
                    });
                }
            }

            var tree = DirectoryTree.Normalize(directories);
            if (!tree.TryGetValue(directoryId, out var node))
            {
                throw new InvalidOperationException("目录不存在或已删除，不能设置 AI 权限。");
            }

            if (node.ParentId is not null)
            {
                var rootName = directories.First(d => d.Id == node.RootId).Name;
                throw new InvalidOperationException(
                    $"AI 权限只能设置在顶层目录上，子目录会继承顶层目录的权限。请到顶层目录「{rootName}」设置。");
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AiDirectoryPermissions (DirectoryId, ClientId, Level, UpdatedAt)
            VALUES ($directoryId, $clientId, $level, $updatedAt)
            ON CONFLICT(DirectoryId, ClientId) DO UPDATE SET
                Level = excluded.Level, UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$directoryId", directoryId.ToString());
        command.Parameters.AddWithValue("$clientId", clientId.ToString());
        command.Parameters.AddWithValue("$level", (int)level);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AppendAuditAsync(AiAuditRecord record, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AiAuditLog (Id, ClientId, Tool, DirectoryId, EntryId, Action, Detail, Result, CreatedAt)
            VALUES ($id, $clientId, $tool, $directoryId, $entryId, $action, $detail, $result, $createdAt);
            DELETE FROM AiAuditLog WHERE CreatedAt < $retentionFloor;
            """;
        command.Parameters.AddWithValue("$id", record.Id.ToString());
        command.Parameters.AddWithValue("$clientId", record.ClientId.ToString());
        command.Parameters.AddWithValue("$tool", record.Tool);
        command.Parameters.AddWithValue("$directoryId",
            record.DirectoryId is { } dir ? dir.ToString() : DBNull.Value);
        command.Parameters.AddWithValue("$entryId",
            record.EntryId is { } entry ? entry.ToString() : DBNull.Value);
        command.Parameters.AddWithValue("$action", record.Action);
        command.Parameters.AddWithValue("$detail",
            record.Detail is null ? DBNull.Value : record.Detail);
        command.Parameters.AddWithValue("$result", record.Result);
        command.Parameters.AddWithValue("$createdAt", record.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$retentionFloor",
            record.CreatedAt.AddDays(-180).ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AiAuditRecord>> ListAuditAsync(
        int limit = 200, CancellationToken cancellationToken = default, int offset = 0)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, ClientId, Tool, DirectoryId, EntryId, Action, Detail, Result, CreatedAt
            FROM AiAuditLog ORDER BY CreatedAt DESC, Id DESC LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        command.Parameters.AddWithValue("$offset", Math.Max(0, offset));
        var result = new List<AiAuditRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new AiAuditRecord
            {
                Id = Guid.Parse(reader.GetString(0)),
                ClientId = Guid.Parse(reader.GetString(1)),
                Tool = reader.GetString(2),
                DirectoryId = reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3)),
                EntryId = reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)),
                Action = reader.GetString(5),
                Detail = reader.IsDBNull(6) ? null : reader.GetString(6),
                Result = reader.GetString(7),
                CreatedAt = DateTimeOffset.Parse(reader.GetString(8)),
            });
        }

        return result;
    }

    public async Task<AiAuditSummary> AuditSummaryAsync(
        DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT
              SUM(CASE WHEN Result = 'ok' AND Action IN ('read', 'search') THEN 1 ELSE 0 END),
              SUM(CASE WHEN Result = 'ok' AND Action IN ('create', 'append', 'update', 'delete') THEN 1 ELSE 0 END),
              SUM(CASE WHEN Result <> 'ok' THEN 1 ELSE 0 END)
            FROM AiAuditLog WHERE CreatedAt >= $since;
            """;
        command.Parameters.AddWithValue("$since", since.ToString("O"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new AiAuditSummary(0, 0, 0);
        }

        int Count(int i) => reader.IsDBNull(i) ? 0 : (int)reader.GetInt64(i);
        return new AiAuditSummary(Count(0), Count(1), Count(2));
    }

    public async Task<Guid?> FindIdempotentEntryAsync(
        Guid clientId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EntryId FROM AiIdempotency
            WHERE ClientId = $clientId AND IdempotencyKey = $key AND CreatedAt >= $floor;
            """;
        command.Parameters.AddWithValue("$clientId", clientId.ToString());
        command.Parameters.AddWithValue("$key", idempotencyKey);
        command.Parameters.AddWithValue("$floor", DateTimeOffset.UtcNow.AddHours(-24).ToString("O"));
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return Guid.TryParse(value, out var id) ? id : null;
    }

    public async Task RecordIdempotentEntryAsync(
        Guid clientId, string idempotencyKey, Guid entryId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AiIdempotency (ClientId, IdempotencyKey, EntryId, CreatedAt)
            VALUES ($clientId, $key, $entryId, $createdAt)
            ON CONFLICT(ClientId, IdempotencyKey) DO UPDATE SET
                EntryId = excluded.EntryId, CreatedAt = excluded.CreatedAt;
            DELETE FROM AiIdempotency WHERE CreatedAt < $floor;
            """;
        command.Parameters.AddWithValue("$clientId", clientId.ToString());
        command.Parameters.AddWithValue("$key", idempotencyKey);
        command.Parameters.AddWithValue("$entryId", entryId.ToString());
        command.Parameters.AddWithValue("$createdAt", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$floor", DateTimeOffset.UtcNow.AddHours(-24).ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static AiClientRecord ReadClient(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        DisplayName = reader.GetString(1),
        ProviderName = reader.IsDBNull(2) ? null : reader.GetString(2),
        TokenHash = reader.GetString(3),
        TokenPrefix = reader.GetString(4),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(5)),
        ExpiresAt = reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6)),
        LastUsedAt = reader.IsDBNull(7) ? null : DateTimeOffset.Parse(reader.GetString(7)),
        RevokedAt = reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8)),
    };

    private async Task<SqliteConnection> OpenMigratedConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
