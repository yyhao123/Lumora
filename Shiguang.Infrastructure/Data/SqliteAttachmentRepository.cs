using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using System.Security.Cryptography;
using Shiguang.Core.Repositories;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteAttachmentRepository : IAttachmentRepository
{
    private readonly StorageOptions _options;

    public SqliteAttachmentRepository(StorageOptions options)
    {
        _options = options;
    }

    public async Task<IReadOnlyList<DiaryAttachment>> ListByEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt, ContentHash, EncryptionVersion, WrappedDek
            FROM DiaryAttachments
            WHERE DiaryEntryId = $entryId
            ORDER BY CreatedAt DESC;
            """;
        command.Parameters.AddWithValue("$entryId", entryId.ToString());

        var attachments = new List<DiaryAttachment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            attachments.Add(ReadAttachment(reader));
        }

        return attachments;
    }

    public async Task<DiaryAttachment?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt, ContentHash, EncryptionVersion, WrappedDek
            FROM DiaryAttachments
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadAttachment(reader)
            : null;
    }

    private static DiaryAttachment ReadAttachment(SqliteDataReader reader)
    {
        return new DiaryAttachment
        {
            Id = Guid.Parse(reader.GetString(0)),
            DiaryEntryId = Guid.Parse(reader.GetString(1)),
            FileName = reader.GetString(2),
            LocalPath = reader.GetString(3),
            ContentType = reader.GetString(4),
            Kind = reader.GetString(5),
            SizeBytes = reader.IsDBNull(6) ? null : reader.GetInt64(6),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(7)),
            ContentHash = reader.IsDBNull(8) ? null : reader.GetString(8),
            EncryptionVersion = reader.IsDBNull(9) ? 0 : reader.GetInt32(9),
            WrappedDek = reader.IsDBNull(10) ? null : (byte[])reader.GetValue(10)
        };
    }

    public async Task SaveAsync(DiaryAttachment attachment, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Content hash for sync dedup/addressing (v14): computed
        // from the file when present; a missing file leaves it
        // null for the lazy baseline to annotate as missing.
        // ContentHash/SizeBytes describe the PLAINTEXT. For an
        // encrypted attachment the storage service supplies both;
        // hashing the ciphertext file here would corrupt the sync
        // blob addressing, so it is never done.
        var contentHash = attachment.ContentHash;
        if (contentHash is null && attachment.EncryptionVersion == 0)
        {
            try
            {
                if (File.Exists(attachment.LocalPath))
                {
                    await using var stream = File.OpenRead(attachment.LocalPath);
                    contentHash = Convert.ToHexString(
                        await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false))
                        .ToLowerInvariant();
                    attachment.ContentHash = contentHash;
                    attachment.SizeBytes ??= stream.Length;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Hashing must not fail the attachment save.
            }
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryAttachments (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt, ContentHash, EncryptionVersion, WrappedDek)
            VALUES ($id, $entryId, $fileName, $localPath, $contentType, $kind, $sizeBytes, $createdAt, $contentHash, $encryptionVersion, $wrappedDek)
            ON CONFLICT(Id) DO UPDATE SET
                FileName = excluded.FileName,
                LocalPath = excluded.LocalPath,
                ContentType = excluded.ContentType,
                Kind = excluded.Kind,
                SizeBytes = excluded.SizeBytes,
                ContentHash = COALESCE(excluded.ContentHash, DiaryAttachments.ContentHash),
                EncryptionVersion = excluded.EncryptionVersion,
                WrappedDek = excluded.WrappedDek;
            """;
        command.Parameters.AddWithValue("$id", attachment.Id.ToString());
        command.Parameters.AddWithValue("$entryId", attachment.DiaryEntryId.ToString());
        command.Parameters.AddWithValue("$fileName", attachment.FileName);
        command.Parameters.AddWithValue("$localPath", attachment.LocalPath);
        command.Parameters.AddWithValue("$contentType", attachment.ContentType);
        command.Parameters.AddWithValue("$kind", attachment.Kind);
        command.Parameters.AddWithValue("$sizeBytes", attachment.SizeBytes is { } size ? size : DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", attachment.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$contentHash", (object?)contentHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$encryptionVersion", attachment.EncryptionVersion);
        command.Parameters.AddWithValue("$wrappedDek", (object?)attachment.WrappedDek ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Sync journal: attachment add / rename / replace rides
        // inside the entry payload.
        await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
            attachment.DiaryEntryId.ToString("D").ToLowerInvariant(), "entry-attachments",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var entryId = await SyncJournal.ScalarAsync(connection, null,
            "SELECT DiaryEntryId FROM DiaryAttachments WHERE Id = $id;",
            cancellationToken, ("$id", id.ToString())).ConfigureAwait(false) as string;

        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DiaryAttachments WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        if (deleted > 0 && entryId is not null)
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Entry,
                Guid.Parse(entryId).ToString("D").ToLowerInvariant(), "entry-attachments",
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
