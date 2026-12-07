namespace Shiguang.Core.Entities;

/// <summary>
/// One saved excerpt （书摘） (schema v7, table ReaderExcerpts): a span
/// of chapter text the reader long-pressed and kept. The anchor is
/// the same character-offset system as progress and bookmarks
/// (chapter index + start/end offsets into the chapter's normalized
/// text), and the record additionally carries a SNAPSHOT of the
/// selected text — the snapshot is the excerpt's value: it survives
/// a pipeline re-run verbatim, and when the stored offsets can no
/// longer be trusted (pipeline version mismatch) the jump back
/// re-finds the position by searching the chapter for the snapshot
/// instead of applying stale offsets to new text.
/// </summary>
public sealed class ReaderExcerptRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    public int ChapterIndex { get; set; }

    /// <summary>First selected character's offset within the chapter's normalized text.</summary>
    public int StartOffset { get; set; }

    /// <summary>Offset one past the last selected character (the selection's end caret).</summary>
    public int EndOffset { get; set; }

    /// <summary>Title of the chapter the excerpt was taken from, as written.</summary>
    public string ChapterTitle { get; set; } = string.Empty;

    /// <summary>The selected text itself, exactly as it stood when saved.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Reserved for a future note field (schema v7 ships the column;
    /// the B4 batch builds no note UI).
    /// </summary>
    public string? Note { get; set; }

    /// <summary>TextPipeline version the offsets were written against.</summary>
    public int PipelineVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
