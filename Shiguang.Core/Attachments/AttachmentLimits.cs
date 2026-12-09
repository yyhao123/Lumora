namespace Shiguang.Core.Attachments;

/// <summary>
/// Hard limits of the attachment store (Phase 2 package C). The
/// single-file cap is the research's security boundary: it is also
/// what makes the current whole-file-in-memory pick path acceptable
/// — raising it requires switching the pick/save path to streaming
/// first.
/// </summary>
public static class AttachmentLimits
{
    /// <summary>Maximum size of one stored attachment file: 25 MB.</summary>
    public const long MaxFileSizeBytes = 25L * 1024 * 1024;
}
