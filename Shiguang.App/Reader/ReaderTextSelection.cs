using Avalonia.Media;
using Shiguang.Core.Reader.Layout;

namespace Shiguang.App.Reader;

/// <summary>
/// A text selection inside ONE chapter, in the reader's single
/// anchor system (B4): chapter index + the character offsets of the
/// selection's two carets in the chapter's normalized text — the
/// same offsets bookmarks and progress use, so an excerpt saved
/// from a selection needs no second coordinate system. Normalized:
/// StartOffset ≤ EndOffset, both carets, EndOffset one past the
/// last selected character.
/// </summary>
public sealed record ReaderSelectionRange(int ChapterIndex, int StartOffset, int EndOffset)
{
    public int Length => EndOffset - StartOffset;

    public bool IsEmpty => Length <= 0;

    public static ReaderSelectionRange Create(int chapterIndex, int a, int b) =>
        a <= b
            ? new ReaderSelectionRange(chapterIndex, a, b)
            : new ReaderSelectionRange(chapterIndex, b, a);
}

/// <summary>Which end of a selection a handle drag is moving.</summary>
public enum ReaderSelectionHandle
{
    Start,
    End,
}

/// <summary>
/// The initial selection a long-press lands (B4): mature readers
/// never select a bare caret — the press point grows into a natural
/// unit. The rules, by the pressed character's class:
///
///   • a Latin/digit word character → the maximal run of word
///     characters around it (the word);
///   • a CJK ideograph (Chinese has no word boundaries to find
///     without a segmenter) → the punctuation/whitespace-delimited
///     segment containing it — the phrase between punctuation
///     marks — capped at <see cref="MaxSegmentLength"/> characters:
///     a longer segment yields a window of that many characters
///     starting four characters before the pressed one (clamped
///     into the segment), so the pressed character always sits
///     inside the initial selection with text on both sides to
///     grow into;
///   • punctuation, a symbol or whitespace → that single character
///     (a surrogate pair counts as one character).
///
/// Pure text arithmetic: the geometry that produced the caret is
/// <see cref="ReaderSelectionGeometry"/>'s job.
/// </summary>
public static class ReaderSelectionUnit
{
    /// <summary>Cap on the initial CJK segment selection (see class remarks).</summary>
    public const int MaxSegmentLength = 12;

    /// <summary>Characters before the pressed one inside a capped segment window.</summary>
    public const int SegmentWindowLead = 4;

    public static (int Start, int End) Expand(string text, int caretOffset)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length == 0)
        {
            return (0, 0);
        }

        var caret = Math.Clamp(caretOffset, 0, text.Length);
        var pressed = caret < text.Length ? caret : text.Length - 1;
        var c = text[pressed];

        // A surrogate half carries no class of its own (its Unicode
        // category is Surrogate, neither symbol nor letter): the
        // pair is one character, selected whole.
        if (char.IsSurrogate(c))
        {
            return SingleChar(text, pressed);
        }

        if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c))
        {
            return SingleChar(text, pressed);
        }

        if (IsLatinWordChar(c))
        {
            var start = pressed;
            while (start > 0 && IsLatinWordChar(text[start - 1]))
            {
                start--;
            }

            var end = pressed + 1;
            while (end < text.Length && IsLatinWordChar(text[end]))
            {
                end++;
            }

            return (start, end);
        }

        // CJK (and any other letter): the delimited segment.
        var segStart = pressed;
        while (segStart > 0 && !IsDelimiter(text[segStart - 1]))
        {
            segStart--;
        }

        var segEnd = pressed + 1;
        while (segEnd < text.Length && !IsDelimiter(text[segEnd]))
        {
            segEnd++;
        }

        if (segEnd - segStart <= MaxSegmentLength)
        {
            return (segStart, segEnd);
        }

        var windowStart = Math.Clamp(pressed - SegmentWindowLead, segStart, segEnd - MaxSegmentLength);
        return (windowStart, windowStart + MaxSegmentLength);
    }

    private static bool IsLatinWordChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9')
            or (>= 'À' and <= 'ɏ');

    private static bool IsDelimiter(char c) =>
        char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c);

    /// <summary>One character at <paramref name="index"/>, widened to a full surrogate pair when split.</summary>
    private static (int Start, int End) SingleChar(string text, int index)
    {
        var start = index;
        var end = index + 1;
        if (char.IsHighSurrogate(text[index]) && end < text.Length && char.IsLowSurrogate(text[end]))
        {
            end++;
        }
        else if (char.IsLowSurrogate(text[index]) && start > 0 && char.IsHighSurrogate(text[start - 1]))
        {
            start--;
        }

        return (start, end);
    }
}

