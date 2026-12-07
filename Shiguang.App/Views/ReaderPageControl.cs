using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Shiguang.App.Reader;
using Shiguang.Core.Reader.Layout;

namespace Shiguang.App.Views;

/// <summary>
/// Draws the image placeholder row (visual spec §1.4): no fill, no
/// border — a small picture-frame glyph and the 「本章含图」 label,
/// centered as a group, on a row one body line high. Shared by the
/// paged control and the scroll content (both draw the same line
/// table, so the placeholder renders identically in both).
/// </summary>
internal static class ReaderPlaceholderRenderer
{
    private static readonly StreamGeometry FrameGeometry = StreamGeometry.Parse(
        "M3,4 L21,4 L21,20 L3,20 Z M3,17 L9,11 L13,15 L16,12 L21,17");

    public static void Draw(DrawingContext context, LineBox row, double contentX, double rowTop, double textWidth, IBrush ink)
    {
        if (row.Line is not { } labelLine)
        {
            return;
        }

        const double iconSize = 14;
        const double gap = 6;
        var groupWidth = iconSize + gap + labelLine.Width;
        var startX = contentX + Math.Max(0, (textWidth - groupWidth) / 2);
        var iconY = rowTop + Math.Max(0, (row.Height - iconSize) / 2);
        using (context.PushTransform(Matrix.CreateTranslation(startX, iconY)))
        {
            var scale = iconSize / 24.0;
            using (context.PushTransform(Matrix.CreateScale(scale, scale)))
            {
                context.DrawGeometry(null, new Pen(ink, 1.6), FrameGeometry);
            }
        }

        var labelY = rowTop + Math.Max(0, (row.Height - labelLine.Height) / 2);
        labelLine.Draw(context, new Point(startX + iconSize + gap, labelY));
    }
}

/// <summary>
/// The paged reading surface (design §2.3/§4): draws the CURRENT
/// page's lines straight from the engine's line table — each
/// <see cref="Avalonia.Media.TextFormatting.TextLine"/> draws itself,
/// no child controls, no re-wrapping. Gestures: tap thirds
/// (prev / menu / next) and horizontal drags with the adjacent page
/// linked in translation (spike-verified form). A turn commits only
/// through the adjacent-content provider the view wires to the
/// session VM; at a chapter edge with no ready neighbour the drag
/// damps and rebounds, and taps raise
/// <see cref="EdgeTurnRequested"/> so the session can switch chapters
/// (cross-chapter taps always work; cross-chapter drags are
/// conditional on the neighbour being laid out — design §4.3).
/// </summary>
public sealed class ReaderPageControl : Control
{
    private ChapterLayout? _layout;
    private int _pageIndex;
    private IBrush _paperBrush = Brushes.Transparent;
    private IBrush _placeholderInk = Brushes.Gray;

    private double _offsetX;
    private bool _pressed;
    private bool _dragging;
    private Point _pressPoint;
    private (ChapterLayout Layout, int PageIndex)? _dragTarget;

    // Release-velocity samples for the fling rule (ReaderTurnGesture):
    // the last two move positions with their timestamps.
    private double _prevMoveX;
    private DateTimeOffset _prevMoveTime;
    private double _lastMoveX;
    private DateTimeOffset _lastMoveTime;

    private DispatcherTimer? _animationTimer;
    private double _animFrom;
    private double _animTo;
    private DateTimeOffset _animStart;
    private TimeSpan _animDuration = TimeSpan.FromMilliseconds(220);
    private (ChapterLayout Layout, int PageIndex)? _animLanding;

    // ---- text selection (B4) ----
    private ReaderSelectionRange? _selection;
    private ReaderSelectionRange? _transientHighlight;
    private IBrush _selectionBrush = Brushes.Transparent;
    private readonly DispatcherTimer _longPressTimer;
    private readonly ReaderLongPressCandidate _longPress = new();
    private bool _longPressFired;
    private ReaderSelectionHandle? _dragHandle;
    private DispatcherTimer? _edgeFlipTimer;
    private int _edgeFlipDirection;

    /// <summary>The app-wide long-press threshold (550 ms — the diary cards' rule).</summary>
    private static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(550);

    /// <summary>How close (DIPs) a press must land to a selection handle to grab it.</summary>
    private const double HandleHitRadius = 30;

    /// <summary>Page-edge band (DIPs) a dragged handle dwells in to flip the page and keep selecting.</summary>
    private const double EdgeFlipBand = 36;

