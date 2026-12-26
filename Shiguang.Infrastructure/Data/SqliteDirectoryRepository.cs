using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// User directories (v22, nesting v23). Directories sync as small
/// inline objects (name plaintext, disclosed like titles); AI
/// permissions/tokens/audit are local-only and live in
/// <see cref="SqliteAiAccessStore"/>. Nesting is at most three
/// levels and the life diary never has children and is never a
/// child; the root directory owns the kind for its whole subtree.
/// Deleting a directory soft-deletes the row (the deletion rides
/// the directory payload) and moves its entries and subdirectories
/// up one level — entries are never deleted with their directory.
///
/// Read paths normalize through <see cref="DirectoryTree"/>: the
/// stored parent pointer merges last-writer-wins across devices,
/// so orphan/cycle/over-deep shapes read back as top level on
/// every device without rewriting stored rows. EntryCount rolls
/// up over the whole subtree.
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
        "Id, ParentId, Name, Kind, SortOrder, IsDefault, Purpose, Icon, Color, CreatedAt, UpdatedAt, DeletedAt";

    public async Task<IReadOnlyList<DiaryDirectory>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (directories, _) = await LoadNormalizedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        return directories;
    }

    public async Task<DiaryDirectory?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (directories, _) = await LoadNormalizedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        return directories.FirstOrDefault(d => d.Id == id);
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
        Guid? parentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (parentId == DirectoryDefaults.LifeDiaryId)
        {
            throw new InvalidOperationException("生活日记不能有子目录。");
        }

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (_, tree) = await LoadNormalizedAsync(connection, cancellationToken)
            .ConfigureAwait(false);

        var effectiveKind = kind;
        if (parentId is { } parent)
        {
            if (!tree.TryGetValue(parent, out var parentNode))
            {
                throw new InvalidOperationException("父目录不存在或已删除，不能在它下面建子目录。");
            }

            if (parentNode.Depth >= DirectoryTree.MaxDepth)
            {
                throw new InvalidOperationException("目录最多三层，不能再往下建子目录。");
            }

            // A subdirectory counts as whatever its root counts as.
            effectiveKind = parentNode.Kind;
        }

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
            ParentId = parentId,
            Name = name.Trim(),
            Kind = effectiveKind,
            SortOrder = sortOrder,
            Purpose = string.IsNullOrWhiteSpace(purpose) ? null : purpose.Trim(),
            Icon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim(),
            Color = string.IsNullOrWhiteSpace(color) ? null : color.Trim(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await InsertAsync(connection, directory, cancellationToken).ConfigureAwait(false);
        await MarkDirtyAsync(connection, null, directory.Id, "directory-create", cancellationToken)
            .ConfigureAwait(false);
        return directory;
    }

    public async Task UpdateAsync(DiaryDirectory directory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(directory.Name);
        if (directory.IsLifeDiary && directory.ParentId is not null)
        {
            throw new InvalidOperationException("生活日记不能变成子目录。");
        }

        if (directory.ParentId == DirectoryDefaults.LifeDiaryId)
        {
            throw new InvalidOperationException("生活日记不能有子目录，不能把目录移到生活日记下面。");
        }

        if (directory.ParentId == directory.Id)
        {
            throw new InvalidOperationException("不能把目录移到它自己下面。");
        }

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        var (directories, tree) = await LoadNormalizedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        if (!tree.ContainsKey(directory.Id))
        {
            // Missing (or deleted) directory: no-op, as before.
            return;
        }

        var targetParentId = directory.ParentId;
        DirectoryTreeNode? targetParentNode = null;
        if (targetParentId is { } parentId)
        {
            if (!tree.TryGetValue(parentId, out targetParentNode))
            {
                throw new InvalidOperationException("父目录不存在或已删除，不能移到它下面。");
            }

            if (DirectoryTree.SubtreeIds(tree, directory.Id).Contains(parentId))
            {
                throw new InvalidOperationException("不能把目录移到它自己的子目录下面。");
            }

            if (targetParentNode.Depth + DirectoryTree.SubtreeHeight(tree, directory.Id)
                > DirectoryTree.MaxDepth)
            {
                throw new InvalidOperationException("目录最多三层，这样移动会超层，换一个位置吧。");
            }
        }

        // Kind is owned by the root. Under a parent, the whole
        // moved subtree takes the (new) root's kind and a lone
        // subdirectory kind change is forced back; at top level
        // the caller's kind stands and cascades down. The life
        // diary always stays a diary directory.
        var effectiveKind = directory.IsLifeDiary
            ? DirectoryKind.Diary
            : targetParentNode?.Kind ?? directory.Kind;
        directory.Kind = effectiveKind;
        directory.ParentId = targetParentId;
        directory.UpdatedAt = DateTimeOffset.UtcNow;

        // Descendants whose STORED kind differs from the effective
        // root kind are rewritten (root re-kind, cross-root move,
        // healing a stale row). The normalized list already carries
        // the root kind, so read the raw stored kinds back.
        var descendantIds = DirectoryTree.SubtreeIds(tree, directory.Id)
            .Where(id => id != directory.Id)
            .ToHashSet();
        var cascadeIds = new List<Guid>();
        if (descendantIds.Count > 0)
        {
            await using var select = connection.CreateCommand();
            select.CommandText =
                "SELECT Id, Kind FROM DiaryDirectories WHERE DeletedAt IS NULL;";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var id = Guid.Parse(reader.GetString(0));
                if (descendantIds.Contains(id)
                    && (DirectoryKind)reader.GetInt32(1) != effectiveKind)
                {
                    cascadeIds.Add(id);
                }
            }
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken)
            .ConfigureAwait(false);
        var tx = (SqliteTransaction)transaction;

        if (directory.IsDefault)
        {
            // Exactly one landing directory: clear the flag elsewhere
            // and re-dirty those rows so the change syncs.
            var others = directories
                .Where(d => d.IsDefault && d.Id != directory.Id)
                .Select(d => d.Id)
                .ToList();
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
                    ParentId = $parentId, Name = $name, Kind = $kind,
                    SortOrder = $sortOrder, IsDefault = $isDefault,
                    Purpose = $purpose, Icon = $icon, Color = $color,
                    UpdatedAt = $updatedAt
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

        foreach (var cascadeId in cascadeIds)
        {
            await using var cascade = connection.CreateCommand();
            cascade.Transaction = tx;
            cascade.CommandText = """
                UPDATE DiaryDirectories SET Kind = $kind, UpdatedAt = $updatedAt
                WHERE Id = $id AND DeletedAt IS NULL;
                """;
            cascade.Parameters.AddWithValue("$kind", (int)effectiveKind);
            cascade.Parameters.AddWithValue("$updatedAt", directory.UpdatedAt.ToString("O"));
            cascade.Parameters.AddWithValue("$id", cascadeId.ToString());
            await cascade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await MarkDirtyAsync(connection, tx, cascadeId, "directory-kind-cascade", cancellationToken)
                .ConfigureAwait(false);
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
        var (_, tree) = await LoadNormalizedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        if (!tree.TryGetValue(id, out var node))
        {
            // Missing or already deleted: nothing moves.
            return [];
        }

        // One level up: direct entries land in the parent (or the
        // life diary when a top-level directory goes), direct
        // subdirectories re-attach to the parent (or become
        // top-level). Deeper descendants keep their pointers.
        var parentId = node.ParentId;
        var entryDestinationId = parentId ?? DirectoryDefaults.LifeDiaryId;
        var childIds = tree.Values
            .Where(n => n.ParentId == id)
            .Select(n => n.Id)
            .ToList();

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
            move.CommandText = "UPDATE DiaryEntries SET DirectoryId = $destination WHERE DirectoryId = $id;";
            move.Parameters.AddWithValue("$destination", entryDestinationId.ToString());
            move.Parameters.AddWithValue("$id", id.ToString());
            await move.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var childId in childIds)
        {
            await using var reparent = connection.CreateCommand();
            reparent.Transaction = tx;
            reparent.CommandText = """
                UPDATE DiaryDirectories SET ParentId = $parentId, UpdatedAt = $now
                WHERE Id = $id AND DeletedAt IS NULL;
                """;
            reparent.Parameters.AddWithValue("$parentId",
                parentId is { } parent ? parent.ToString() : DBNull.Value);
            reparent.Parameters.AddWithValue("$now", now.ToString("O"));
            reparent.Parameters.AddWithValue("$id", childId.ToString());
            await reparent.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await MarkDirtyAsync(connection, tx, childId, "directory-reparented", cancellationToken)
                .ConfigureAwait(false);
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            // Keep the effective parent on the tombstone row: the
            // sync payload carries it, so a device applying this
            // deletion knows where children/entries move up to.
            command.CommandText = """
                UPDATE DiaryDirectories
                SET DeletedAt = $now, UpdatedAt = $now, IsDefault = 0,
                    ParentId = $parentId
                WHERE Id = $id AND DeletedAt IS NULL;
                """;
            command.Parameters.AddWithValue("$now", now.ToString("O"));
            command.Parameters.AddWithValue("$parentId",
                parentId is { } parent ? parent.ToString() : DBNull.Value);
            command.Parameters.AddWithValue("$id", id.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await MarkDirtyAsync(connection, tx, id, "directory-delete", cancellationToken)
            .ConfigureAwait(false);
        foreach (var entryId in moved)
        {
            await SyncJournal.MarkDirtyAsync(connection, tx, SyncObjectType.Entry,
                entryId.ToString("D").ToLowerInvariant(), "entry-directory-moved",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return moved;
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

    /// <summary>
    /// All live directories with the tree normalized in place:
    /// ParentId becomes the effective parent, Kind the root kind,
    /// EntryCount the subtree rollup. Returns the tree alongside
    /// for callers that validate moves/deletes against it.
    /// </summary>
    private static async Task<(
        IReadOnlyList<DiaryDirectory> Directories,
        IReadOnlyDictionary<Guid, DirectoryTreeNode> Tree)> LoadNormalizedAsync(
        SqliteConnection connection, CancellationToken cancellationToken)
    {
        var directories = new List<DiaryDirectory>();
        var directCounts = new Dictionary<Guid, int>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT {Columns},
                       (SELECT COUNT(*) FROM DiaryEntries e
                        WHERE e.DirectoryId = d.Id AND e.DeletedAt IS NULL) AS EntryCount
                FROM DiaryDirectories d
                WHERE d.DeletedAt IS NULL
                ORDER BY d.SortOrder ASC, d.CreatedAt ASC;
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken)
                .ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var directory = ReadDirectory(reader);
                directCounts[directory.Id] = reader.GetInt32(12);
                directories.Add(directory);
            }
        }

        var tree = DirectoryTree.Normalize(directories);
        foreach (var directory in directories)
        {
            var node = tree[directory.Id];
            directory.ParentId = node.ParentId;
            directory.Kind = node.Kind;
            directory.EntryCount = 0;
        }

        // Rollup: every directory's direct count also counts
        // toward each ancestor (depth <= 3, so the walk is short).
        var byId = directories.ToDictionary(d => d.Id);
        foreach (var directory in directories)
        {
            var count = directCounts.GetValueOrDefault(directory.Id);
            for (Guid? current = directory.Id; current is { } currentId;
                 current = tree[currentId].ParentId)
            {
                byId[currentId].EntryCount += count;
            }
        }

        return (directories, tree);
    }

    private static async Task InsertAsync(
        SqliteConnection connection, DiaryDirectory directory, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO DiaryDirectories ({Columns})
            VALUES ($id, $parentId, $name, $kind, $sortOrder, $isDefault, $purpose, $icon, $color,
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
        command.Parameters.AddWithValue("$parentId",
            directory.ParentId is { } parentId ? parentId.ToString() : DBNull.Value);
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
        ParentId = reader.IsDBNull(1) || !Guid.TryParse(reader.GetString(1), out var parentId)
            ? null
            : parentId,
        Name = reader.GetString(2),
        Kind = (DirectoryKind)reader.GetInt32(3),
        SortOrder = reader.GetInt32(4),
        IsDefault = reader.GetInt32(5) != 0,
        Purpose = reader.IsDBNull(6) ? null : reader.GetString(6),
        Icon = reader.IsDBNull(7) ? null : reader.GetString(7),
        Color = reader.IsDBNull(8) ? null : reader.GetString(8),
        CreatedAt = DateTimeOffset.Parse(reader.GetString(9)),
        UpdatedAt = DateTimeOffset.Parse(reader.GetString(10)),
        DeletedAt = reader.IsDBNull(11) ? null : DateTimeOffset.Parse(reader.GetString(11)),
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
