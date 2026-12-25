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

        if (encrypted && isEncrypted is null && isLive)
        {
            // Read-row callers (metadata update / tag change / restore)
            // have no key and the body did not change: if the unlock
            // rebuild already indexed this row's plaintext, keep that
            // ContentText and refresh only the metadata columns.
            // Deleting the whole row here (the old behavior) made the
            // entry body-unsearchable until the next rebuild trigger
            // after something as small as pinning it or adding a tag.
            // No existing row (locked / not yet rebuilt) stays no row:
            // the rebuild creates it with current metadata, and the
            // lock-time clear still removes it.
            var existingTagNames = await ReadTagNamesAsync(connection, entryId, cancellationToken)
                .ConfigureAwait(false);
            await using var update = connection.CreateCommand();
            update.CommandText = $"""
                UPDATE {DatabaseMigrator.SearchIndexTable}
                SET Title = $title, TagNames = $tagNames, Mood = $mood
                WHERE EntryId = $entryId;
                """;
            update.Parameters.AddWithValue("$entryId", entryId.ToString());
            update.Parameters.AddWithValue("$title", title ?? string.Empty);
            update.Parameters.AddWithValue("$tagNames", string.Join(" ", existingTagNames));
            update.Parameters.AddWithValue("$mood", mood ?? string.Empty);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await RemoveEntryAsync(connection, entryId, cancellationToken).ConfigureAwait(false);
        if (!isLive)
        {
            return;
        }

        if (encrypted)
        {
            // Caller declared the row encrypted with a changed/new
            // body (save, bulk encrypt): any existing index row holds
            // stale plaintext and goes. The base64 envelope must never
            // be trigram-indexed; the unlock rebuild (kicked by the
            // repository after an unlocked save) re-indexes the new
            // plaintext, and the lock-time clear removes it again.
            return;
        }

        var tagNames = await ReadTagNamesAsync(connection, entryId, cancellationToken)
            .ConfigureAwait(false);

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

    private static async Task<List<string>> ReadTagNamesAsync(
        SqliteConnection connection, Guid entryId, CancellationToken cancellationToken)
    {
        var tagNames = new List<string>();
        await using var tagCommand = connection.CreateCommand();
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

        return tagNames;
    }

    /// <summary>
    /// Batch twin of the plaintext overload, for the unlock-triggered
    /// FTS rebuild (unlock-performance fix): the whole batch lands in
    /// ONE transaction on the caller's connection with prepared
    /// delete/insert commands and two bulk reads (row metadata, tag
    /// names) instead of a fresh connection + implicit transaction +
    /// four queries per row. Measured before: ~70 ms/row (1000 rows
    /// ≈ 70 s in the sandbox) because every row paid a journal fsync;
    /// one transaction per 50-row batch removes that entirely.
    /// Semantics per row are identical to
    /// <see cref="SyncEntryAsync(SqliteConnection, Guid, string, bool, CancellationToken)"/>
    /// with isEncrypted=false: missing/deleted rows end with no index
    /// row and count as done. Returns the ids that failed (the batch
    /// transaction is rolled back only on a wholesale failure, in
    /// which case every id is reported failed and the caller retries
    /// row-by-row semantics via its skip set).
    /// </summary>
    public static async Task<IReadOnlySet<Guid>> SyncEntriesBatchAsync(
        SqliteConnection connection,
        IReadOnlyList<(Guid EntryId, string PlaintextContent)> rows,
        CancellationToken cancellationToken = default)
    {
        var failed = new HashSet<Guid>();
        if (rows.Count == 0 || !await IndexExistsAsync(connection, cancellationToken).ConfigureAwait(false))
        {
            return failed;
        }

        try
        {
            // Bulk metadata read (title/mood/mode/liveness) for the batch.
            var meta = new Dictionary<Guid, (string Title, string? Mood, bool IsLive, Shiguang.Core.Entities.EntryEditorMode Mode)>();
            var tagNames = new Dictionary<Guid, List<string>>();
            await using (var select = connection.CreateCommand())
            {
                var placeholders = AddIdParameters(select, rows.Select(row => row.EntryId));
                select.CommandText = $"""
                    SELECT Id, Title, Mood, DeletedAt, EditorMode FROM DiaryEntries
                    WHERE Id IN ({placeholders});
                    """;
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    meta[Guid.Parse(reader.GetString(0))] = (
                        reader.GetString(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2),
                        reader.IsDBNull(3),
                        (Shiguang.Core.Entities.EntryEditorMode)reader.GetInt32(4));
                }
            }

            await using (var tagCommand = connection.CreateCommand())
            {
                var placeholders = AddIdParameters(tagCommand, rows.Select(row => row.EntryId));
                tagCommand.CommandText = $"""
                    SELECT et.EntryId, t.Name
                    FROM DiaryEntryTags et
                    JOIN DiaryTags t ON t.Id = et.TagId
                    WHERE et.EntryId IN ({placeholders})
                    ORDER BY t.Name;
                    """;
                await using var tagReader = await tagCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await tagReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var entryId = Guid.Parse(tagReader.GetString(0));
                    if (!tagNames.TryGetValue(entryId, out var names))
                    {
                        names = [];
                        tagNames[entryId] = names;
                    }

                    names.Add(tagReader.GetString(1));
                }
            }

            await using var transaction = await connection
                .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            // One IN-delete for the batch: EntryId is UNINDEXED in the
            // FTS5 table, so a per-row DELETE rescans the whole index
            // every time (~3.7 ms/row at 1000 rows, quadratic); the
            // single IN form scans once per batch (~21 ms).
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = (SqliteTransaction)transaction;
                var placeholders = AddIdParameters(delete, rows.Select(row => row.EntryId));
                delete.CommandText =
                    $"DELETE FROM {DatabaseMigrator.SearchIndexTable} WHERE EntryId IN ({placeholders});";
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = $"""
                INSERT INTO {DatabaseMigrator.SearchIndexTable} (EntryId, Title, ContentText, TagNames, Mood)
                VALUES ($entryId, $title, $contentText, $tagNames, $mood);
                """;
            var insertId = insert.Parameters.Add("$entryId", SqliteType.Text);
            var insertTitle = insert.Parameters.Add("$title", SqliteType.Text);
            var insertContent = insert.Parameters.Add("$contentText", SqliteType.Text);
            var insertTags = insert.Parameters.Add("$tagNames", SqliteType.Text);
            var insertMood = insert.Parameters.Add("$mood", SqliteType.Text);

            foreach (var (entryId, plaintext) in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!meta.TryGetValue(entryId, out var row) || !row.IsLive)
                {
                    continue;
                }

                insertId.Value = entryId.ToString();
                insertTitle.Value = row.Title;
                insertContent.Value = TextStatistics.ToPlainText(plaintext, row.Mode);
                insertTags.Value = tagNames.TryGetValue(entryId, out var names)
                    ? string.Join(" ", names)
                    : string.Empty;
                insertMood.Value = row.Mood ?? string.Empty;
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Wholesale failure: nothing in this batch is known to be
            // indexed. Report every id failed; the rebuild job counts
            // and skips them for this run (same contract as a per-row
            // store refusal before).
            foreach (var (entryId, _) in rows)
            {
                failed.Add(entryId);
            }
        }

        return failed;
    }

    private static string AddIdParameters(SqliteCommand command, IEnumerable<Guid> ids)
    {
        var placeholders = new List<string>();
        var index = 0;
        foreach (var id in ids)
        {
            var name = $"$id{index++}";
            placeholders.Add(name);
            command.Parameters.AddWithValue(name, id.ToString());
        }

        return string.Join(", ", placeholders);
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
