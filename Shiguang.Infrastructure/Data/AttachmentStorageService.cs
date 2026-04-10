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
        var attachmentsRoot = Path.Combine(Path.GetDirectoryName(_options.DatabasePath)!, "attachments");
        var entryFolder = Path.Combine(attachmentsRoot, entryId.ToString("N"));
        Directory.CreateDirectory(entryFolder);

        var fileName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.png";
        var absolutePath = Path.Combine(entryFolder, fileName);
        await using (var fileStream = File.Create(absolutePath))
        {
            content.Position = 0;
            await content.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
        }

        var relativePath = Path.Combine("attachments", entryId.ToString("N"), fileName).Replace('\\', '/');
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entryId,
            FileName = fileName,
            LocalPath = absolutePath,
            ContentType = "image/png"
        };

        await _attachmentRepository.SaveAsync(attachment, cancellationToken).ConfigureAwait(false);

        return new AttachmentSaveResult(attachment.Id, fileName, relativePath, absolutePath);
    }
}
