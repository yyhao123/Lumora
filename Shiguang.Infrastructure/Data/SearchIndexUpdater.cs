using Microsoft.Data.Sqlite;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Keeps the FTS5 search index (<see cref="DatabaseMigrator.SearchIndexTable"/>)
/// in sync with DiaryEntries/DiaryEntryTags. Called by the diary and tag
/// repositories after every mutation, on the same open connection, so the
/// index never lags the data. Every method is a no-op when the index table
/// does not exist (SQLite build without FTS5 — search then uses LIKE).
/// The index stores plain text only; the DiaryEntries row remains the
/// single source of truth and each sync recomputes the row from it.
/// </summary>
internal static class SearchIndexUpdater
{
    public static async Task SyncEntryAsync(SqliteConnection connection, Guid entryId, CancellationToken cancellationToken = default)
    {
        if (!await IndexExistsAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        string? title = null;
        string? content = null;
        string? mood = null;
        var isLive = false;
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Title, Content, Mood, DeletedAt FROM DiaryEntries WHERE Id = $id;";
            select.Parameters.AddWithValue("$id", entryId.ToString());
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                title = reader.GetString(0);
                content = reader.GetString(1);
                mood = reader.IsDBNull(2) ? null : reader.GetString(2);
                isLive = reader.IsDBNull(3);
            }
        }

        await RemoveEntryAsync(connection, entryId, cancellationToken).ConfigureAwait(false);
        if (!isLive)
        {
            return;
        }

        var tagNames = new List<string>();
        await using (var tagCommand = connection.CreateCommand())
        {
            tagCommand.CommandText = """
                SELECT t.Name
                FROM DiaryEntryTags et
                JOIN DiaryTags t ON t.Id = et.TagId
                WHERE et.EntryId = $entryId
                ORDER BY t.Name;
                """;
            tagCommand.Parameters.AddWithValue("$entryId", entryId.ToString());
            await using var tagReader = await tagCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await tagReader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                tagNames.Add(tagReader.GetString(0));
            }
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = $"""
            INSERT INTO {DatabaseMigrator.SearchIndexTable} (EntryId, Title, ContentText, TagNames, Mood)
            VALUES ($entryId, $title, $contentText, $tagNames, $mood);
            """;
        insert.Parameters.AddWithValue("$entryId", entryId.ToString());
        insert.Parameters.AddWithValue("$title", title ?? string.Empty);
        insert.Parameters.AddWithValue("$contentText", TextStatistics.ToPlainText(content));
        insert.Parameters.AddWithValue("$tagNames", string.Join(" ", tagNames));
        insert.Parameters.AddWithValue("$mood", mood ?? string.Empty);
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task RemoveEntryAsync(SqliteConnection connection, Guid entryId, CancellationToken cancellationToken = default)
    {
        if (!await IndexExistsAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await using var delete = connection.CreateCommand();
        delete.CommandText = $"DELETE FROM {DatabaseMigrator.SearchIndexTable} WHERE EntryId = $entryId;";
        delete.Parameters.AddWithValue("$entryId", entryId.ToString());
        await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<bool> IndexExistsAsync(SqliteConnection connection, CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", DatabaseMigrator.SearchIndexTable);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return Convert.ToInt64(result) > 0;
    }
}
