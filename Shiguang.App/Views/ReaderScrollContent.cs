using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Shiguang.App.Reader;
using Shiguang.Core.Reader.Layout;

namespace Shiguang.App.Views;

/// <summary>
/// The scroll-mode presentation of the SAME line table the paged
/// control draws (review ruling 4): the chapter's lines at their
/// absolute Y positions, culled to the viewport window the hosting
/// ScrollViewer reports. One instance per presented chapter in the
/// seamless stream (B3 fix batch): the inline separator between
/// chapters lives OUTSIDE these controls (a sibling in the stream
/// panel), so its height never enters any line table's total-height
/// account — the note ruling 4 asked to leave in the code; the
/// stream geometry (ReaderScrollStream) accounts separators itself.
/// Rendering only ever TRANSLATES: a scroll offset change moves the
/// surface and re-culls the window — it never rebuilds this
/// control's layout (the auto-scroll jitter fix: offsets are not a
/// layout input).
/// </summary>
public sealed class ReaderScrollContent : Control
{
    private ChapterLayout? _layout;
    private IBrush _placeholderInk = Brushes.Gray;
    private double _viewportOffsetY;
    private double _viewportHeight = 800;

    public ChapterLayout? Layout
    {
        get => _layout;
        set
        {
            _layout = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public IBrush PlaceholderInk
    {
        get => _placeholderInk;
        set
        {
            _placeholderInk = value;
            InvalidateVisual();
        }
    }

    private ReaderSelectionRange? _selection;
    private ReaderSelectionRange? _transientHighlight;
    private IBrush _selectionBrush = Brushes.Transparent;

    /// <summary>The active text selection (B4), drawn as an overlay when it belongs to this control's chapter.</summary>
    public ReaderSelectionRange? Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            InvalidateVisual();
        }
    }

    /// <summary>The excerpt jump-back flash (B4): same overlay, no handles.</summary>
    public ReaderSelectionRange? TransientHighlight
    {
        get => _transientHighlight;
        set
        {
            _transientHighlight = value;
            InvalidateVisual();
        }
    }

    public IBrush SelectionBrush
    {
        get => _selectionBrush;
        set
        {
            _selectionBrush = value;
            InvalidateVisual();
        }
    }

    /// <summary>The ScrollViewer's current vertical offset + viewport height, for line culling.</summary>
    public void SetViewportWindow(double offsetY, double viewportHeight)
    {
        _viewportOffsetY = offsetY;
        _viewportHeight = Math.Max(1, viewportHeight);
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_layout is null)
        {
            return new Size(availableSize.Width, 0);
        }

        var settings = _layout.Fingerprint.Settings;
        return new Size(
            availableSize.Width,
            settings.MarginTop + _layout.TotalContentHeight + settings.MarginBottom);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_layout is null || _layout.Lines.Count == 0)
        {
            return;
        }

        var settings = _layout.Fingerprint.Settings;
        var textWidth = _layout.Fingerprint.TextWidth;
        var windowTop = _viewportOffsetY - _viewportHeight;
        var windowBottom = _viewportOffsetY + _viewportHeight * 2;

        // Binary search for the first line that can be visible.
        var lines = _layout.Lines;
        int lo = 0, hi = lines.Count - 1, first = lines.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (lines[mid].AbsoluteY + lines[mid].Height >= windowTop)
            {
                first = mid;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        for (var i = first; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.AbsoluteY > windowBottom)
            {
                break;
            }

            var y = settings.MarginTop + line.AbsoluteY;
            // Selection / transient highlight (B4): a draw-time
            // overlay UNDER the glyphs, from the font metrics'
            // distances — the line table is never touched.
            DrawRangeHighlight(context, line, settings.MarginLeft, y, _selection);
            DrawRangeHighlight(context, line, settings.MarginLeft, y, _transientHighlight);
            if (line.IsImagePlaceholder)
            {
                ReaderPlaceholderRenderer.Draw(context, line, settings.MarginLeft, y, textWidth, _placeholderInk);
            }
            else if (line.Line is { } textLine)
            {
                textLine.Draw(context, new Point(settings.MarginLeft, y));
            }
        }
    }

    private void DrawRangeHighlight(DrawingContext context, LineBox line, double marginLeft, double lineTop, ReaderSelectionRange? range)
    {
        if (range is null || _layout is null || range.ChapterIndex != _layout.ChapterIndex || line.CharLength == 0)
        {
            return;
        }

        if (ReaderSelectionGeometry.LineSpan(line, range.StartOffset, range.EndOffset) is not { } span)
        {
            return;
        }

        var x0 = ReaderSelectionGeometry.XFromOffset(line, span.From);
        var x1 = ReaderSelectionGeometry.XFromOffset(line, span.To);
        if (x1 > x0)
        {
            context.FillRectangle(_selectionBrush, new Rect(marginLeft + x0, lineTop, x1 - x0, line.Height));
        }
    }
}
