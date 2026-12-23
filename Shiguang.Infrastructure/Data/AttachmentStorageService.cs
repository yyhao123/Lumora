using System.Security.Cryptography;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Attachment store (stage 1 encryption): every new attachment is
/// written as SGATT ciphertext (<c>{logicalName}.sgatt</c>) under a
/// fresh per-attachment DEK wrapped by the Diary-Key-derived
/// attachment key; the wrapped DEK lives in the attachment row.
/// The logical name (what body references and the sync payload
/// carry) is unchanged, <c>SizeBytes</c>/<c>ContentHash</c> describe
/// the plaintext, and reads decrypt in memory
/// (<see cref="OpenReadAsync"/>) — no plaintext file, not even a
/// temp one, is written. Saving while locked is refused rather
/// than downgraded to plaintext.
/// </summary>
public sealed class AttachmentStorageService : IAttachmentStorageService
{
    private readonly StorageOptions _options;
    private readonly IAttachmentRepository _attachmentRepository;
    private readonly IDiaryEncryptionSession? _session;

    public AttachmentStorageService(
        StorageOptions options,
        IAttachmentRepository attachmentRepository,
        IDiaryEncryptionSession? session = null)
    {
        _options = options;
        _attachmentRepository = attachmentRepository;
        _session = session;
    }

