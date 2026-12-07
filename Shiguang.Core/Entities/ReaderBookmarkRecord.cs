namespace Shiguang.Core.Entities;

/// <summary>
/// One bookmark (schema v6, table ReaderBookmarks). Same anchor model
/// as <see cref="ReaderProgressRecord"/> — position plus redundant
/// title/excerpt/pipeline-version for relocation after a reprocess.
/// The B1 batch fixes this structure; the bookmark UI itself is B2.
/// </summary>
public sealed class ReaderBookmarkRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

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

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
