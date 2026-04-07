using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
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
        command.CommandText = """
            SELECT t.Id, t.Name, COUNT(et.EntryId) AS EntryCount
            FROM DiaryTags t
            LEFT JOIN DiaryEntryTags et ON et.TagId = t.Id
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

    public async Task AssignAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO DiaryEntryTags (EntryId, TagId) VALUES ($entryId, $tagId);";
        command.Parameters.AddWithValue("$entryId", entryId.ToString());
        command.Parameters.AddWithValue("$tagId", tagId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DiaryEntryTags WHERE EntryId = $entryId AND TagId = $tagId;";
        command.Parameters.AddWithValue("$entryId", entryId.ToString());
        command.Parameters.AddWithValue("$tagId", tagId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