/// <summary>
/// Handle-drag arithmetic (B4): dragging one end of the selection
/// moves that caret; dragging it PAST the other end swaps the
/// handles' roles — the pointer keeps hold of the same physical
/// handle, which now represents the other end (the standard reader
/// behaviour, and the reason the return carries the handle back).
/// </summary>
public static class ReaderSelectionDragMath
{
    public static (ReaderSelectionRange Range, ReaderSelectionHandle Handle) ApplyDrag(
        ReaderSelectionRange range, ReaderSelectionHandle handle, int caretOffset)
    {
        var caret = Math.Max(0, caretOffset);
        return handle switch
        {
            ReaderSelectionHandle.Start => caret <= range.EndOffset
                ? (range with { StartOffset = caret }, ReaderSelectionHandle.Start)
                : (ReaderSelectionRange.Create(range.ChapterIndex, range.EndOffset, caret), ReaderSelectionHandle.End),
            _ => caret >= range.StartOffset
                ? (range with { EndOffset = caret }, ReaderSelectionHandle.End)
                : (ReaderSelectionRange.Create(range.ChapterIndex, caret, range.StartOffset), ReaderSelectionHandle.Start),
        };
    }
}

/// <summary>Kinds of motion that compete for the scroll surface while a selection handle is dragged (B4 fix round).</summary>
public enum ReaderScrollMotion
{
    /// <summary>The framework gesture recognizer's pan/fling — the reading finger's own scroll.</summary>
    GesturePan,

    /// <summary>The selection drag's own edge auto-scroll: the one finger-era offset source that stays legal during a drag.</summary>
    EdgeAutoScroll,

    /// <summary>Programmatic repositioning (open / jump / mode switch / stream window-slide compensation).</summary>
    Programmatic,
}

/// <summary>
/// Arbitration for the scroll surface during a selection handle
/// drag (B4 fix round). The defect this settles, proven against
/// Avalonia 12.2.1 with simulated touch on the real ScrollViewer:
/// the scroller's pan is driven by ScrollGestureRecognizer, which
/// the Pointer feeds through its gesture-target channel —
/// INDEPENDENT of the routed pointer events' Handled flag. B4's
/// wiring marked presses and moves handled in the tunnel phase and
/// the page panned anyway (a 150 DIP handle drag scrolled ≈345 DIP
/// in the probe). The one lever that stops the recognizer is
/// taking the pointer capture away from it: on capture it receives
/// PointerCaptureLost and ends the gesture — including a fling's
/// inertia already in flight (probe: a bare press during inertia
/// let the offset run on +819 DIP in 400 ms; the same press with
/// the capture stolen moved it 0.0).
///
/// This gate is the rule the view enforces with that capture:
/// while a handle drag is active, gesture panning is refused and
/// the drag's own edge auto-scroll (plus programmatic
/// repositioning) is the only motion allowed. BeginDrag returns
/// true exactly once per drag — the transition on which the view
/// steals the capture; EndDrag restores the surface.
/// </summary>
public sealed class ReaderSelectionDragGate
{
    public bool IsDragging { get; private set; }

    /// <summary>Enters the drag state. True only on the idle→dragging transition (the moment to steal the pointer capture); repeat calls while dragging are no-ops.</summary>
    public bool BeginDrag()
    {
        if (IsDragging)
        {
            return false;
        }

        IsDragging = true;
        return true;
    }

    /// <summary>Leaves the drag state. True when a drag was actually active.</summary>
    public bool EndDrag()
    {
        if (!IsDragging)
        {
            return false;
        }

        IsDragging = false;
        return true;
    }

    /// <summary>Whether a kind of scroll-surface motion is allowed right now.</summary>
    public bool Allows(ReaderScrollMotion motion) => motion switch
    {
        ReaderScrollMotion.GesturePan => !IsDragging,
        _ => true,
    };
}

