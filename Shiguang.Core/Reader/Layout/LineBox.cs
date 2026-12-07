using Avalonia.Media.TextFormatting;

namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// One row of the line table — the single layout fact every view
/// (paged, scrolling) is a projection of (design §2.1). Character
/// interval and height are the text stack's measured values
/// (<see cref="TextLine.FirstTextSourceIndex"/>, <see cref="TextLine.Length"/>,
/// <see cref="TextLine.Height"/>), never recomputed downstream.
/// </summary>
public sealed class LineBox
{
    /// <summary>Character offset of this line's first character within the chapter text.</summary>
    public required int CharStart { get; init; }

    /// <summary>Characters on this line. Zero for placeholder rows (empty paragraph, image hint).</summary>
    public required int CharLength { get; init; }

    /// <summary>Measured line height — the only cost figure in the whole system.</summary>
    public required double Height { get; init; }

    /// <summary>
    /// Draw handle. Null for rows that occupy height but draw nothing
    /// (an empty paragraph's single row).
    /// </summary>
    public TextLine? Line { get; init; }

    /// <summary>
    /// Owning paragraph layout; null ONLY for the chapter-level image
    /// placeholder row (review ruling 6: the placeholder hangs on the
    /// chapter, belongs to no paragraph, and never enters the
    /// paragraph tiling assertion). Wired by the engine while the
    /// line table is being built (internal set).
    /// </summary>
    public ParagraphLayout? Paragraph { get; internal set; }

    /// <summary>Index of this line inside its paragraph layout; −1 for the image placeholder row.</summary>
    public int LineIndexInParagraph { get; init; } = -1;

    /// <summary>True for the chapter-level 「本章含图」 placeholder row (at most one per chapter).</summary>
    public bool IsImagePlaceholder { get; init; }

    /// <summary>
    /// Paragraph spacing charged before this line in the SCROLL
    /// accounting (spacing between two body paragraphs). The paged
    /// view applies its own page-top rule on top of the same line
    /// heights (design §2.1: one ledger, two projections).
    /// </summary>
    public double SpaceBefore { get; internal set; }

    /// <summary>Absolute Y of this line's top in the scroll view (includes <see cref="SpaceBefore"/>).</summary>
    public double AbsoluteY { get; internal set; }

    public int CharEnd => CharStart + CharLength;
}
