namespace Shiguang.Core.Attachments;

public sealed record AttachmentSaveResult(
    Guid AttachmentId,
    string FileName,
    string RelativePath,
    string AbsolutePath);
