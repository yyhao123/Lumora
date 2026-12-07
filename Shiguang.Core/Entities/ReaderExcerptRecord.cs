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

    /// <summary>
    /// Snapshot of the book's title at excerpt time (schema v8). The
    /// diary stream shows excerpts from every book in one list, and —
    /// since the excerpt-diary batch — excerpts OUTLIVE their book
    /// (deleting a book no longer deletes its excerpts), so the title
    /// cannot be joined back from ReaderBooks: it is stored with the
    /// excerpt. Empty when the excerpt predates v8 and its book was
    /// already gone at migration time; the UI renders that as 《佚名》.
    /// </summary>
    public string BookTitle { get; set; } = string.Empty;

    /// <summary>The selected text itself, exactly as it stood when saved.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// The user's own annotation （批注） on the excerpt, plain text
    /// with line breaks preserved (schema v7 reserved the column; the
    /// excerpt-diary batch adds the editing UI on the excerpt detail
    /// page). Null when never annotated.
    /// </summary>
    public string? Note { get; set; }

    /// <summary>When the note was last edited (schema v8); null while the excerpt has no note edit on record.</summary>
    public DateTimeOffset? NoteUpdatedAt { get; set; }

    /// <summary>
    /// Whether the source book still exists. NOT a stored column:
    /// the cross-book query (<c>ListAllExcerptsAsync</c>) computes it
    /// with a LEFT JOIN so the diary stream and the detail page can
    /// grey out the jump-to-source action for orphan excerpts whose
    /// book was deleted. The per-book query leaves it true.
    /// </summary>
    public bool BookExists { get; set; } = true;

    /// <summary>TextPipeline version the offsets were written against.</summary>
    public int PipelineVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
