using System.Text.Json;
using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entries;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// SQLite-backed local entry history (schema v17). The payload is
/// sealed with the same Diary Key envelope as entry content
/// (AAD = snapshot id, entry id also bound inside the payload)
/// whenever diary encryption exists; a plaintext payload mirrors
/// a plaintext diary exactly like DiaryEntries.Content does.
/// Snapshots are local-only — no sync journal marks, ever — and
/// retention is capped per entry on create.
/// </summary>
public sealed class SqliteEntrySnapshotRepository : IEntrySnapshotRepository
{
    private readonly string _connectionString;

    public SqliteEntrySnapshotRepository(StorageOptions options)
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

    /// <summary>
    /// The encryption session, wired after construction like
    /// <see cref="SqliteDiaryRepository.EncryptionSession"/>.
    /// </summary>
    public IDiaryEncryptionSession? EncryptionSession { get; set; }

    public async Task<EntrySnapshot> CreateAsync(
        Guid entryId,
        EntrySnapshotReason reason,
        EntryEditorMode editorMode,
        string title,
        string content,
        CancellationToken cancellationToken = default)
    {
        var snapshot = new EntrySnapshot(
            Guid.NewGuid(), entryId, DateTimeOffset.UtcNow, reason, editorMode,
            title ?? string.Empty, content ?? string.Empty);

        var payload = JsonSerializer.Serialize(
            new EntrySnapshotPayload
            {
                EntryId = entryId,
                EditorMode = (int)editorMode,
                Title = snapshot.Title,
                Content = snapshot.Content,
            },
            EntrySnapshotJsonContext.Default.EntrySnapshotPayload);

        string stored;
        bool encrypted;
        if (EncryptionSession is { HasEncryption: true } session)
        {
            if (!session.IsUnlocked)
            {
                // Never a plaintext side column beside an encrypted
                // diary: the caller aborts the conversion/restore
                // and the entry stays dirty for a post-unlock retry.
                throw new DiaryEncryptionLockedException(
                    "Diary is locked; snapshot refused instead of written as plaintext.");
            }

            stored = session.EncryptContent(snapshot.Id, payload);
            encrypted = true;
        }
        else
        {
            stored = payload;
            encrypted = false;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT INTO EntrySnapshots (Id, EntryId, CreatedAt, Reason, EditorMode, Encryption, Payload)
                VALUES ($id, $entryId, $createdAt, $reason, $editorMode, $encryption, $payload);
                """;
            insert.Parameters.AddWithValue("$id", snapshot.Id.ToString());
            insert.Parameters.AddWithValue("$entryId", entryId.ToString());
            insert.Parameters.AddWithValue("$createdAt", snapshot.CreatedAt.ToString("O"));
            insert.Parameters.AddWithValue("$reason", (int)reason);
            insert.Parameters.AddWithValue("$editorMode", (int)editorMode);
            insert.Parameters.AddWithValue("$encryption", encrypted ? 1 : 0);
            insert.Parameters.AddWithValue("$payload", stored);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Retention cap: keep the newest MaxSnapshotsPerEntry.
        await using (var prune = connection.CreateCommand())
        {
            prune.CommandText = """
                DELETE FROM EntrySnapshots
                WHERE EntryId = $entryId AND Id NOT IN (
                    SELECT Id FROM EntrySnapshots
                    WHERE EntryId = $entryId
                    ORDER BY CreatedAt DESC, rowid DESC
                    LIMIT $keep);
                """;
            prune.Parameters.AddWithValue("$entryId", entryId.ToString());
            prune.Parameters.AddWithValue("$keep", IEntrySnapshotRepository.MaxSnapshotsPerEntry);
            await prune.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return snapshot;
    }

    public async Task<IReadOnlyList<EntrySnapshot>> ListByEntryAsync(
        Guid entryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, EntryId, CreatedAt, Reason, EditorMode, Encryption, Payload
            FROM EntrySnapshots
            WHERE EntryId = $entryId
            ORDER BY CreatedAt DESC, rowid DESC;
            """;
        command.Parameters.AddWithValue("$entryId", entryId.ToString());

        var snapshots = new List<EntrySnapshot>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            snapshots.Add(ReadSnapshot(reader));
        }

        return snapshots;
    }

    private EntrySnapshot ReadSnapshot(SqliteDataReader reader)
    {
        var id = Guid.Parse(reader.GetString(0));
        var entryId = Guid.Parse(reader.GetString(1));
        var createdAt = DateTimeOffset.Parse(reader.GetString(2));
        var reason = (EntrySnapshotReason)reader.GetInt32(3);
        var editorMode = (EntryEditorMode)reader.GetInt32(4);
        var encrypted = reader.GetInt32(5) != 0;
        var stored = reader.GetString(6);

        try
        {
            var payloadJson = encrypted
                ? EncryptionSession is { IsUnlocked: true } session
                    ? session.DecryptContent(id, stored)
                    : throw new DiaryEncryptionLockedException("Diary is locked.")
                : stored;
            var payload = JsonSerializer.Deserialize(
                payloadJson, EntrySnapshotJsonContext.Default.EntrySnapshotPayload)
                ?? throw new JsonException("Empty snapshot payload.");
            if (payload.EntryId != entryId)
            {
                // Ciphertext moved onto another entry's row.
                throw new JsonException("Snapshot payload entry binding mismatch.");
            }

            return new EntrySnapshot(
                id, entryId, createdAt, reason,
                (EntryEditorMode)payload.EditorMode, payload.Title, payload.Content);
        }
        catch (Exception ex) when (ex is DiaryEncryptionLockedException
            or System.Security.Cryptography.CryptographicException
            or JsonException or FormatException)
        {
            // Listed but never restorable; the stored ciphertext
            // is left exactly as found.
            return new EntrySnapshot(
                id, entryId, createdAt, reason, editorMode,
                string.Empty, string.Empty, DecryptionFailed: true);
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