/// <summary>
/// Geometry between pointer positions and character offsets (B4),
/// built entirely on the line table: a line's row gives the line
/// index for a Y, and Avalonia's font metrics
/// (<see cref="TextLine.GetCharacterHitFromDistance"/> /
/// <see cref="TextLine.GetDistanceFromCharacterHit"/>) give the
/// caret for an X within the line — no text is ever re-measured or
/// re-wrapped here.
///
/// Index discipline (verified against Avalonia 12.2.1):
/// CharacterHit indices are ABSOLUTE within the paragraph's text
/// source — the line's FirstTextSourceIndex is the line's start in
/// that same frame — so a chapter caret is
/// CharStart + (hit.FirstCharacterIndex − FirstTextSourceIndex)
/// + hit.TrailingLength, and the distance for a chapter offset uses
/// the character hit (FirstTextSourceIndex + offset − CharStart, 0).
/// </summary>
public static class ReaderSelectionGeometry
{
    /// <summary>The caret nearest to <paramref name="x"/> (distance from the line's text left edge) on one line.</summary>
    public static int CaretFromLineX(LineBox line, double x)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Line is not { } textLine || line.CharLength == 0)
        {
            return line.CharStart;
        }

        var hit = textLine.GetCharacterHitFromDistance(Math.Max(0, x));
        var within = hit.FirstCharacterIndex - textLine.FirstTextSourceIndex + hit.TrailingLength;
        return line.CharStart + Math.Clamp(within, 0, line.CharLength);
    }

    /// <summary>The distance from the line's text left edge to the caret at <paramref name="chapterOffset"/>.</summary>
    public static double XFromOffset(LineBox line, int chapterOffset)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Line is not { } textLine || line.CharLength == 0)
        {
            return 0;
        }

        var within = Math.Clamp(chapterOffset - line.CharStart, 0, line.CharLength);
        return textLine.GetDistanceFromCharacterHit(
            new CharacterHit(textLine.FirstTextSourceIndex + within, 0));
    }

    /// <summary>
    /// The line displaying a content Y (the scroll frame: a line's
    /// AbsoluteY space). The last line whose top is at or above the
    /// Y; the image placeholder row never takes the hit (the body
    /// line after it does), mirroring ChapterLayout.FindLineIndex.
    /// </summary>
    public static int FindLineIndexAtContentY(ChapterLayout layout, double contentY)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var lines = layout.Lines;
        if (lines.Count == 0)
        {
            return 0;
        }

        int lo = 0, hi = lines.Count - 1, ans = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (lines[mid].AbsoluteY <= contentY)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (lines[ans].IsImagePlaceholder && ans + 1 < lines.Count)
        {
            ans++;
        }

        return ans;
    }

    /// <summary>
    /// The caret for a point on a page: <paramref name="x"/> from
    /// the text left edge, <paramref name="y"/> from the page's
    /// content top (below MarginTop) — the frame ReaderPage draws in.
    /// </summary>
    public static int CaretFromPagePoint(ChapterLayout layout, int pageIndex, double x, double y)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (pageIndex < 0 || pageIndex >= layout.Pages.Count || layout.Pages[pageIndex].Lines.Count == 0)
        {
            return 0;
        }

        var lines = layout.Pages[pageIndex].Lines;
        var chosen = lines[0];
        foreach (var pageLine in lines)
        {
            if (pageLine.Y <= y)
            {
                chosen = pageLine;
            }
            else
            {
                break;
            }
        }

        return CaretFromLineX(chosen.Line, x);
    }

    /// <summary>The part of a selection falling on one line, in chapter offsets; null when disjoint.</summary>
    public static (int From, int To)? LineSpan(LineBox line, int selectionStart, int selectionEnd)
    {
        ArgumentNullException.ThrowIfNull(line);
        var from = Math.Max(selectionStart, line.CharStart);
        var to = Math.Min(selectionEnd, line.CharEnd);
        return to > from ? (from, to) : null;
    }

    /// <summary>
    /// The line index a caret at <paramref name="offset"/> is drawn
    /// on. An END caret belongs to the line it terminates: when the
    /// offset is exactly the next line's start, the previous line
    /// (whose CharEnd it is) owns it — that is where its handle and
    /// its highlight edge belong.
    /// </summary>
    public static int LineIndexForCaret(ChapterLayout layout, int offset, bool endCaret)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var index = layout.FindLineIndex(offset);
        if (endCaret && offset > 0 && index > 0
            && layout.Lines[index].CharStart == offset
            && layout.Lines[index - 1].CharEnd == offset)
        {
            index--;
        }

        return index;
    }

    /// <summary>
    /// Where a caret is drawn inside a chapter: the line owning it,
    /// the distance of the caret from the text left edge, and the
    /// line's top in the SCROLL frame (its AbsoluteY). The paged
    /// frame is <see cref="LocateCaretOnPage"/>.
    /// </summary>
    public static (LineBox Line, double X, double Top, double Height) LocateCaretInChapter(
        ChapterLayout layout, int offset, bool endCaret)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var line = layout.Lines[LineIndexForCaret(layout, offset, endCaret)];
        return (line, XFromOffset(line, offset), line.AbsoluteY, line.Height);
    }

    /// <summary>
    /// Where a caret is drawn on one page: the line owning it, the
    /// distance from the text left edge, and the line's top in the
    /// PAGE frame (its PageLine.Y, below MarginTop). Null when the
    /// caret's line is not on this page.
    /// </summary>
    public static (LineBox Line, double X, double Top, double Height)? LocateCaretOnPage(
        ChapterLayout layout, int pageIndex, int offset, bool endCaret)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (pageIndex < 0 || pageIndex >= layout.Pages.Count)
        {
            return null;
        }

        var lineIndex = LineIndexForCaret(layout, offset, endCaret);
        if (lineIndex < 0 || lineIndex >= layout.Lines.Count)
        {
            return null;
        }

        var target = layout.Lines[lineIndex];
        foreach (var pageLine in layout.Pages[pageIndex].Lines)
        {
            if (ReferenceEquals(pageLine.Line, target))
            {
                return (target, XFromOffset(target, offset), pageLine.Y, target.Height);
            }
        }

        return null;
    }
}
