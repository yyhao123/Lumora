using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// Incremental pagination of one chapter (design §3.1/§3.2): layout
/// happens on the UI thread in time slices of at most
/// <see cref="SliceBudget"/> — no background layout thread (review
/// ruling 3). Pages stream out as they fill, so the first page is
/// readable long before the chapter total is known. The session owns
/// the under-construction <see cref="ChapterLayout"/>; once complete,
/// ownership passes to the caller (the layout cache) via
/// <see cref="TakeLayout"/>.
/// </summary>
public sealed class PaginationSession : IDisposable
{
    /// <summary>Per-slice time budget for incremental layout on the UI thread (design §3.2).</summary>
    public static readonly TimeSpan SliceBudget = TimeSpan.FromMilliseconds(8);

    /// <summary>Font size of the 「本章含图」 placeholder label (visual spec §1.4: 12 sp).</summary>
    public const double PlaceholderFontSize = 12;

    /// <summary>
    /// Default placeholder label (visual spec §1.4). This string is the
    /// text the layout engine measures and draws for the image row, so it
    /// stays the stored label. A translation would be a different measured line.
    /// </summary>
    public const string PlaceholderText = "本章含图";

    private readonly LayoutFingerprint _fingerprint;
    private readonly IBrush _inkBrush;
    private readonly IBrush _placeholderInkBrush;
    private readonly List<(int Start, int Length)> _paragraphRanges;
    private readonly ChapterLayout _layout;
    private readonly string _text;

    private int _nextParagraph;
    private bool _layoutTaken;
    private bool _disposed;

    // Page under construction.
    private List<PageLine> _pageLines = [];
    private double _pageY;
    private int _pageStartOffset;

    // Scroll accounting cursor + the paragraph of the last appended line.
    private double _scrollY;
    private ParagraphLayout? _previousLineParagraph;

    public PaginationSession(
        int chapterIndex,
        string text,
        LayoutFingerprint fingerprint,
        IBrush inkBrush,
        IBrush placeholderInkBrush,
        bool hasSubstantiveImages)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _fingerprint = fingerprint ?? throw new ArgumentNullException(nameof(fingerprint));
        _inkBrush = inkBrush ?? throw new ArgumentNullException(nameof(inkBrush));
        _placeholderInkBrush = placeholderInkBrush ?? throw new ArgumentNullException(nameof(placeholderInkBrush));
        _paragraphRanges = SplitParagraphs(text);
        _layout = new ChapterLayout(chapterIndex, text, fingerprint);