    private static readonly TimeSpan EdgeFlipDwell = TimeSpan.FromMilliseconds(380);

    public ReaderPageControl()
    {
        _longPressTimer = new DispatcherTimer { Interval = LongPressDuration };
        _longPressTimer.Tick += OnLongPressTimerTick;
    }

    /// <summary>The active selection, drawn as an overlay on this control's chapter (B4). Set by the host view from the session.</summary>
    public ReaderSelectionRange? Selection
    {
        get => _selection;
        set
        {
            _selection = value;
            if (value is null)
            {
                _dragHandle = null;
                StopEdgeFlipTimer();
            }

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

    private bool IsSelectingHere =>
        _selection is { } selection && _layout is not null && selection.ChapterIndex == _layout.ChapterIndex;

    /// <summary>A long-press landed: (chapter index, caret offset) — the session expands it into a unit selection.</summary>
    public event Action<int, int>? SelectionRequested;

    /// <summary>A handle drag moved the selection to a new span.</summary>
    public event Action<ReaderSelectionRange>? SelectionChanged;

    /// <summary>A press landed away from the selection: selection mode ends.</summary>
    public event Action? SelectionDismissed;

    /// <summary>An edge-flip during a handle drag landed: the session adopts the page but keeps the selection.</summary>
    public event Action<ChapterLayout, int>? SelectionFlipCommitted;

    /// <summary>direction (+1 next / −1 previous) → the page that would land, or null.</summary>
    public Func<int, (ChapterLayout Layout, int PageIndex)?>? AdjacentProvider { get; set; }

    /// <summary>False in the 无动画 page mode: turns swap instantly.</summary>
    public bool AnimateTurns { get; set; } = true;

    /// <summary>A turn finished (tap or drag): the session adopts the landed page.</summary>
    public event Action<ChapterLayout, int>? TurnCommitted;

    /// <summary>Tap at a chapter edge: the session must switch chapters (or refuse at the book's ends).</summary>
    public event Action<int>? EdgeTurnRequested;

    public event Action? CenterTapped;

    public bool IsInteracting => _pressed || _animationTimer is not null;

    public void ShowPage(ChapterLayout? layout, int pageIndex, IBrush paperBrush, IBrush placeholderInk)
    {
        StopAnimation();
        _layout = layout;
        _pageIndex = pageIndex;
        _paperBrush = paperBrush;
        _placeholderInk = placeholderInk;
        _offsetX = 0;
        _dragTarget = null;
        InvalidateVisual();
    }

    /// <summary>Programmatic turn (keyboard / buttons): animates toward the adjacent page when one exists.</summary>
    public void AnimateToAdjacent(int direction)
    {
        if (Bounds.Width <= 0)
        {
            return;
        }

        var target = AdjacentProvider?.Invoke(direction);
        if (target is null)
        {
            EdgeTurnRequested?.Invoke(direction);
            return;
        }

        if (!AnimateTurns)
        {
            LandOn(target.Value);
            return;
        }

        _dragTarget = target;
        StartAnimation(_offsetX, direction > 0 ? -Bounds.Width : Bounds.Width, target);
    }

    /// <summary>Slide-in after an edge chapter switch: the content is already the new page; it glides in from the turn side.</summary>
    public void AnimateIn(int direction)
    {
        if (Bounds.Width <= 0 || !AnimateTurns)
        {
            return;
        }

        _offsetX = direction > 0 ? Bounds.Width : -Bounds.Width;
        // The "adjacent" during slide-in is nothing — only the current
        // page translates in from off-screen; StartAnimation with a
        // null landing just settles the offset.
        StartAnimation(_offsetX, 0, null);
        InvalidateVisual();
    }

    // ------------------------------------------------------------ render

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(_paperBrush, new Rect(Bounds.Size));
        if (_layout is null || _layout.Pages.Count == 0 || Bounds.Width <= 0)
        {
            return;
        }

        var settings = _layout.Fingerprint.Settings;
        var textWidth = _layout.Fingerprint.TextWidth;
        using (context.PushClip(new Rect(Bounds.Size)))
        {
            DrawPage(context, _layout, Math.Clamp(_pageIndex, 0, _layout.Pages.Count - 1), _offsetX, settings.MarginLeft, settings.MarginTop, textWidth);

            if (_offsetX != 0 && _dragTarget is { } target)
            {
                var adjacentX = _offsetX + (_offsetX < 0 ? Bounds.Width : -Bounds.Width);
                DrawPage(context, target.Layout, target.PageIndex, adjacentX,
                    target.Layout.Fingerprint.Settings.MarginLeft,
                    target.Layout.Fingerprint.Settings.MarginTop,
                    target.Layout.Fingerprint.TextWidth);
            }
        }
    }

    private void DrawPage(DrawingContext context, ChapterLayout layout, int pageIndex, double translateX, double marginLeft, double marginTop, double textWidth)
    {
        if (pageIndex < 0 || pageIndex >= layout.Pages.Count)
        {
            return;
        }

        using (context.PushTransform(Matrix.CreateTranslation(translateX, 0)))
        {
            foreach (var pageLine in layout.Pages[pageIndex].Lines)
            {
                var line = pageLine.Line;
                // Selection / transient highlight (B4): a draw-time
                // overlay UNDER the glyphs — for each line, the
                // selected span's rect, from the font metrics'
                // distances. The line table itself is never touched.
                DrawRangeHighlight(context, layout, line, marginLeft, marginTop + pageLine.Y, _selection);
                DrawRangeHighlight(context, layout, line, marginLeft, marginTop + pageLine.Y, _transientHighlight);
                if (line.IsImagePlaceholder)
                {
                    ReaderPlaceholderRenderer.Draw(context, line, marginLeft, marginTop + pageLine.Y, textWidth, _placeholderInk);
                }
                else if (line.Line is { } textLine)
                {
                    textLine.Draw(context, new Point(marginLeft, marginTop + pageLine.Y));
                }
            }
        }
    }

    private void DrawRangeHighlight(DrawingContext context, ChapterLayout layout, LineBox line, double marginLeft, double lineTop, ReaderSelectionRange? range)
    {
        if (range is null || range.ChapterIndex != layout.ChapterIndex || line.CharLength == 0)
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

    /// <summary>
    /// The START handle's anchor point on the shown page, in control
    /// coordinates: the bottom of the first selected line at the
    /// start caret. False when that caret is not on this page (a
    /// selection grown across an edge-flip can start a page back —
    /// each anchor is located independently). The host view draws
    /// the handle visual hanging off the anchor; this control
    /// hit-tests presses against it.
    /// </summary>
    public bool TryGetStartAnchor(out Point anchor)
    {
        anchor = default;
        if (!IsSelectingHere || _layout is null)
        {
            return false;
        }

        var settings = _layout.Fingerprint.Settings;
        var page = Math.Clamp(_pageIndex, 0, _layout.Pages.Count - 1);
        if (ReaderSelectionGeometry.LocateCaretOnPage(_layout, page, _selection!.StartOffset, endCaret: false) is not { } start)
        {
            return false;
        }

        anchor = new Point(settings.MarginLeft + start.X, settings.MarginTop + start.Top + start.Height);
        return true;
    }

    /// <summary>The END handle's anchor: the top of the last selected line at the end caret. See <see cref="TryGetStartAnchor"/>.</summary>
    public bool TryGetEndAnchor(out Point anchor)
    {
        anchor = default;
        if (!IsSelectingHere || _layout is null)
        {
            return false;
        }

        var settings = _layout.Fingerprint.Settings;
        var page = Math.Clamp(_pageIndex, 0, _layout.Pages.Count - 1);
        if (ReaderSelectionGeometry.LocateCaretOnPage(_layout, page, _selection!.EndOffset, endCaret: true) is not { } end)
        {
            return false;
        }

        anchor = new Point(settings.MarginLeft + end.X, settings.MarginTop + end.Top);
        return true;
    }

    // ------------------------------------------------------------ gestures

    private bool _swallowedPress;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Pointer.Type != PointerType.Touch)
        {
            return;
        }

        var point = e.GetPosition(this);

        // Selection mode owns the surface (B4): page turns yield.
        // A press on a handle starts a handle drag; a press anywhere
        // else ends selection mode and is swallowed — it must not
        // fall through and turn the page it dismissed.
        if (IsSelectingHere)
        {
            _pressed = true;
            _dragging = false;
            _pressPoint = point;
            _dragHandle = HitTestHandle(point);
            _swallowedPress = _dragHandle is null;
            if (_swallowedPress)
            {
                SelectionDismissed?.Invoke();
            }

            e.Pointer.Capture(this);
            e.Handled = true;
            return;
        }

        // Grabbing mid-animation settles it instantly (the spike's rule).
        if (_animationTimer is not null)
        {
            FinishAnimation(jumpToEnd: true);
        }

        _pressed = true;
        _dragging = false;
        _longPressFired = false;
        _pressPoint = point;
        _dragTarget = null;
        _prevMoveX = _lastMoveX = _pressPoint.X;
        _prevMoveTime = _lastMoveTime = DateTimeOffset.UtcNow;
        _longPress.Press(point);
        _longPressTimer.Stop();
        _longPressTimer.Start();
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private ReaderSelectionHandle? HitTestHandle(Point point)
    {
        // The handle visuals hang off the anchors: the start handle's
        // grab zone centres below its line's bottom, the end
        // handle's above its line's top (see the host's overlay).
        // Either anchor may be off-page (a cross-page selection);
        // the one that IS here can still be grabbed.
        var startDistance = TryGetStartAnchor(out var startAnchor)
            ? Distance(point, new Point(startAnchor.X, startAnchor.Y + 24))
            : double.MaxValue;
        var endDistance = TryGetEndAnchor(out var endAnchor)
            ? Distance(point, new Point(endAnchor.X, endAnchor.Y - 24))
            : double.MaxValue;
        if (startDistance > HandleHitRadius && endDistance > HandleHitRadius)
        {
            return null;
        }

        return startDistance <= endDistance ? ReaderSelectionHandle.Start : ReaderSelectionHandle.End;
    }

    private static double Distance(Point a, Point b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer.Stop();
        if (!_pressed || _dragging || _layout is null || Bounds.Width <= 0)
        {
            return;
        }

        // The candidate is the tick's authority (B4 fix round 2):
        // a press that travelled — net or by accumulated path — or
        // that started a turn drag has already been killed and
        // must not select, however long the finger has now rested.
        if (!_longPress.TryFire())
        {
            return;
        }

        _longPressFired = true;
        var settings = _layout.Fingerprint.Settings;
        var page = Math.Clamp(_pageIndex, 0, _layout.Pages.Count - 1);
        var caret = ReaderSelectionGeometry.CaretFromPagePoint(
            _layout, page, _pressPoint.X - settings.MarginLeft, _pressPoint.Y - settings.MarginTop);
        SelectionRequested?.Invoke(_layout.ChapterIndex, caret);

        // The session answered synchronously (StateChanged → host
        // Refresh → the Selection property): the still-held press
        // becomes a drag of the handle nearer the press caret, so
        // sliding the finger right away extends the fresh unit.
        if (IsSelectingHere && _selection is { } selection)
        {
            _dragHandle = Math.Abs(caret - selection.StartOffset) <= Math.Abs(caret - selection.EndOffset)
                ? ReaderSelectionHandle.Start
                : ReaderSelectionHandle.End;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_pressed || Bounds.Width <= 0)
        {
            return;
        }

        var position = e.GetPosition(this);

        if (_dragHandle is not null)
        {
            HandleSelectionDrag(position);
            e.Handled = true;
            return;
        }

        if (_swallowedPress)
        {
            e.Handled = true;
            return;
        }

        // Feed the long-press candidate (B4 fix round 2): travel
        // kills it — by net displacement, or by accumulated path,
        // which is what catches small back-and-forth rubbing whose
        // net displacement never leaves the old 10 DIP radius.
        if (_longPress.IsPending && !_longPress.ObserveMove(position))
        {
            _longPressTimer.Stop();
        }

        _prevMoveX = _lastMoveX;
        _prevMoveTime = _lastMoveTime;
        _lastMoveX = position.X;
        _lastMoveTime = DateTimeOffset.UtcNow;

        var dx = position.X - _pressPoint.X;
        var dy = position.Y - _pressPoint.Y;
        if (!_dragging && (Math.Abs(dx) > 8 || dx * dx + dy * dy > 100))
        {
            // Real travel kills the pending long-press: this is a
            // turn drag (or a scroll of the finger), not a hold.
            // The candidate is cancelled outright, not merely the
            // timer stopped: a pause later in this same press must
            // not find the candidacy alive again.
            _longPressTimer.Stop();
            _longPress.Cancel();
            _dragging = Math.Abs(dx) > 8;
            if (!_dragging)
            {
                return;
            }
        }

        if (!_dragging)
        {
            return;
        }

        var direction = dx < 0 ? 1 : -1;
        _dragTarget = AdjacentProvider?.Invoke(direction);
        _offsetX = _dragTarget is null
            ? dx * ReaderTurnGesture.NoTargetDamping
            : Math.Clamp(dx, -Bounds.Width, Bounds.Width);
        InvalidateVisual();
        e.Handled = true;
    }

    /// <summary>One move of a selection-handle drag: the caret follows the finger, the pure drag rule moves the span (swapping handle roles at a crossing).</summary>
    private void HandleSelectionDrag(Point position)
    {
        if (_layout is null || _selection is not { } selection || _dragHandle is not { } handle)
        {
            return;
        }

        var settings = _layout.Fingerprint.Settings;
        var page = Math.Clamp(_pageIndex, 0, _layout.Pages.Count - 1);
        var caret = ReaderSelectionGeometry.CaretFromPagePoint(
            _layout, page, position.X - settings.MarginLeft, position.Y - settings.MarginTop);
        var (range, newHandle) = ReaderSelectionDragMath.ApplyDrag(selection, handle, caret);
        _dragHandle = newHandle;
        if (!range.Equals(selection))
        {
            SelectionChanged?.Invoke(range);
        }

        UpdateEdgeFlip(position);
    }

    /// <summary>
    /// Dwelling in the page-edge band with a handle held schedules
    /// a page flip (same chapter only — a selection never crosses a
    /// chapter); leaving the band or losing the target cancels it.
    /// </summary>
    private void UpdateEdgeFlip(Point position)
    {
        var direction = position.X < EdgeFlipBand ? -1 : position.X > Bounds.Width - EdgeFlipBand ? 1 : 0;
        var target = direction != 0 ? AdjacentProvider?.Invoke(direction) : null;
        if (target is null || _selection is not { } selection || target.Value.Layout.ChapterIndex != selection.ChapterIndex)
        {
            StopEdgeFlipTimer();
            return;
        }

        if (_edgeFlipTimer is not null && _edgeFlipDirection == direction)
        {
            return;
        }

        StopEdgeFlipTimer();
        _edgeFlipDirection = direction;
        _edgeFlipTimer = new DispatcherTimer { Interval = EdgeFlipDwell };
        _edgeFlipTimer.Tick += OnEdgeFlipTick;
        _edgeFlipTimer.Start();
    }

    private void OnEdgeFlipTick(object? sender, EventArgs e)
    {
        StopEdgeFlipTimer();
        if (_dragHandle is not { } handle || _selection is not { } selection)
        {
            return;
        }

        var target = AdjacentProvider?.Invoke(_edgeFlipDirection);
        if (target is null || target.Value.Layout.ChapterIndex != selection.ChapterIndex)
        {
            return;
        }

        // Land like a turn, but through the selection event: the
        // session adopts the page WITHOUT dropping the selection,
        // and the drag's active caret jumps to the flipped page's
        // near edge so the span covers everything in between.
        _layout = target.Value.Layout;
        _pageIndex = target.Value.PageIndex;
        _offsetX = 0;
        _dragTarget = null;
        InvalidateVisual();
        SelectionFlipCommitted?.Invoke(target.Value.Layout, target.Value.PageIndex);

        var landed = target.Value.Layout.Pages[target.Value.PageIndex];
        var caret = _edgeFlipDirection > 0 ? landed.StartOffset : landed.EndOffset;
        var (range, newHandle) = ReaderSelectionDragMath.ApplyDrag(selection, handle, caret);
        _dragHandle = newHandle;
        if (!range.Equals(selection))
        {
            SelectionChanged?.Invoke(range);
        }
    }

    private void StopEdgeFlipTimer()
    {
        if (_edgeFlipTimer is not null)
        {
            _edgeFlipTimer.Tick -= OnEdgeFlipTick;
            _edgeFlipTimer.Stop();
            _edgeFlipTimer = null;
        }
    }

    /// <summary>Horizontal release velocity (DIP/second) from the last two move samples; 0 without a usable pair.</summary>
    private double ReleaseVelocityX()
    {
        var dt = (_lastMoveTime - _prevMoveTime).TotalSeconds;
        return dt > 0.001 ? (_lastMoveX - _prevMoveX) / dt : 0;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed)
        {
            return;
        }

        _longPressTimer.Stop();
        _longPress.Cancel();
        _pressed = false;
        e.Pointer.Capture(null);

        // Selection paths (B4): a swallowed dismiss press and a
        // handle drag both end here quietly — no tap classification,
        // no turn. A press that BECAME a selection via the long-press
        // likewise does nothing on release; selection mode persists
        // until a later press dismisses it or an action consumes it.
        if (_swallowedPress)
        {
            _swallowedPress = false;
            e.Handled = true;
            return;
        }

        if (_dragHandle is not null)
        {
            _dragHandle = null;
            StopEdgeFlipTimer();
            e.Handled = true;
            return;
        }

        if (_longPressFired)
        {
            _longPressFired = false;
            e.Handled = true;
            return;
        }

        var point = e.GetPosition(this);
        if (_dragging)
        {
            _dragging = false;
            var dx = point.X - _pressPoint.X;
            var direction = dx < 0 ? 1 : -1;
            if (_dragTarget is { } target
                && ReaderTurnGesture.ShouldCommit(dx, Bounds.Width, ReleaseVelocityX()))
            {
                if (AnimateTurns)
                {
                    StartAnimation(_offsetX, direction > 0 ? -Bounds.Width : Bounds.Width, target);
                }
                else
                {
                    LandOn(target);
                }
            }
            else
            {
                StartAnimation(_offsetX, 0, null);
            }
        }
        else
        {
            var width = Math.Max(1, Bounds.Width);
            if (point.X < width / 3)
            {
                RequestTurn(-1);
            }
            else if (point.X > width * 2 / 3)
            {
                RequestTurn(1);
            }
            else
            {
                CenterTapped?.Invoke();
            }
        }

        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _longPressTimer.Stop();
        _longPress.Cancel();
        StopEdgeFlipTimer();
        _dragHandle = null;
        _swallowedPress = false;
        if (_pressed)
        {
            _pressed = false;
            _dragging = false;
            StartAnimation(_offsetX, 0, null);
        }
    }

