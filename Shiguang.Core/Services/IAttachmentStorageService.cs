using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;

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

    /// <summary>
    /// Transparent plaintext read of one attachment (stage 1): an
    /// encrypted (<c>.sgatt</c>) file is decrypted in memory — no
    /// plaintext temp file is ever written — and a not-yet-migrated
    /// plaintext file is read as-is, so viewing keeps working while
    /// the background migration runs. Throws
    /// <see cref="AttachmentDecryptionException"/> when the
    /// ciphertext or its metadata fails verification (damaged /
    /// metadata lost), and when the diary is locked.
    /// </summary>
    Task<Stream> OpenReadAsync(
        DiaryAttachment attachment, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream>(File.OpenRead(attachment.LocalPath));

    /// <summary>Whole-plaintext bytes of one attachment; see <see cref="OpenReadAsync"/>.</summary>
    async Task<byte[]> ReadAllBytesAsync(
        DiaryAttachment attachment, CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenReadAsync(attachment, cancellationToken)
            .ConfigureAwait(false);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return output.ToArray();
    }
}
