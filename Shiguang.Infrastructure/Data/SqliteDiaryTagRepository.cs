using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteDiaryTagRepository : IDiaryTagRepository
{
    private readonly StorageOptions _options;

    public SqliteDiaryTagRepository(StorageOptions options)
    {
        _options = options;
    }

    public async Task<IReadOnlyList<DiaryTag>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // EntryCount counts live entries only: the join to DiaryEntries
        // carries the DeletedAt condition, so tags of soft-deleted entries
        // do not inflate the count (COUNT(e.Id) ignores the NULL rows).
        command.CommandText = """
            SELECT t.Id, t.Name, COUNT(e.Id) AS EntryCount
            FROM DiaryTags t
            LEFT JOIN DiaryEntryTags et ON et.TagId = t.Id
            LEFT JOIN DiaryEntries e ON e.Id = et.EntryId AND e.DeletedAt IS NULL
            GROUP BY t.Id, t.Name
            ORDER BY t.Name;
            """;

        var tags = new List<DiaryTag>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tags.Add(new DiaryTag
            {
                Id = Guid.Parse(reader.GetString(0)),
                Name = reader.GetString(1),
                EntryCount = reader.GetInt32(2)
            });
        }

        return tags;
    }

    public async Task<DiaryTag> GetOrCreateAsync(string name, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT OR IGNORE INTO DiaryTags (Id, Name) VALUES ($id, $name);";
            insert.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            insert.Parameters.AddWithValue("$name", trimmed);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var select = connection.CreateCommand();
        select.CommandText = "SELECT Id FROM DiaryTags WHERE Name = $name;";
        select.Parameters.AddWithValue("$name", trimmed);
        var id = (string?)await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return new DiaryTag { Id = Guid.Parse(id!), Name = trimmed };
    }

    public async Task AssignAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO DiaryEntryTags (EntryId, TagId) VALUES ($entryId, $tagId);";
        command.Parameters.AddWithValue("$entryId", entryId.ToString());
        command.Parameters.AddWithValue("$tagId", tagId.ToString());
        var assigned = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Tag names are part of the search index document for the entry.
        await SearchIndexUpdater.SyncEntryAsync(connection, entryId, cancellationToken).ConfigureAwait(false);

        // Sync journal: tags ride inside the entry payload, so a
        // tag-set change dirties the entry (no tag tombstones).
        if (assigned > 0)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
                entryId.ToString("D").ToLowerInvariant(), "entry-tags",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RemoveAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DiaryEntryTags WHERE EntryId = $entryId AND TagId = $tagId;";
        command.Parameters.AddWithValue("$entryId", entryId.ToString());
        command.Parameters.AddWithValue("$tagId", tagId.ToString());
        var removed = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await SearchIndexUpdater.SyncEntryAsync(connection, entryId, cancellationToken).ConfigureAwait(false);

        if (removed > 0)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
                entryId.ToString("D").ToLowerInvariant(), "entry-tags",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetTagNamesByEntryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT et.EntryId, t.Name
            FROM DiaryEntryTags et
            JOIN DiaryTags t ON t.Id = et.TagId
            JOIN DiaryEntries e ON e.Id = et.EntryId AND e.DeletedAt IS NULL
            ORDER BY t.Name;
            """;

        var result = new Dictionary<Guid, List<string>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var entryId = Guid.Parse(reader.GetString(0));
            if (!result.TryGetValue(entryId, out var names))
            {
                names = [];
                result[entryId] = names;
            }

            names.Add(reader.GetString(1));
        }

        return result.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<string>)pair.Value);
    }

    public async Task<int> CountTagsByEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM DiaryEntryTags et " +
            "JOIN DiaryEntries e ON e.Id = et.EntryId AND e.DeletedAt IS NULL " +
            "WHERE et.EntryId = $entryId;";
        command.Parameters.AddWithValue("$entryId", entryId.ToString());
        var count = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt32(count);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