        if (hasSubstantiveImages)
        {
            AddImagePlaceholderRow();
        }
    }

    /// <summary>The layout under construction; its Pages/Lines grow as <see cref="Advance"/> runs.</summary>
    public ChapterLayout Layout => _layout;

    public bool IsComplete { get; private set; }

    /// <summary>True once at least one full page has been produced (or the session completed).</summary>
    public bool HasFirstPage => _layout.Pages.Count > 0 || IsComplete;

    /// <summary>
    /// Lays out paragraphs until the time budget is spent (always at
    /// least one paragraph, so a slice can never stall). Returns true
    /// when the chapter is fully laid out.
    /// </summary>
    public bool Advance(TimeSpan budget)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsComplete)
        {
            return true;
        }

        var stopwatch = Stopwatch.StartNew();
        while (_nextParagraph < _paragraphRanges.Count)
        {
            LayoutParagraph(_paragraphRanges[_nextParagraph]);
            _nextParagraph++;
            if (stopwatch.Elapsed >= budget && _nextParagraph < _paragraphRanges.Count)
            {
                return false;
            }
        }

        FlushPage();
        _layout.TotalContentHeight = _scrollY;
        IsComplete = true;
        return true;
    }

    /// <summary>Hands the completed layout to its new owner (the cache). The session must not be used afterwards.</summary>
    public ChapterLayout TakeLayout()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsComplete)
        {
            throw new InvalidOperationException("The layout can only be taken once pagination completes.");
        }

        _layoutTaken = true;
        return _layout;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (!_layoutTaken)
        {
            _layout.Dispose();
        }
    }

    // ------------------------------------------------------------ internals

    /// <summary>
    /// The chapter-level image placeholder row (review ruling 6): at
    /// most one per chapter, only when B1 counted substantive images;
    /// character length 0, occupies one body line of height, belongs
    /// to no paragraph and never enters the paragraph tiling checks.
    /// Its draw handle is a small label layout in the placeholder ink.
    /// </summary>
    private void AddImagePlaceholderRow()
    {
        var settings = _fingerprint.Settings;
        var labelLayout = new TextLayout(
            PlaceholderText,
            Typeface.Default,
            PlaceholderFontSize,
            _placeholderInkBrush,
            TextAlignment.Left,
            TextWrapping.NoWrap,
            maxWidth: _fingerprint.TextWidth,
            lineHeight: PlaceholderFontSize * settings.LineHeightMultiplier);
        _layout.Own(labelLayout);

        var row = new LineBox
        {
            CharStart = 0,
            CharLength = 0,
            Height = settings.NominalLineHeight,
            Line = labelLayout.TextLines.Count > 0 ? labelLayout.TextLines[0] : null,
            Paragraph = null,
            LineIndexInParagraph = -1,
            IsImagePlaceholder = true,
            SpaceBefore = 0,
            AbsoluteY = 0,
        };
        AppendLine(row);
    }

    private void LayoutParagraph((int Start, int Length) range)
    {
        var settings = _fingerprint.Settings;
        var paragraphText = range.Length == 0
            ? string.Empty
            : _text.Substring(range.Start, range.Length);
        var textLayout = new TextLayout(
            paragraphText,
            Typeface.Default,
            settings.FontSize,
            _inkBrush,
            TextAlignment.Left,
            TextWrapping.Wrap,
            maxWidth: _fingerprint.TextWidth,
            lineHeight: settings.NominalLineHeight);

        var lines = new List<LineBox>(textLayout.TextLines.Count);
        var paragraph = new ParagraphLayout
        {
            StartOffset = range.Start,
            Length = range.Length,
            Layout = textLayout,
            Lines = lines,
        };

        if (range.Length == 0)
        {
            // An empty paragraph is exactly one zero-length row that
            // occupies one line of height and draws nothing (spike
            // semantics, design §2.1). Its measured height comes from
            // its own (empty) layout's single line.
            var height = textLayout.TextLines.Count > 0
                ? textLayout.TextLines[0].Height
                : settings.NominalLineHeight;
            lines.Add(new LineBox
            {
                CharStart = range.Start,
                CharLength = 0,
                Height = height,
                Line = null,
                Paragraph = paragraph,
                LineIndexInParagraph = 0,
            });
        }
        else
        {
            var tilingOk = CheckTiling(textLayout, range.Length);
            var consumed = 0;
            for (var li = 0; li < textLayout.TextLines.Count; li++)
            {
                var textLine = textLayout.TextLines[li];
                int charStart, charLength;
                if (tilingOk)
                {
                    // Authoritative values straight from the line object (design §2.2 item 2).
                    charStart = range.Start + textLine.FirstTextSourceIndex;
                    charLength = textLine.Length;
                    consumed = textLine.FirstTextSourceIndex + textLine.Length;
                }
                else
                {
                    // Repair path: cumulative assignment with the last
                    // line absorbing the remainder (the spike's
                    // method). Flagged on the layout; the corpus tests
                    // assert this never fires on representative texts.
                    _layout.TilingRepaired = true;
                    charLength = li == textLayout.TextLines.Count - 1
                        ? range.Length - consumed
                        : Math.Min(textLine.Length, range.Length - consumed);
                    if (charLength < 0)
                    {
                        charLength = 0;
                    }

                    charStart = range.Start + consumed;
                    consumed += charLength;
                }

                lines.Add(new LineBox
                {
                    CharStart = charStart,
                    CharLength = charLength,
                    Height = textLine.Height,
                    Line = textLine,
                    Paragraph = paragraph,
                    LineIndexInParagraph = li,
                });
            }
        }

        _layout.Paragraphs.Add(paragraph);
        foreach (var line in lines)
        {
            AppendLine(line);
        }
    }

    /// <summary>
    /// Tiling assertion (design §2.2 item 2): the paragraph's line
    /// intervals, taken from the line objects themselves, must cover
    /// [0, paragraphLength) exactly — no gaps, no overlaps.
    /// </summary>
    private static bool CheckTiling(TextLayout layout, int paragraphLength)
    {
        var lines = layout.TextLines;
        if (lines.Count == 0)
        {
            return paragraphLength == 0;
        }

        var cursor = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].FirstTextSourceIndex != cursor)
            {
                return false;
            }

            cursor += lines[i].Length;
        }

        return cursor == paragraphLength;
    }

    /// <summary>Adds one line to the flat table, the scroll accounting and the page under construction.</summary>
    private void AppendLine(LineBox line)
    {
        // Scroll accounting: paragraph spacing is charged before a
        // body paragraph's first line when the previous line belongs
        // to a different paragraph (empty paragraphs count as
        // separators, mirroring the paged rule; the image placeholder
        // row, whose Paragraph is null, never triggers it and never
        // carries it).
        var isBodyParagraphStart = line.Paragraph is { Length: > 0 } && line.LineIndexInParagraph == 0;
        var spaceBefore = isBodyParagraphStart
            && _previousLineParagraph is not null
            && !ReferenceEquals(_previousLineParagraph, line.Paragraph)
                ? _fingerprint.Settings.ParagraphSpacing
                : 0.0;
        _previousLineParagraph = line.Paragraph;

        line.SpaceBefore = spaceBefore;
        line.AbsoluteY = _scrollY + spaceBefore;
        _scrollY = line.AbsoluteY + line.Height;
        _layout.Lines.Add(line);

        PlaceOnPage(line);
    }

    private void PlaceOnPage(LineBox line)
    {
        var settings = _fingerprint.Settings;
        var usableHeight = _fingerprint.UsableHeight;

        // Paged accounting (spike rules, review-verified): paragraph
        // spacing is charged when a paragraph's first line lands on a
        // page that already has content, and dropped when the line is
        // flushed to a page top. Empty-paragraph rows never carry it.
        var space = 0.0;
        if (line.Paragraph is not null
            && line.LineIndexInParagraph == 0
            && line.Paragraph.Length > 0
            && _pageLines.Count > 0)
        {
            space = settings.ParagraphSpacing;
        }

        var cost = line.Height + space;
        if (_pageY > 0 && _pageY + cost > usableHeight)
        {
            FlushPage();
            space = 0;
            cost = line.Height;
        }

        if (_pageLines.Count == 0)
        {
            _pageStartOffset = line.CharStart;
        }

        _pageLines.Add(new PageLine { Line = line, Y = _pageY + space });
        _pageY += cost;
    }

    private void FlushPage()
    {
        if (_pageLines.Count == 0)
        {
            return;
        }

        var last = _pageLines[^1].Line;
        _layout.Pages.Add(new ReaderPage
        {
            StartOffset = _pageStartOffset,
            EndOffset = last.CharStart + last.CharLength,
            Lines = _pageLines,
            ContentHeight = _pageY,
        });
        _pageLines = [];
        _pageY = 0;
    }

    /// <summary>
    /// Paragraph ranges (start, length) split on '\n'; the newline
    /// characters belong to no paragraph but are accounted for in the
    /// offsets (spike semantics, unchanged).
    /// </summary>
    internal static List<(int Start, int Length)> SplitParagraphs(string text)
    {
        var ranges = new List<(int, int)>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                ranges.Add((start, i - start));
                start = i + 1;
            }
        }

        if (start < text.Length)
        {
            ranges.Add((start, text.Length - start));
        }
        else if (text.Length == 0)
        {
            ranges.Add((0, 0));
        }

        return ranges;
    }
}