    private void RequestTurn(int direction)
    {
        var target = AdjacentProvider?.Invoke(direction);
        if (target is null)
        {
            EdgeTurnRequested?.Invoke(direction);
            return;
        }

        if (AnimateTurns && Bounds.Width > 0)
        {
            _dragTarget = target;
            StartAnimation(0, direction > 0 ? -Bounds.Width : Bounds.Width, target);
        }
        else
        {
            LandOn(target.Value);
        }
    }

    private void LandOn((ChapterLayout Layout, int PageIndex) target)
    {
        _layout = target.Layout;
        _pageIndex = target.PageIndex;
        _offsetX = 0;
        _dragTarget = null;
        InvalidateVisual();
        TurnCommitted?.Invoke(target.Layout, target.PageIndex);
    }

    // ------------------------------------------------------------ animation

    private void StartAnimation(double from, double to, (ChapterLayout Layout, int PageIndex)? landing)
    {
        StopAnimation();
        _animFrom = from;
        _animTo = to;
        _animLanding = landing;
        _animStart = DateTimeOffset.UtcNow;
        // B3 polish: the settle takes as long as the distance it
        // still has to travel (ReaderTurnGesture.DurationMs) — a
        // full-width turn from rest keeps the familiar 220 ms, a
        // release near the far edge lands almost immediately.
        _animDuration = TimeSpan.FromMilliseconds(ReaderTurnGesture.DurationMs(from, to, Bounds.Width));
        _animationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _animationTimer.Tick += OnAnimationTick;
        _animationTimer.Start();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        var t = (DateTimeOffset.UtcNow - _animStart) / _animDuration;
        if (t >= 1)
        {
            FinishAnimation(jumpToEnd: true);
            return;
        }

        _offsetX = _animFrom + (_animTo - _animFrom) * ReaderTurnGesture.EaseOutCubic(t);
        InvalidateVisual();
    }

    private void FinishAnimation(bool jumpToEnd)
    {
        StopAnimation();
        _offsetX = _animTo;
        if (_animLanding is { } landing)
        {
            _animLanding = null;
            LandOn(landing);
        }
        else
        {
            _offsetX = 0;
            _dragTarget = null;
            InvalidateVisual();
        }
    }

    private void StopAnimation()
    {
        if (_animationTimer is not null)
        {
            _animationTimer.Tick -= OnAnimationTick;
            _animationTimer.Stop();
            _animationTimer = null;
        }
    }
}