    public async Task<AttachmentSaveResult> SaveImageAsync(Guid entryId, Stream content, CancellationToken cancellationToken = default)
    {
        var fileName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.png";
        if (content.CanSeek)
        {
            content.Position = 0;
        }

        return await SaveEncryptedAsync(
            entryId, content, fileName, fileName, "image/png",
            AttachmentKind.Image, limitBytes: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AttachmentSaveResult> SaveFileAsync(
        Guid entryId,
        Stream content,
        string originalFileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        if (content.CanSeek && content.Length > AttachmentLimits.MaxFileSizeBytes)
        {
            throw new AttachmentTooLargeException(AttachmentLimits.MaxFileSizeBytes);
        }

        var displayName = AttachmentFileName.Sanitize(originalFileName);
        var extension = Path.GetExtension(displayName);
        var baseName = extension.Length > 0 ? displayName[..^extension.Length] : displayName;
        var storedName = $"{baseName}_{Guid.NewGuid():N}{extension}";

        return await SaveEncryptedAsync(
            entryId, content, displayName, storedName,
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            AttachmentKind.FromContentType(contentType),
            AttachmentLimits.MaxFileSizeBytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Stream> OpenReadAsync(
        DiaryAttachment attachment, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadAllBytesAsync(attachment, cancellationToken).ConfigureAwait(false);
        return new MemoryStream(bytes, writable: false);
    }

    public async Task<byte[]> ReadAllBytesAsync(
        DiaryAttachment attachment, CancellationToken cancellationToken = default) =>
        _options.IsPackage
            ? await AttachmentFileReader.ReadPackagePlaintextAsync(
                _options.DatabasePath, attachment.Id, _session, cancellationToken).ConfigureAwait(false)
            : await AttachmentFileReader.ReadPlaintextBytesAsync(
                attachment, _session, cancellationToken).ConfigureAwait(false);

    private async Task<AttachmentSaveResult> SaveEncryptedAsync(
        Guid entryId,
        Stream content,
        string displayName,
        string logicalStoredName,
        string contentType,
        string kind,
        long? limitBytes,
        CancellationToken cancellationToken)
    {
        if (_session is null || !_session.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException(
                "The diary is locked; the attachment was not saved.");
        }

        if (_options.IsPackage)
        {
            var id = Guid.NewGuid();
            var reference = AttachmentFileReader.Reference(entryId, logicalStoredName);
            var encrypted = await EncryptForPackageAsync(
                _session, id, entryId, content, limitBytes, cancellationToken).ConfigureAwait(false);
            var row = new DiaryAttachment
            {
                Id = id,
                DiaryEntryId = entryId,
                FileName = displayName,
                LocalPath = reference + AttachmentCrypto.EncryptedExtension,
                ContentType = contentType,
                Kind = kind,
                SizeBytes = encrypted.Info.PlaintextLength,
                ContentHash = encrypted.Info.PlaintextSha256Hex,
                EncryptionVersion = AttachmentCrypto.CurrentVersion,
                WrappedDek = encrypted.WrappedDek,
            };
            await ((SqliteAttachmentRepository)_attachmentRepository)
                .SaveWithPayloadAsync(row, encrypted.Payload, cancellationToken).ConfigureAwait(false);
            return new AttachmentSaveResult(id, displayName, reference, row.LocalPath);
        }

        var entryFolder = CreateEntryFolder(entryId);
        var absolutePath = Path.Combine(
            entryFolder, logicalStoredName + AttachmentCrypto.EncryptedExtension);
        var tempPath = absolutePath + $".tmp-{Guid.NewGuid():N}";
        var attachmentId = Guid.NewGuid();
        var dek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        try
        {
            var wrappedDek = _session.WrapAttachmentDek(attachmentId, entryId, dek);
            AttachmentCrypto.EncryptResult encrypted;
            await using (var fileStream = File.Create(tempPath))
            {
                encrypted = await AttachmentCrypto.EncryptAsync(
                    content, fileStream, dek, limitBytes, cancellationToken)
                    .ConfigureAwait(false);
                await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var verifyStream = File.OpenRead(tempPath))
            {
                var roundTrip = await AttachmentCrypto.DecryptToBytesAsync(
                    verifyStream, dek, cancellationToken).ConfigureAwait(false);
                var roundTripHash = Convert.ToHexString(SHA256.HashData(roundTrip))
                    .ToLowerInvariant();
                if (roundTripHash != encrypted.PlaintextSha256Hex
                    || roundTrip.Length != encrypted.PlaintextLength)
                {
                    throw new AttachmentDecryptionException(
                        "Attachment encryption verification failed; the attachment was not saved.");
                }
            }

            File.Move(tempPath, absolutePath);

            var attachment = new DiaryAttachment
            {
                Id = attachmentId,
                DiaryEntryId = entryId,
                FileName = displayName,
                LocalPath = absolutePath,
                ContentType = contentType,
                Kind = kind,
                SizeBytes = encrypted.PlaintextLength,
                ContentHash = encrypted.PlaintextSha256Hex,
                EncryptionVersion = AttachmentCrypto.CurrentVersion,
                WrappedDek = wrappedDek,
            };

            try
            {
                await _attachmentRepository.SaveAsync(attachment, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                TryDeleteFile(absolutePath);
                throw;
            }

            return new AttachmentSaveResult(
                attachment.Id, displayName,
                RelativePath(entryId, logicalStoredName), absolutePath);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    internal static async Task<(byte[] Payload, byte[] WrappedDek, AttachmentCrypto.EncryptResult Info)>
        EncryptForPackageAsync(IDiaryEncryptionSession session, Guid id, Guid entryId,
            Stream source, long? limitBytes, CancellationToken cancellationToken)
    {
        var dek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        try
        {
            var wrapped = session.WrapAttachmentDek(id, entryId, dek);
            using var destination = new MemoryStream();
            var info = await AttachmentCrypto.EncryptAsync(source, destination, dek, limitBytes, cancellationToken)
                .ConfigureAwait(false);
            destination.Position = 0;
            var plain = await AttachmentCrypto.DecryptToBytesAsync(destination, dek, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                if (plain.LongLength != info.PlaintextLength
                    || !Convert.ToHexString(SHA256.HashData(plain)).Equals(
                        info.PlaintextSha256Hex, StringComparison.OrdinalIgnoreCase))
                {
                    throw new AttachmentDecryptionException("Attachment encryption verification failed.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }

            return (destination.ToArray(), wrapped, info);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    private string CreateEntryFolder(Guid entryId)
    {
        var attachmentsRoot = Path.Combine(Path.GetDirectoryName(_options.DatabasePath)!, "attachments");
        var entryFolder = Path.Combine(attachmentsRoot, entryId.ToString("N"));
        Directory.CreateDirectory(entryFolder);
        return entryFolder;
    }

    private static string RelativePath(Guid entryId, string fileName)
        => Path.Combine("attachments", entryId.ToString("N"), fileName).Replace('\\', '/');

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup; the original exception matters more.
        }
    }
}
