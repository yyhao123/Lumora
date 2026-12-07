namespace Shiguang.Core.Entities;

/// <summary>
/// One imported novel on the reader bookshelf (schema v6, table
/// ReaderBooks). Books live entirely outside the diary/vault/SSH
/// domains (plan D5: plaintext in the app-private reader library, never
/// encrypted, never in the FTS index). The pipeline-produced fields
/// (encoding, <see cref="TextPipelineVersion"/>, totals, tiling and TOC
/// statistics) are stored with the book so the shelf can show them and
/// a later reprocess can tell exactly which pipeline produced the
/// cached chapter texts.
/// </summary>
public sealed class ReaderBookRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get; set; } = string.Empty;

    public string Author { get; set; } = string.Empty;

    /// <summary>Source format discriminator: <c>txt</c> or <c>epub</c> (see ReaderFormats).</summary>
    public string Format { get; set; } = string.Empty;

    /// <summary>File name of the copied source inside the book's library directory.</summary>
    public string SourceFileName { get; set; } = string.Empty;

    /// <summary>Original file name as picked by the user (display + re-import hints).</summary>
    public string OriginalFileName { get; set; } = string.Empty;

    public long SourceBytes { get; set; }

    /// <summary>
    /// Encoding the TXT pipeline decoded with (web name, e.g. utf-8 /
    /// gb2312 / utf-16). Null for EPUB, whose text is Unicode by format.
    /// </summary>
    public string? EncodingName { get; set; }

    /// <summary>TextPipeline version that produced the stored chapter texts.</summary>
    public int TextPipelineVersion { get; set; }

    /// <summary>Whether the hard-line-break merge paragraph strategy was applied at import.</summary>
    public bool MergeHardLineBreaks { get; set; } = true;

    public int TotalChars { get; set; }

    public int ChapterCount { get; set; }

    /// <summary>
    /// TXT only: the byte-tiling reconciliation (sum of scanned line
    /// bytes + BOM == file size) held exactly. False means the file
    /// contains byte sequences the decoder had to replace, so stored
    /// offsets are best-effort — the import result says so out loud
    /// (review condition 6). Always true for EPUB.
    /// </summary>
    public bool TilingExact { get; set; } = true;

    /// <summary>EPUB only: navigation (TOC) entries that carry a link. Null for TXT.</summary>
    public int? TocEntryCount { get; set; }

    /// <summary>
    /// EPUB only: TOC entries whose title is the title of the chapter
    /// that starts at their target section. The B1 acceptance metric
    /// "title ↔ TOC consistency" is Matched/Entry over the books that
    /// have a TOC. Null for TXT.
    /// </summary>
    public int? TocMatchedCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? LastReadAt { get; set; }
}
