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
///
/// Phase 3 B2 (plan §六.1/§六.3): an encrypted row has no index row.
/// Ciphertext (base64) is never indexed — trigram-indexing it is
/// meaningless and would spread the ciphertext form into the FTS shadow
/// tables. The diary repository hands its in-memory plaintext to the
/// overload below at the encryption boundary; callers that only have
/// the row id (tag changes, restore) let this class read the row and
/// branch on the <c>Encryption</c> column instead. The unlock-triggered
/// index rebuild and the lock-triggered clearing are B4's job.
/// </summary>
internal static class SearchIndexUpdater
{
    /// <summary>
    /// Syncs one entry by reading its row: plaintext rows are indexed
    /// from the stored <c>Content</c>; encrypted rows only have their
    /// index row removed.
    /// </summary>
    public static async Task SyncEntryAsync(SqliteConnection connection, Guid entryId, CancellationToken cancellationToken = default)
    {
        await SyncEntryAsync(connection, entryId, null, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Syncs one entry with the plaintext the caller already holds in
    /// memory (the diary repository's save path, plan §六.3): the
    /// plaintext is passed at the encryption boundary instead of being
    /// re-read from the <c>Content</c> column, which holds ciphertext
    /// for encrypted rows. <paramref name="isEncrypted"/> true means
    /// "remove the index row only".
    /// </summary>
    public static async Task SyncEntryAsync(
        SqliteConnection connection,
        Guid entryId,
        string plaintextContent,
        bool isEncrypted,
        CancellationToken cancellationToken = default)
    {
        await SyncEntryAsync(connection, entryId, plaintextContent, (bool?)isEncrypted, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SyncEntryAsync(
        SqliteConnection connection,
        Guid entryId,
        string? plaintextContent,
        bool? isEncrypted,
        CancellationToken cancellationToken = default)
    {
        if (!await IndexExistsAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        string? title = null;
        string? content = plaintextContent;
        string? mood = null;
        var encrypted = isEncrypted ?? false;
        var isLive = false;
        var editorMode = Shiguang.Core.Entities.EntryEditorMode.RichText;
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = "SELECT Title, Content, Encryption, Mood, DeletedAt, EditorMode FROM DiaryEntries WHERE Id = $id;";
            select.Parameters.AddWithValue("$id", entryId.ToString());
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                title = reader.GetString(0);
                // The SQL read is only the fallback for callers that did
                // not hand plaintext over: for an encrypted row the
                // Content column holds base64, which must never reach
                // the index (see the branch below).
                content ??= reader.GetString(1);
                encrypted = isEncrypted ?? reader.GetInt32(2) != 0;
                mood = reader.IsDBNull(3) ? null : reader.GetString(3);
                isLive = reader.IsDBNull(4);
                editorMode = (Shiguang.Core.Entities.EntryEditorMode)reader.GetInt32(5);
            }
        }

        await RemoveEntryAsync(connection, entryId, cancellationToken).ConfigureAwait(false);
        if (!isLive)
        {
            return;
        }

        if (encrypted)
        {
            // Encrypted content has no index row: the base64 envelope
            // must never be trigram-indexed, and the plaintext is not
            // available here (tag/restore callers have no key).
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
        insert.Parameters.AddWithValue("$contentText", TextStatistics.ToPlainText(content, editorMode));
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
