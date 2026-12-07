using Shiguang.Core.Reader.Layout;

namespace Shiguang.App.Reader;

/// <summary>
/// The seamless scroll stream's geometry (B3 fix batch, problem 2):
/// a contiguous run of presented chapters stacked in ONE scroll
/// surface, in true stack coordinates — the same coordinates the
/// ScrollViewer reports offsets in. A chapter's block is
/// MarginTop + content height + MarginBottom (exactly what its
/// presentation control measures), consecutive blocks are joined by
/// an inline separator of <see cref="SeparatorHeight"/>, and a line's
/// stack Y is block start + MarginTop + the line's AbsoluteY.
///
/// This replaces B2's single-chapter account, whose frame quietly
/// dropped MarginTop (offset ≡ content Y, the renderer adding the
/// margin on top): round-trip consistent for ONE chapter, but with
/// several chapters stacked the margins accumulate per chapter and
/// only the true stack frame keeps Locate and LineStackY inverse to
/// each other. The paged view is untouched — it never used this
/// account.
///
/// Pure value geometry: no layouts are owned here, only their
/// measured heights, so the compensation arithmetic (a chapter
/// leaving/entering the top of the window shifts every remaining
/// block by exactly its block + separator) is unit-testable without
/// a surface.
/// </summary>
public sealed class ReaderScrollStream
{
    /// <summary>Height of the inline 「— 本章完 —」 separator between two presented chapters.</summary>
    public const double SeparatorHeight = 72;

    private readonly int[] _chapters;
    private readonly double[] _blockStarts;
    private readonly double _marginTop;

    private ReaderScrollStream(int[] chapters, double[] blockStarts, double marginTop, double totalHeight)
    {
        _chapters = chapters;
        _blockStarts = blockStarts;
        _marginTop = marginTop;
        TotalHeight = totalHeight;
    }

    /// <summary>
    /// Builds the stream over <paramref name="chapters"/> (ascending,
    /// contiguous chapter indices with their measured content
    /// heights — the line table's TotalContentHeight).
    /// </summary>
    public static ReaderScrollStream Build(
        IReadOnlyList<(int ChapterIndex, double ContentHeight)> chapters,
        double marginTop,
        double marginBottom)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        if (chapters.Count == 0)
        {
            throw new ArgumentException("A scroll stream presents at least one chapter.", nameof(chapters));
        }

        var indices = new int[chapters.Count];
        var starts = new double[chapters.Count];
        var y = 0.0;
        for (var i = 0; i < chapters.Count; i++)
        {
            if (i > 0 && chapters[i].ChapterIndex != chapters[i - 1].ChapterIndex + 1)
            {
                throw new ArgumentException("Stream chapters must be contiguous and ascending.", nameof(chapters));
            }

            indices[i] = chapters[i].ChapterIndex;
            starts[i] = y;
            y += marginTop + chapters[i].ContentHeight + marginBottom;
            if (i + 1 < chapters.Count)
            {
                y += SeparatorHeight;
            }
        }

        return new ReaderScrollStream(indices, starts, marginTop, y);
    }

    public int Count => _chapters.Length;

    public int BaseChapter => _chapters[0];

    public int TopChapter => _chapters[^1];

    public double TotalHeight { get; }

    public bool Contains(int chapterIndex) => Array.IndexOf(_chapters, chapterIndex) >= 0;

    /// <summary>Stack Y of a chapter block's top (its MarginTop starts here). Throws when not presented.</summary>
    public double BlockStart(int chapterIndex)
    {
        var i = Array.IndexOf(_chapters, chapterIndex);
        if (i < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(chapterIndex), chapterIndex, "Chapter is not presented in this stream.");
        }

        return _blockStarts[i];
    }

    /// <summary>Stack Y of a line: block start + MarginTop + the line's content-relative AbsoluteY.</summary>
    public double LineStackY(int chapterIndex, double lineAbsoluteY) =>
        BlockStart(chapterIndex) + _marginTop + lineAbsoluteY;

    /// <summary>
    /// Which presented chapter owns the line at the viewport top for
    /// a scroll offset, and that offset expressed in the chapter's
    /// content coordinates (0 = first line's top). The chapter whose
    /// content top (block start + MarginTop) is the last one at or
    /// above <paramref name="stackY"/> owns it: while the separator
    /// below a chapter crosses the top, the chapter above still owns
    /// the position (its local Y runs past its content end and the
    /// line search clamps to its last line); the next chapter takes
    /// over the moment its first line reaches the top.
    /// </summary>
    public (int ChapterIndex, double LocalContentY) Locate(double stackY)
    {
        var segment = 0;
        for (var i = 0; i < _chapters.Length; i++)
        {
            if (_blockStarts[i] + _marginTop <= stackY)
            {
                segment = i;
            }
            else
            {
                break;
            }
        }

        return (_chapters[segment], stackY - _blockStarts[segment] - _marginTop);
    }

    /// <summary>
    /// The offset correction when the presented window slides from
    /// <paramref name="oldStream"/> to <paramref name="newStream"/>:
    /// how far the block start of a chapter present in BOTH streams
    /// moved. Adding this to the scroll offset keeps every visible
    /// line at the same viewport position — a chapter dropped above
    /// pulls the offset down by exactly its block + separator, a
    /// chapter inserted above pushes it up by the same measure. This
    /// is the compensation that makes the ±1 window's slide invisible.
    /// </summary>
    public static double ShiftBetween(ReaderScrollStream oldStream, ReaderScrollStream newStream, int chapterIndex) =>
        newStream.BlockStart(chapterIndex) - oldStream.BlockStart(chapterIndex);
}

/// <summary>
/// What the session presents in scroll mode right now: the stream
/// geometry plus the layout object behind each presented chapter
/// (the view renders exactly these, in this order).
/// </summary>
public sealed record ReaderScrollPresentation(
    ReaderScrollStream Stream,
    IReadOnlyList<(int ChapterIndex, ChapterLayout Layout)> Chapters);
