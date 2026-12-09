using Shiguang.Core.Attachments;

namespace Shiguang.Core.Services;

public interface IAttachmentStorageService
{
    Task<AttachmentSaveResult> SaveImageAsync(Guid entryId, Stream content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores a generic (non-image) file, keeping the user's original
    /// name as the display name while the on-disk name is generated
    /// separately (sanitized base + GUID suffix). Throws
    /// <see cref="AttachmentTooLargeException"/> when the content
    /// exceeds <see cref="AttachmentLimits.MaxFileSizeBytes"/>; a
    /// rejected file leaves nothing behind.
    /// </summary>
    Task<AttachmentSaveResult> SaveFileAsync(
        Guid entryId,
        Stream content,
        string originalFileName,
        string contentType,
        CancellationToken cancellationToken = default);
}
