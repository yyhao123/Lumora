namespace Shiguang.Core.Attachments;

/// <summary>
/// A generic (non-image) attachment has been saved and is ready to be
/// inserted into the document as an attachment card. Mirrors
/// <see cref="EditorImageInsertResult"/>: <see cref="StoredSource"/>
/// is the stored relative path (<c>attachments/…</c>) the card's href
/// points at.
/// </summary>
public sealed record EditorAttachmentInsertResult(
    Guid AttachmentId,
    string DisplayName,
    long SizeBytes,
    string StoredSource);
