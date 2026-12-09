namespace Shiguang.Core.Attachments;

/// <summary>
/// Raised when an attachment candidate exceeds
/// <see cref="AttachmentLimits.MaxFileSizeBytes"/>. A dedicated type
/// (instead of a generic IO error) so the insert flows can show the
/// specific "too large" message instead of a generic failure.
/// </summary>
public sealed class AttachmentTooLargeException : Exception
{
    public AttachmentTooLargeException(long limitBytes)
        : base($"Attachment exceeds the {limitBytes}-byte single-file limit.")
    {
        LimitBytes = limitBytes;
    }

    /// <summary>The limit the file exceeded, in bytes.</summary>
    public long LimitBytes { get; }
}
