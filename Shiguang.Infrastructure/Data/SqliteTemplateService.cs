using Microsoft.Data.Sqlite;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite-backed <see cref="ITemplateService"/> (Phase 2 package B).
/// User templates and the seeded built-ins live in DiaryTemplates
/// (migration v10). Built-ins are seeded lazily on first access with
/// INSERT OR IGNORE over their deterministic ids, so any number of
/// racing first calls converge to one row per built-in.
/// </summary>
public sealed class SqliteTemplateService : ITemplateService
{
    private readonly string _connectionString;

    public SqliteTemplateService(StorageOptions options)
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

    public async Task<IReadOnlyList<DiaryTemplate>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Key, Name, Content, IsBuiltIn, IsDefault, SortOrder, CreatedAt, UpdatedAt
            FROM DiaryTemplates
            ORDER BY IsBuiltIn DESC, SortOrder ASC, CreatedAt ASC;
            """;

        var templates = new List<DiaryTemplate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            templates.Add(Read(reader));
        }

        return templates;
    }

    public async Task<DiaryTemplate?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await GetAsync(connection, id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Key, Name, Content, IsBuiltIn, IsDefault, SortOrder, CreatedAt, UpdatedAt
            FROM DiaryTemplates
            WHERE IsDefault = 1
            LIMIT 1;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<DiaryTemplate> CreateAsync(string name, string content, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.Now;
        var template = new DiaryTemplate(
            Guid.NewGuid(), null, name.Trim(), content ?? string.Empty,
            IsBuiltIn: false, IsDefault: false, SortOrder: int.MaxValue, now, now);

        await using (var sortCommand = connection.CreateCommand())
        {
            sortCommand.CommandText = "SELECT COALESCE(MAX(SortOrder), 0) + 1 FROM DiaryTemplates WHERE IsBuiltIn = 0;";
            var sortOrder = Convert.ToInt32(await sortCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            template = template with { SortOrder = sortOrder };
        }

        await InsertAsync(connection, template, cancellationToken).ConfigureAwait(false);
        await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Template,
            template.Id.ToString("D").ToLowerInvariant(), "template-create",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return template;
    }

    public async Task UpdateAsync(DiaryTemplate template, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrWhiteSpace(template.Name);

        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        var existing = await GetAsync(connection, template.Id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Template not found.");
        if (existing.IsBuiltIn)
        {
            throw new InvalidOperationException("Built-in templates cannot be edited.");
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE DiaryTemplates
            SET Name = $name, Content = $content, UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$name", template.Name.Trim());
        command.Parameters.AddWithValue("$content", template.Content ?? string.Empty);
        command.Parameters.AddWithValue("$updatedAt", DateTimeOffset.Now.ToString("O"));
        command.Parameters.AddWithValue("$id", template.Id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Template,
            template.Id.ToString("D").ToLowerInvariant(), "template-update",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        var existing = await GetAsync(connection, id, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            return;
        }

        if (existing.IsBuiltIn)
        {
            throw new InvalidOperationException("Built-in templates cannot be deleted.");
        }

        var objectId = id.ToString("D").ToLowerInvariant();
        var lastHash = await SyncJournal.ScalarAsync(connection, null,
            "SELECT COALESCE(SemanticHash, LastSyncedHash) FROM SyncState WHERE ObjectType = $t AND ObjectId = $id;",
            cancellationToken, ("$t", SyncObjectType.Template), ("$id", objectId)).ConfigureAwait(false) as string;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var sqliteTransaction = (SqliteTransaction)transaction;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = sqliteTransaction;
            command.CommandText = "DELETE FROM DiaryTemplates WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", id.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Sync (M9): template tombstone in the delete
        // transaction; deleting the default also clears the
        // default-template pointer as its own setting version.
        await SyncJournal.MarkTombstoneAsync(connection, sqliteTransaction,
            SyncObjectType.Template, objectId, lastHash, cancellationToken).ConfigureAwait(false);
        if (existing.IsDefault)
        {
            await SyncJournal.MarkDirtyAsync(connection, sqliteTransaction,
                SyncObjectType.Setting, SyncSettingWhitelist.DefaultTemplateObjectId,
                "default-template-cleared", cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SetDefaultAsync(Guid? id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenSeededConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (id is { } templateId && await GetAsync(connection, templateId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new InvalidOperationException("Template not found.");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = (SqliteTransaction)transaction;
            clear.CommandText = "UPDATE DiaryTemplates SET IsDefault = 0 WHERE IsDefault = 1;";
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (id is { } targetId)
        {
            await using var set = connection.CreateCommand();
            set.Transaction = (SqliteTransaction)transaction;
            set.CommandText = "UPDATE DiaryTemplates SET IsDefault = 1 WHERE Id = $id;";
            set.Parameters.AddWithValue("$id", targetId.ToString());
            await set.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DiaryTemplate Read(SqliteDataReader reader)
    {
        return new DiaryTemplate(
            Guid.Parse(reader.GetString(0)),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4) != 0,
            reader.GetInt32(5) != 0,
            reader.GetInt32(6),
            DateTimeOffset.Parse(reader.GetString(7)),
            DateTimeOffset.Parse(reader.GetString(8)));
    }

    private static async Task<DiaryTemplate?> GetAsync(SqliteConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Key, Name, Content, IsBuiltIn, IsDefault, SortOrder, CreatedAt, UpdatedAt
            FROM DiaryTemplates
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    private static async Task InsertAsync(SqliteConnection connection, DiaryTemplate template, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryTemplates (Id, Key, Name, Content, IsBuiltIn, IsDefault, SortOrder, CreatedAt, UpdatedAt)
            VALUES ($id, $key, $name, $content, $isBuiltIn, $isDefault, $sortOrder, $createdAt, $updatedAt);
            """;
        AddParameters(command, template);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenSeededConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        await SeedBuiltInsAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task SeedBuiltInsAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        // Read-first: seeding used to INSERT OR IGNORE on every
        // list, turning the 写日记 tap into a write transaction
        // that waits out the SQLite busy timeout behind any sync
        // write lock. Built-ins already present = pure read path.
        await using (var count = connection.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM DiaryTemplates WHERE IsBuiltIn = 1;";
            var existing = Convert.ToInt32(
                await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            if (existing >= BuiltInTemplates.All.Count)
            {
                return;
            }
        }

        foreach (var template in BuiltInTemplates.All)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO DiaryTemplates (Id, Key, Name, Content, IsBuiltIn, IsDefault, SortOrder, CreatedAt, UpdatedAt)
                VALUES ($id, $key, $name, $content, $isBuiltIn, $isDefault, $sortOrder, $createdAt, $updatedAt);
                """;
            AddParameters(command, template);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void AddParameters(SqliteCommand command, DiaryTemplate template)
    {
        command.Parameters.AddWithValue("$id", template.Id.ToString());
        command.Parameters.AddWithValue("$key", (object?)template.Key ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", template.Name);
        command.Parameters.AddWithValue("$content", template.Content);
        command.Parameters.AddWithValue("$isBuiltIn", template.IsBuiltIn ? 1 : 0);
        command.Parameters.AddWithValue("$isDefault", template.IsDefault ? 1 : 0);
        command.Parameters.AddWithValue("$sortOrder", template.SortOrder);
        command.Parameters.AddWithValue("$createdAt", template.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", template.UpdatedAt.ToString("O"));
    }
}
