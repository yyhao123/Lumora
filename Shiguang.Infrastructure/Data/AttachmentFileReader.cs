using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Shared transparent-read helper for attachment files (stage 1):
/// every viewing path (editor display, mobile thumbnails, sync blob
/// read) goes through here so an encrypted <c>.sgatt</c> file is
/// decrypted in memory and a not-yet-migrated plaintext file is read
/// as-is. No plaintext temp file is ever written.
/// </summary>
internal static class AttachmentFileReader
{
    public static string Reference(Guid entryId, string fileName) =>
        $"attachments/{entryId:N}/{fileName}";

    public static bool Exists(SqliteConnection connection, Guid id, string path, bool isPackage)
    {
        if (!isPackage)
        {
            return ResolveExistingPath(path) is not null;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Payload IS NOT NULL FROM DiaryAttachments WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        return command.ExecuteScalar() is 1L;
    }

    public static byte[]? ReadStoredBytes(SqliteConnection connection, Guid id)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Payload FROM DiaryAttachments WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        return command.ExecuteScalar() as byte[];
    }

    public static async Task<byte[]> ReadPackagePlaintextAsync(
        string databasePath, Guid id, IDiaryEncryptionSession? session, CancellationToken cancellationToken = default)
    {
        using var connection = DataPackageService.Open(databasePath, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DiaryEntryId, LocalPath, EncryptionVersion, WrappedDek, Payload
            FROM DiaryAttachments WHERE Id = $id AND Payload IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            throw new FileNotFoundException("Attachment is missing from the data package.", id.ToString());
        }

        using var stream = new MemoryStream((byte[])reader.GetValue(4), writable: false);
        return await ReadPlaintextBytesAsync(stream, reader.GetString(1), id,
            Guid.Parse(reader.GetString(0)), reader.IsDBNull(3) ? null : (byte[])reader.GetValue(3),
            reader.GetInt32(2), session, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// Plaintext bytes of one attachment row. Throws
    /// <see cref="AttachmentDecryptionException"/> when the file is
    /// encrypted but the session is locked/absent, the wrapped DEK
    /// is missing, or verification fails.
    /// </summary>
    public static async Task<byte[]> ReadPlaintextBytesAsync(
        DiaryAttachment attachment,
        IDiaryEncryptionSession? session,
        CancellationToken cancellationToken = default)
    {
        var path = ResolveExistingPath(attachment.LocalPath)
            ?? throw new FileNotFoundException(
                "Attachment file is missing.", attachment.LocalPath);
        return await ReadPlaintextBytesAsync(
            path,
            attachment.Id,
            attachment.DiaryEntryId,
            attachment.WrappedDek,
            attachment.EncryptionVersion,
            session,
            cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadPlaintextBytesAsync(
        string path,
        Guid attachmentId,
        Guid entryId,
        byte[]? wrappedDek,
        int encryptionVersion,
        IDiaryEncryptionSession? session,
        CancellationToken cancellationToken = default)
    {
        await using var stream = File.OpenRead(path);
        return await ReadPlaintextBytesAsync(stream, path, attachmentId, entryId,
            wrappedDek, encryptionVersion, session, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadPlaintextBytesAsync(
        Stream stream, string path, Guid attachmentId, Guid entryId, byte[]? wrappedDek,
        int encryptionVersion, IDiaryEncryptionSession? session, CancellationToken cancellationToken)
    {
        var leading = new byte[5];
        var read = await stream.ReadAsync(leading, cancellationToken).ConfigureAwait(false);
        stream.Position = 0;
        var encrypted = encryptionVersion > 0
            || AttachmentCrypto.IsEncryptedPath(path)
            || AttachmentCrypto.HasEncryptedMagic(leading.AsSpan(0, read));
        if (!encrypted)
        {
            using var output = new MemoryStream();
            await stream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            return output.ToArray();
        }

        if (wrappedDek is null || wrappedDek.Length == 0)
        {
            throw new AttachmentDecryptionException(
                "Attachment encryption metadata is missing; the attachment cannot be opened.");
        }

        if (session is null || !session.IsUnlocked)
        {
            throw new AttachmentDecryptionException(
                "The diary is locked; the attachment cannot be opened.");
        }

        var dek = session.UnwrapAttachmentDek(attachmentId, entryId, wrappedDek);
        try
        {
            return await AttachmentCrypto.DecryptToBytesAsync(stream, dek, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    /// <summary>
    /// The file that actually exists for a row path: the path itself,
    /// or its <c>.sgatt</c> sibling when the row still names the
    /// logical file (crash window / pre-alignment rows).
    /// </summary>
    public static string? ResolveExistingPath(string localPath)
    {
        if (File.Exists(localPath))
        {
            return localPath;
        }

        var encrypted = localPath + AttachmentCrypto.EncryptedExtension;
        return File.Exists(encrypted) ? encrypted : null;
    }

    /// <summary>
    /// Metadata lookup by on-disk path for display paths that only
    /// know a file path (editor image references). Matches the exact
    /// stored path; returns null when no row names it.
    /// </summary>
    public static (Guid Id, Guid EntryId, byte[]? WrappedDek, int EncryptionVersion)?
        LookupByPath(string databasePath, string localPath)
    {
        try
        {
            if (!File.Exists(databasePath))
            {
                return null;
            }

            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = databasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT Id, DiaryEntryId, WrappedDek, EncryptionVersion
                FROM DiaryAttachments WHERE LocalPath = $path;
                """;
            command.Parameters.AddWithValue("$path", localPath);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
            {
                return null;
            }

            return (
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.IsDBNull(2) ? null : (byte[])reader.GetValue(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt32(3));
        }
        catch
        {
            // Display must not crash over a metadata lookup; the
            // caller then treats an encrypted file as unopenable and
            // logs it instead of showing ciphertext.
            return null;
        }
    }

    /// <summary>
    /// Deletes plaintext display thumbnails written by older builds
    /// (<c>display-thumbs/*.jpg|*.png</c>). Thumbnails are memory-only
    /// from stage 1; the <c>.ref</c> sidecars (hash → stored
    /// reference, no image bytes) stay for the save-pull mapping.
    /// </summary>
    public static void PurgePlaintextThumbnails(string dataDirectory)
    {
        try
        {
            var directory = Path.Combine(dataDirectory, "display-thumbs");
            if (!Directory.Exists(directory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                var extension = Path.GetExtension(file);
                if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                    || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                    || file.Contains(".tmp-", StringComparison.Ordinal))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // Best-effort purge; next start retries.
                    }
                }
            }
        }
        catch
        {
            // Best-effort purge; next start retries.
        }
    }
}
