namespace Shiguang.Core.Entities;

/// <summary>
/// One row of a book's chapter index (schema v6, table
/// ReaderChapterIndex). The chapter's normalized text itself lives in a
/// per-chapter file inside the book's library directory
/// (<see cref="TextFileName"/> is relative to that directory); the row
/// carries everything the shelf, the catalogue and the reader need
/// without opening the text: title and where it came from, character
/// length, and the image accounting the "this chapter has images"
/// placeholder in B2 will consume.
/// </summary>
public sealed class ReaderChapterRecord
{
    public Guid BookId { get; set; }

    /// <summary>Zero-based position within the book.</summary>
    public int Ordinal { get; set; }

    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// How the title was obtained (see ReaderTitleSources): toc /
    /// heading / firstline / front / pseudo. A file name NEVER appears
    /// here — review condition 3 forbids file-name titles in the
    /// catalogue.
    /// </summary>
    public string TitleSource { get; set; } = string.Empty;

    /// <summary>Character length of the chapter's normalized text.</summary>
    public int CharLength { get; set; }

    /// <summary>Chapter text file, relative to the book's library directory.</summary>
    public string TextFileName { get; set; } = string.Empty;

    /// <summary>Total image references in this chapter (EPUB only; 0 for TXT).</summary>
    public int ImageCount { get; set; }

    /// <summary>
    /// References to images that are NOT book-wide decorative repeats
    /// (headers/dividers referenced from nearly every chapter). B2's
    /// "本章含图" placeholder keys off this count, not
    /// <see cref="ImageCount"/>: on real domestic web-novel EPUBs the
    /// raw count fires on ~99.6% of chapters and carries no signal
    /// (spike sample archive, 《黎明之剑》).
    /// </summary>
    public int SubstantiveImageCount { get; set; }
}

/// <summary>Title provenance values stored in <see cref="ReaderChapterRecord.TitleSource"/>.</summary>
public static class ReaderTitleSources
{
    /// <summary>Title taken from the book's navigation (TOC) — highest priority.</summary>
    public const string Toc = "toc";

    /// <summary>Title is a chapter-heading line found in the text itself.</summary>
    public const string Heading = "heading";

    /// <summary>Title is the section's first short line (front matter without headings).</summary>
    public const string FirstLine = "firstline";

    /// <summary>Fallback title for a leading section with nothing better: 「卷首」.</summary>
    public const string Front = "front";

    /// <summary>Chapter was cut by the pseudo-chapter splitter (no heading / over the size threshold).</summary>
    public const string Pseudo = "pseudo";
}
