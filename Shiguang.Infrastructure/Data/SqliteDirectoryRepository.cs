using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// User directories (v22). Directories sync as small inline objects
/// (name plaintext, disclosed like titles); AI permissions/tokens/
/// audit are local-only and live in <see cref="SqliteAiAccessStore"/>.
/// Deleting a directory soft-deletes the row (the deletion rides the
/// directory payload) and moves its entries back to the life-diary
/// directory — entries are never deleted with their directory.
/// </summary>
public sealed class SqliteDirectoryRepository : IDirectoryRepository
{
    private readonly string _connectionString;
    private readonly IDiaryRepository _entries;

    public SqliteDirectoryRepository(StorageOptions options, IDiaryRepository? entries = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString();
        _entries = entries ?? new SqliteDiaryRepository(options);
    }

    private const string Columns =
        "Id, Name, Kind, SortOrder, IsDefault, Purpose, Icon, Color, CreatedAt, UpdatedAt, DeletedAt";

    public async Task<IReadOnlyList<DiaryDirectory>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {Columns},
                   (SELECT COUNT(*) FROM DiaryEntries e
                    WHERE e.DirectoryId = d.Id AND e.DeletedAt IS NULL) AS EntryCount
            FROM DiaryDirectories d
            WHERE d.DeletedAt IS NULL
            ORDER BY d.SortOrder ASC, d.CreatedAt ASC;
            """;
        var result = new List<DiaryDirectory>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var directory = ReadDirectory(reader);
            directory.EntryCount = reader.GetInt32(11);
            result.Add(directory);
        }

        return result;
    }

    public async Task<DiaryDirectory?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {Columns},
                   (SELECT COUNT(*) FROM DiaryEntries e
                    WHERE e.DirectoryId = d.Id AND e.DeletedAt IS NULL) AS EntryCount
            FROM DiaryDirectories d
            WHERE d.Id = $id AND d.DeletedAt IS NULL;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var directory = ReadDirectory(reader);
        directory.EntryCount = reader.GetInt32(11);
        return directory;
    }

    public async Task<DiaryDirectory> GetDefaultAsync(CancellationToken cancellationToken = default)
    {
        var all = await ListAsync(cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(d => d.IsDefault)
               ?? all.FirstOrDefault(d => d.IsLifeDiary)
               ?? DirectoryDefaults.CreateLifeDiary();
    }

    public async Task<DiaryDirectory> CreateAsync(
        string name, DirectoryKind kind, string? purpose = null,
        string? icon = null, string? color = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        int sortOrder;
        await using (var orderCommand = connection.CreateCommand())
        {
            orderCommand.CommandText =
                "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM DiaryDirectories WHERE DeletedAt IS NULL;";
            sortOrder = Convert.ToInt32(
                await orderCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        var now = DateTimeOffset.UtcNow;
        var directory = new DiaryDirectory
        {
            Name = name.Trim(),
            Kind = kind,
            SortOrder = sortOrder,
            Purpose = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim(),
            Icon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim(),
            Color = string.IsNullOrWhiteSpace(color) ? null : color.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await InsertAsync(connection, null, directory, cancellationToken).ConfigureAwait(false);
        await MarkDirtyAsync(connection, null, directory.Id, "directory-create", cancellationToken)
            .ConfigureAwait(false);
        return directory;
    }

    public async Task UpdateAsync(DiaryDirectory directory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory.Name);
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        directory.UpdatedAt = DateTimeOffset.UtcNow;

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        if (directory.IsDefault)
        {
            // Exactly one landing directory: clear the flag elsewhere
            // and re-dirty those rows so the change syncs.
            var others = new List<Guid>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText =
                    "SELECT Id FROM DiaryDirectories WHERE IsDefault = 1 AND Id <> $id AND DeletedAt IS NULL;";
                select.Parameters.AddWithValue("$id", directory.Id.ToString());
                await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                    .ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    others.Add(Guid.Parse(reader.GetString(0)));
                }
            }

            await using (var clear = connection.CreateCommand())
            {
                clear.Transaction = tx;
                clear.CommandText =
                    "UPDATE DiaryDirectories SET IsDefault = 0 WHERE IsDefault = 1 AND Id <> $id;";
                clear.Parameters.AddWithValue("$id", directory.Id.ToString());
                await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var other in others)
            {
                await MarkDirtyAsync(connection, tx, other, "directory-default-cleared", cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                UPDATE DiaryDirectories SET
                    Name = $name, Kind = $kind, SortOrder = $sortOrder,
                    IsDefault = $isDefault, Purpose = $purpose,
                    Icon = $icon, Color = $color, UpdatedAt = $updatedAt
                WHERE Id = $id AND DeletedAt IS NULL;
                """;
            AddParameters(command, directory);
            var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (updated == 0)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        await MarkDirtyAsync(connection, tx, directory.Id, "directory-update", cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (id == DirectoryDefaults.LifeDiaryId)
        {
            throw new InvalidOperationException("生活日记目录不能删除，可以改名。");
        }

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        var moved = new List<Guid>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Id FROM DiaryEntries WHERE DirectoryId = $id;";
            select.Parameters.AddWithValue("$id", id.ToString());
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                moved.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        var now = DateTimeOffset.UtcNow;
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        await using (var move = connection.CreateCommand())
        {
            move.Transaction = tx;
            move.CommandText = "UPDATE DiaryEntries SET DirectoryId = $life WHERE DirectoryId = $id;";
            move.Parameters.AddWithValue("$life", DirectoryDefaults.LifeDiaryId.ToString());
            move.Parameters.AddWithValue("$id", id.ToString());
            await move.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        int deleted;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                UPDATE DiaryDirectories
                SET DeletedAt = $now, UpdatedAt = $now, IsDefault = 0
                WHERE Id = $id AND DeletedAt IS NULL;
                """;
            command.Parameters.AddWithValue("$now", now.ToString("O"));
            command.Parameters.AddWithValue("$id", id.ToString());
            deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (deleted > 0)
        {
            await MarkDirtyAsync(connection, tx, id, "directory-delete", cancellationToken)
                .ConfigureAwait(false);
            foreach (var entryId in moved)
            {
                await SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Entry,
                    entryId.ToString("D").ToLowerInvariant(), "entry-directory-moved",
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return deleted > 0 ? moved : [];
    }

    public async Task<bool> MoveEntryAsync(
        Guid entryId, Guid directoryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        var directoryExists = Convert.ToInt64(await SyncJournal.ScalarAsync(connection, null,
            "SELECT COUNT(*) FROM DiaryDirectories WHERE Id = $id AND DeletedAt IS NULL;",
            cancellationToken, ("$id", directoryId.ToString())).ConfigureAwait(false)) > 0;
        if (!directoryExists)
        {
            return false;
        }

        await using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE DiaryEntries SET DirectoryId = $directoryId, UpdatedAt = $now WHERE Id = $id;";
        command.Parameters.AddWithValue("$directoryId", directoryId.ToString());
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", entryId.ToString());
        var updated = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (updated == 0)
        {
            return false;
        }

        await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
            entryId.ToString("D").ToLowerInvariant(), "entry-directory-moved",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListEntriesAsync(
        Guid directoryId, CancellationToken cancellationToken = default)
    {
        var all = await _entries.ListAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(e => e.DirectoryId == directoryId)
            .OrderByDescending(e => e.DiaryDate)
            .ThenByDescending(e => e.UpdatedAt)
            .ToList();
    }

    public Task<DiaryEntry?> GetEntryAsync(
        Guid entryId, CancellationToken cancellationToken = default) =>
        // Single-row read + decrypt of just this body (summary hydration).
        _entries.GetByIdAsync(entryId, cancellationToken);

    public async Task<IReadOnlyList<DiaryEntry>> ListEntryMetadataAsync(
        Guid directoryId, CancellationToken cancellationToken = default)
    {
        var all = await _entries.ListMetadataAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(e => e.DirectoryId == directoryId)
            .OrderByDescending(e => e.DiaryDate)
            .ThenByDescending(e => e.UpdatedAt)
            .ToList();
    }

    private static async Task InsertAsync(
        SqliteConnection connection, SqliteTransaction? tx,
        DiaryDirectory directory, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""
            INSERT INTO DiaryDirectories ({Columns})
            VALUES ($id, $name, $kind, $sortOrder, $isDefault, $purpose, $icon, $color,
                    $createdAt, $updatedAt, $deletedAt);
            """;
        AddParameters(command, directory);
        command.Parameters.AddWithValue("$createdAt", directory.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$deletedAt",
            directory.DeletedAt is { } deletedAt ? deletedAt.ToString("O") : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddParameters(SqliteCommand command, DiaryDirectory directory)
    {
        command.Parameters.AddWithValue("$id", directory.Id.ToString());
        command.Parameters.AddWithValue("$name", directory.Name.Trim());
        command.Parameters.AddWithValue("$kind", (int)directory.Kind);
        command.Parameters.AddWithValue("$sortOrder", directory.SortOrder);
        command.Parameters.AddWithValue("$isDefault", directory.IsDefault ? 1 : 0);
        command.Parameters.AddWithValue("$purpose",
            string.IsNullOrWhiteSpace(directory.Purpose) ? DBNull.Value : directory.Purpose.Trim());
        command.Parameters.AddWithValue("$icon",
            string.IsNullOrWhiteSpace(directory.Icon) ? DBNull.Value : directory.Icon);
        command.Parameters.AddWithValue("$color",
            string.IsNullOrWhiteSpace(directory.Color) ? DBNull.Value : directory.Color);
        command.Parameters.AddWithValue("$updatedAt", directory.UpdatedAt.ToString("O"));
    }

    private static DiaryDirectory ReadDirectory(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        Name = reader.GetString(1),
        Kind = (DirectoryKind)reader.GetInt32(2),
        SortOrder = reader.GetInt32(3),
        IsDefault = reader.GetInt32(4) != 0,
        Purpose = reader.IsDBNull(5) ? null : reader.GetString(5),
        Icon = reader.IsDBNull(6) ? null : reader.GetString(6),
        Color = reader.IsDBNull(7) ? null : reader.GetString(7),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(8)),
        UpdatedAt = DateTimeOffset.Parse(reader.GetString(9)),
        DeletedAt = reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10)),
    };

    private static Task MarkDirtyAsync(
        SqliteConnection connection, SqliteTransaction? tx, Guid id, string reason,
        CancellationToken cancellationToken) =>
        SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Directory,
            id.ToString("D").ToLowerInvariant(), reason,
            cancellationToken: cancellationToken);

    private async Task<SqliteConnection> OpenMigratedConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
