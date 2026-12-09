using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class AttachmentStorageService : IAttachmentStorageService
{
    private readonly StorageOptions _options;
    private readonly IAttachmentRepository _attachmentRepository;

    public AttachmentStorageService(StorageOptions options, IAttachmentRepository attachmentRepository)
    {
        _options = options;
        _attachmentRepository = attachmentRepository;
    }

    public async Task<AttachmentSaveResult> SaveImageAsync(Guid entryId, Stream content, CancellationToken cancellationToken = default)
    {
        var entryFolder = CreateEntryFolder(entryId);

        var fileName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.png";
        var absolutePath = Path.Combine(entryFolder, fileName);
        long sizeBytes;
        await using (var fileStream = File.Create(absolutePath))
        {
            if (content.CanSeek)
            {
                content.Position = 0;
            }

            sizeBytes = await CopyCountingAsync(content, fileStream, limitBytes: null, cancellationToken).ConfigureAwait(false);
        }

        var relativePath = RelativePath(entryId, fileName);
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entryId,
            FileName = fileName,
            LocalPath = absolutePath,
            ContentType = "image/png",
            Kind = AttachmentKind.Image,
            SizeBytes = sizeBytes
        };

        await _attachmentRepository.SaveAsync(attachment, cancellationToken).ConfigureAwait(false);

        return new AttachmentSaveResult(attachment.Id, fileName, relativePath, absolutePath);
    }

    public async Task<AttachmentSaveResult> SaveFileAsync(
        Guid entryId,
        Stream content,
        string originalFileName,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        // Reject oversize seekable streams before a single byte is
        // written; unseekable streams are cut off mid-copy below.
        if (content.CanSeek && content.Length > AttachmentLimits.MaxFileSizeBytes)
        {
            throw new AttachmentTooLargeException(AttachmentLimits.MaxFileSizeBytes);
        }

        // The display name is the user's (sanitized) original; the
        // on-disk name appends a GUID so two same-named files in one
        // entry never overwrite each other.
        var displayName = AttachmentFileName.Sanitize(originalFileName);
        var extension = Path.GetExtension(displayName);
        var baseName = extension.Length > 0 ? displayName[..^extension.Length] : displayName;
        var storedName = $"{baseName}_{Guid.NewGuid():N}{extension}";

        var entryFolder = CreateEntryFolder(entryId);
        var absolutePath = Path.Combine(entryFolder, storedName);

        long sizeBytes;
        try
        {
            await using var fileStream = File.Create(absolutePath);
            sizeBytes = await CopyCountingAsync(
                content, fileStream, AttachmentLimits.MaxFileSizeBytes, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // A rejected (or otherwise failed) save leaves no partial
            // file behind.
            TryDeleteFile(absolutePath);
            throw;
        }

        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entryId,
            FileName = displayName,
            LocalPath = absolutePath,
            ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
            Kind = AttachmentKind.FromContentType(contentType),
            SizeBytes = sizeBytes
        };

        await _attachmentRepository.SaveAsync(attachment, cancellationToken).ConfigureAwait(false);

        return new AttachmentSaveResult(attachment.Id, displayName, RelativePath(entryId, storedName), absolutePath);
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

    /// <summary>
    /// Copies a stream while counting bytes; with a limit set, aborts
    /// with <see cref="AttachmentTooLargeException"/> the moment the
    /// running total passes it (the caller deletes the partial file).
    /// </summary>
    private static async Task<long> CopyCountingAsync(Stream source, Stream destination, long? limitBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (limitBytes is { } limit && total > limit)
            {
                throw new AttachmentTooLargeException(limit);
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return total;
    }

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
