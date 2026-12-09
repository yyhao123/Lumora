using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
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
            SELECT Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt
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
            SELECT Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt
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
            CreatedAt = DateTimeOffset.Parse(reader.GetString(7))
        };
    }

    public async Task SaveAsync(DiaryAttachment attachment, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryAttachments (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, CreatedAt)
            VALUES ($id, $entryId, $fileName, $localPath, $contentType, $kind, $sizeBytes, $createdAt)
            ON CONFLICT(Id) DO UPDATE SET
                FileName = excluded.FileName,
                LocalPath = excluded.LocalPath,
                ContentType = excluded.ContentType,
                Kind = excluded.Kind,
                SizeBytes = excluded.SizeBytes;
            """;
        command.Parameters.AddWithValue("$id", attachment.Id.ToString());
        command.Parameters.AddWithValue("$entryId", attachment.DiaryEntryId.ToString());
        command.Parameters.AddWithValue("$fileName", attachment.FileName);
        command.Parameters.AddWithValue("$localPath", attachment.LocalPath);
        command.Parameters.AddWithValue("$contentType", attachment.ContentType);
        command.Parameters.AddWithValue("$kind", attachment.Kind);
        command.Parameters.AddWithValue("$sizeBytes", attachment.SizeBytes is { } size ? size : DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", attachment.CreatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DiaryAttachments WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
