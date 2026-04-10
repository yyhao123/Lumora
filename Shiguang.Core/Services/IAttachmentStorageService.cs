using Shiguang.Core.Attachments;

namespace Shiguang.Core.Services;

public interface IAttachmentStorageService
{
    Task<AttachmentSaveResult> SaveImageAsync(Guid entryId, Stream content, CancellationToken cancellationToken = default);
}
