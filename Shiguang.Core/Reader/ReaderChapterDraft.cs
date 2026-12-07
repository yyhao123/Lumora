namespace Shiguang.Core.Reader;

/// <summary>
/// One finished chapter as produced by a pipeline run, handed to the
/// chapter sink (the library service writes it to disk; analysis runs
/// just count). <see cref="Text"/> is the chapter's normalized text —
/// paragraphs joined by single '\n', no trailing newline.
/// <see cref="ImageRefs"/> maps each referenced image (book-relative
/// path) to its reference count WITHIN this chapter; the library
/// service aggregates these book-wide to split decorative repeats from
/// substantive images before the index row is written.
/// </summary>
public sealed record ReaderChapterDraft(
    string Title,
    string TitleSource,
    string Text,
    IReadOnlyDictionary<string, int> ImageRefs)
{
    public int CharLength => Text.Length;

    public int ImageCount => ImageRefs.Values.Sum();
}

/// <summary>
/// A chapter reduced to the metadata the library service may retain
/// once the chapter's text is written to disk (review condition 4):
/// title, title source, character count and image references — enough
/// to build the index row and run the book-wide image accounting, and
/// deliberately NO text. The service projects every draft through
/// <see cref="FromDraft"/> in the sink, so a whole book's texts never
/// sit in a service-side list waiting for the run to finish.
/// </summary>
public sealed record ReaderChapterMetadata(
    string Title,
    string TitleSource,
    int CharLength,
    IReadOnlyDictionary<string, int> ImageRefs)
{
    public int ImageCount => ImageRefs.Values.Sum();

    public static ReaderChapterMetadata FromDraft(ReaderChapterDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return new ReaderChapterMetadata(draft.Title, draft.TitleSource, draft.Text.Length, draft.ImageRefs);
    }
}

/// <summary>Aggregate outcome of one pipeline run over one source file.</summary>
public sealed record ReaderPipelineResult(
    string Format,
    string Title,
    string Author,
    string? EncodingName,
    int TotalChars,
    int ChapterCount,
    bool TilingExact,
    int? TocEntryCount,
    int? TocMatchedCount,
    IReadOnlyList<string> Warnings);

/// <summary>
/// What the import confirmation screen shows before anything is
/// stored: the pipeline's read of the file under the currently chosen
/// options (analysis runs the real pipeline and discards the texts).
/// </summary>
public sealed record ReaderImportPreview(
    string Format,
    string Title,
    string Author,
    string? DetectedEncodingName,
    int ChapterCount,
    int TotalChars,
    bool TilingExact,
    int? TocEntryCount,
    int? TocMatchedCount,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Title ↔ TOC consistency over the TOC entries, when the book has a TOC.</summary>
    public double? TocConsistencyRate =>
        TocEntryCount is > 0 ? (double)(TocMatchedCount ?? 0) / TocEntryCount.Value : null;
}

/// <summary>
/// An import failure the user can act on. The message is user-facing
/// Chinese, finalized at the throw site (encrypted EPUB, unsupported
/// format, corrupt file) — view-models show it verbatim and never log
/// book content alongside it.
/// </summary>
public sealed class ReaderImportException : Exception
{
    public ReaderImportException(string message) : base(message)
    {
    }

    public ReaderImportException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
