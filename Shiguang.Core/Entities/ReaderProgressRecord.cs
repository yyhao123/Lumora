namespace Shiguang.Core.Entities;

/// <summary>
/// Reading position of one book (schema v6, table ReaderProgress), in
/// the anchor form the spike review fixed (condition 1): the position
/// proper is (ChapterIndex, CharOffset) into the NORMALIZED text, and
/// the row redundantly stores the chapter title, a context excerpt
/// around the anchor (the up-to-32 chars leading up to it — ReaderAnchor.AnchorContext) and the TextPipeline version the
/// anchor was written against. The redundancy is what makes a later
/// pipeline upgrade recoverable: reprocessing relocates anchors by
/// title → excerpt search → chapter start, and NEVER applies an old
/// offset to new text directly.
/// </summary>
public sealed class ReaderProgressRecord
{
    public Guid BookId { get; set; }

    public int ChapterIndex { get; set; }

    /// <summary>Character offset within the chapter's normalized text.</summary>
    public int CharOffset { get; set; }

    /// <summary>Title of the chapter the anchor points into, as written.</summary>
    public string ChapterTitle { get; set; } = string.Empty;

    /// <summary>The anchor's context excerpt (up to 32 chars leading up to the anchor — ReaderAnchor), for relocation.</summary>
    public string AnchorContext { get; set; } = string.Empty;

    /// <summary>TextPipeline version the anchor was written against.</summary>
    public int PipelineVersion { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
