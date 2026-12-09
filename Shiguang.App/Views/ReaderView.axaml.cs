using Avalonia;
using Avalonia.Controls;
using FuX.Core.Aot.Localization;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shiguang.App.Diagnostics;
using Shiguang.App.Localization;
using Shiguang.App.Reader;
using Shiguang.App.Services;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader.Layout;

namespace Shiguang.App.Views;

/// <summary>
/// The reading page host (design §4–§7): owns the frame pump for
/// incremental pagination, the resize debounce, the scroll plumbing
/// and every managed overlay (menu bars, settings sheet, bookmarks
/// drawer, catalogue page — no native surfaces anywhere). All facts
/// live in <see cref="ViewModels.ReaderSessionViewModel"/>; this view
/// only projects them.
/// </summary>
public partial class ReaderView : UserControl
{
    private static readonly TimeSpan ResizeDebounce = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan ScrollIdleDelay = ReaderProgressTracker.ScrollIdleThreshold;

    private ViewModels.ReaderSessionViewModel? _vm;
    private readonly DispatcherTimer _pumpTimer;
    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _scrollIdleTimer;
    private readonly DispatcherTimer _autoPlayTimer;
    private DateTimeOffset _autoPlayLastTick;
    private readonly Dictionary<Control, DispatcherTimer> _panelAnimations = [];

    private ChapterLayout? _shownLayout;
    private int _shownPage = -1;
    private ReaderScrollPresentation? _shownPresentation;
    private readonly List<ReaderScrollContent> _streamContents = [];
    private long _shownScrollRevision = -1;
    private bool _scrollReanchorPending;
    private readonly ReaderFrameClock _autoScrollClock = new();
    private bool _autoScrollFrameLoop;
    private Point? _scrollPressPoint;
    private DateTimeOffset _scrollPressTime;
    private bool _hasAttachedBefore;
    private bool _wasOpen;
    private bool _menuShown;
    private bool _settingsShown;
    private bool _bookmarksShown;
    private bool _catalogueShown;
    private bool _seeking;
    private bool _refreshingSettings;
    private IReadOnlyList<ReaderBookmarkRecord>? _shownBookmarks;

    // ---- selection & excerpts (B4) ----
    private bool _excerptsShown;
    private IReadOnlyList<ReaderExcerptRecord>? _shownExcerpts;
    private readonly HashSet<Guid> _excerptDeleteArmed = [];
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _highlightTimer;
    private ReaderSelectionRange? _shownHighlight;
    private readonly DispatcherTimer _scrollLongPressTimer;
    private readonly ReaderLongPressCandidate _scrollLongPress = new();
    private IPointer? _selPointer;
    private ReaderSelectionHandle? _scrollDragHandle;
    private Point _scrollDragPoint;
    private readonly DispatcherTimer _scrollEdgeTimer;
    private readonly ReaderSelectionDragGate _selectionDragGate = new();

    // Settings panel controls (built once, states refreshed).
    private Slider _brightnessSlider = null!;
    private ToggleSwitch _followSwitch = null!;
    private TextBlock _fontValue = null!;
    private SegmentedControl _lineSeg = null!;
    private SegmentedControl _paragraphSeg = null!;
    private SegmentedControl _marginSeg = null!;
    private SegmentedControl _pageModeSeg = null!;
    private SegmentedControl _autoPlaySeg = null!;
    private ToggleSwitch _autoPlaySwitch = null!;
    private readonly List<(string ThemeId, Border Ring)> _themeSwatches = [];
    private readonly List<(string ThemeId, TextBlock Name)> _themeNames = [];
    private readonly List<TextBlock> _chapterEndLabels = [];
    private TextBlock _brightnessLabel = null!;
    private TextBlock _followLabel = null!;
    private TextBlock _fontLabel = null!;
    private TextBlock _lineLabel = null!;
    private TextBlock _paragraphLabel = null!;
    private TextBlock _marginLabel = null!;
    private TextBlock _themeLabel = null!;
    private TextBlock _pageLabel = null!;
    private TextBlock _autoLabel = null!;

    private static string L(string key) => LocalizationService.Instance.GetString(key);

    private static string F(string key, params object?[] args) =>
        LocalizationService.Instance.GetFormatString(key, args);

    public ReaderView()
    {
        InitializeComponent();
        ApplyMenuTokens();
        BuildSettingsPanel();
        WireEvents();

        _pumpTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _pumpTimer.Tick += (_, _) =>
        {
            if (_vm is { NeedsPaginationPump: true })
            {
                _vm.PumpPagination();
            }
        };
        _resizeTimer = new DispatcherTimer { Interval = ResizeDebounce };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (_vm is { IsBookOpen: true })
            {
                _vm.SetViewport(Bounds.Width, Bounds.Height);
            }
        };
        _scrollIdleTimer = new DispatcherTimer { Interval = ScrollIdleDelay };
        _scrollIdleTimer.Tick += (_, _) =>
        {
            _scrollIdleTimer.Stop();
            _vm?.NotifyScrollIdle();
        };
        // Auto-play clock (B3): the 50 ms timer drives the PAGED
        // modes only (dwells simply accumulate there; a turn is a
        // discrete event, so timer jitter is invisible). Scroll mode
        // is driven by the frame loop (StartAutoScrollFrameLoop):
        // the timer's 20 Hz staircase — velocity × ~50 ms applied as
        // one step, step sizes wandering with the low-priority
        // timer's real intervals — was the visible judder the B3 fix
        // batch removes. Elapsed time is measured, not assumed, and
        // capped per tick so a UI stall never turns into a lurch.
        _autoPlayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _autoPlayTimer.Tick += OnAutoPlayTick;

        // B4 timers: the scroll surface's long-press (the paged
        // control runs its own), the toast's auto-hide, the excerpt
        // jump-back highlight's fade, and the scroll handle-drag's
        // edge auto-scroll.
        _scrollLongPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _scrollLongPressTimer.Tick += OnScrollLongPressTick;
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ReaderToast.IsVisible = false;
        };
        _highlightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _highlightTimer.Tick += (_, _) =>
        {
            _highlightTimer.Stop();
            _shownHighlight = null;
            _vm?.ClearTransientHighlight();
        };
        _scrollEdgeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _scrollEdgeTimer.Tick += OnScrollEdgeTick;
    }

    private void OnVmToastRequested(string message)
    {
        ReaderToastText.Text = message;
        ReaderToast.IsVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void OnAutoPlayTick(object? sender, EventArgs e)
    {
        var vm = _vm;
        if (vm is null || !vm.IsAutoPlayRunning)
        {
            _autoPlayTimer.Stop();
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var elapsed = now - _autoPlayLastTick;
        _autoPlayLastTick = now;
        if (elapsed > TimeSpan.FromMilliseconds(250))
        {
            elapsed = TimeSpan.FromMilliseconds(250);
        }

        var action = vm.AutoPlayTick(elapsed);
        switch (action.Kind)
        {
            case ReaderAutoPlayActionKind.TurnPage:
                PageControl.AnimateToAdjacent(1);
                break;
            case ReaderAutoPlayActionKind.NextChapter:
                _ = AdvanceChapterAnimatedAsync();
                break;
            case ReaderAutoPlayActionKind.ScrollBy:
                ApplyAutoScroll(vm, action.ScrollDeltaY);
                break;
        }
    }

    /// <summary>
    /// Starts the vsync-aligned auto-scroll drive (B3 fix batch):
    /// RequestAnimationFrame callbacks feed REAL frame intervals
    /// through ReaderFrameClock into the same pure velocity rule the
    /// timer used, so the offset advances linearly with time — one
    /// frame's worth per frame, fractional remainders accumulating
    /// in the double offset itself — instead of the timer's 20 Hz
    /// staircase of full 50 ms steps. The loop re-registers itself
    /// per frame and dies the moment auto-play stops, the mode
    /// leaves scroll, or the view detaches.
    /// </summary>
    private void StartAutoScrollFrameLoop()
    {
        if (_autoScrollFrameLoop)
        {
            return;
        }

        _autoScrollFrameLoop = true;
        _autoScrollClock.Reset();
        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(OnAutoScrollFrame);
        }
        else
        {
            // Not attached yet; the next Refresh after attach retries.
            _autoScrollFrameLoop = false;
        }
    }

    private void OnAutoScrollFrame(TimeSpan stamp)
    {
        if (!_autoScrollFrameLoop)
        {
            return;
        }

        var vm = _vm;
        if (vm is null || !vm.IsAutoPlayRunning || vm.PageMode != ReaderPageMode.Scroll)
        {
            _autoScrollFrameLoop = false;
            return;
        }

        var elapsed = _autoScrollClock.Advance(stamp);
        if (elapsed > TimeSpan.Zero)
        {
            var action = vm.AutoPlayTick(elapsed);
            if (action.Kind == ReaderAutoPlayActionKind.ScrollBy)
            {
                ApplyAutoScroll(vm, action.ScrollDeltaY);
            }
        }

        if (_autoScrollFrameLoop && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(OnAutoScrollFrame);
        }
        else
        {
            _autoScrollFrameLoop = false;
        }
    }

    /// <summary>
    /// One auto-scroll step: the offset moves programmatically (the
    /// ScrollChanged plumbing treats it as a position sample, which
    /// is correct — the anchor follows the visible chapter across
    /// the seam and progress keeps tracking). The stream is seamless
    /// (B3 fix batch): there is no chapter-end stop to cross — the
    /// next chapter is already stacked below. Reaching the bottom
    /// of the presented stream ends the book only when the stream
    /// already reaches the final chapter; otherwise the next
    /// chapter is still paginating and the reader waits at the
    /// bottom while the extent grows underneath, then flows on.
    /// </summary>
    private void ApplyAutoScroll(ViewModels.ReaderSessionViewModel vm, double deltaY)
    {
        var maxY = Math.Max(0, ChapterScroller.Extent.Height - ChapterScroller.Viewport.Height);
        var y = Math.Clamp(ChapterScroller.Offset.Y + deltaY, 0, maxY);
        ChapterScroller.Offset = new Vector(0, y);
        if (y >= maxY - 0.5 && vm.ScrollStreamEndsAtBookEnd)
        {
            vm.StopAutoPlay();
        }
    }

    /// <summary>The edge-tap / auto-play chapter advance: switch chapter, then glide the new page in.</summary>
    private async Task AdvanceChapterAnimatedAsync()
    {
        var vm = _vm;
        if (vm is null)
        {
            return;
        }

        await vm.GoToChapterAsync(vm.CurrentChapterIndex + 1);
        PageControl.AnimateIn(1);
    }

    /// <summary>Raised when the session ends; shells close the overlay / window.</summary>
    public event Action? Closed;

    private ViewModels.ReaderSessionViewModel? Vm => _vm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.StateChanged -= OnVmStateChanged;
            _vm.SessionClosed -= OnVmSessionClosed;
            _vm.ToastRequested -= OnVmToastRequested;
        }

        _vm = DataContext as ViewModels.ReaderSessionViewModel;
        if (_vm is not null)
        {
            _vm.StateChanged += OnVmStateChanged;
            _vm.SessionClosed += OnVmSessionClosed;
            _vm.ToastRequested += OnVmToastRequested;
            PageControl.AdjacentProvider = _vm.GetAdjacentPage;
            Refresh();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _pumpTimer.Start();
        if (_vm is { IsBookOpen: true } && Bounds is { Width: > 0, Height: > 0 })
        {
            if (!_hasAttachedBefore)
            {
                _vm.SetViewport(Bounds.Width, Bounds.Height);
            }
            else
            {
                // Re-attach (the app returning to the foreground —
                // B2 fix batch, defect 4): the size at this instant
                // may still be settling (system bars / insets coming
                // back after immersive mode). Applying it immediately
                // and then applying the settled size moments later
                // invalidates ALL layouts twice (every fingerprint
                // change discards every session), so the return path
                // goes through the same 150 ms debounce as any other
                // resize burst and paginates once, on the settled
                // size — and when the size never changed at all, the
                // VM's fingerprint equality makes it a no-op and the
                // in-flight layouts survive the round trip.
                _resizeTimer.Stop();
                _resizeTimer.Start();
            }
        }

        _hasAttachedBefore = true;
        LanguageHandler.OnLanguageEvent += OnUiLanguageChanged;
        ApplyReaderChrome();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        LanguageHandler.OnLanguageEvent -= OnUiLanguageChanged;
        _pumpTimer.Stop();
        _autoPlayTimer.Stop();
        _autoScrollFrameLoop = false;
        _scrollLongPressTimer.Stop();
        _scrollLongPress.Cancel();
        EndScrollSelectionDrag();
        _toastTimer.Stop();
        _highlightTimer.Stop();
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_vm is { IsBookOpen: true })
        {
            _resizeTimer.Stop();
            _resizeTimer.Start();
        }
    }

    /// <summary>Scroll-mode side-zone tap: one viewport of travel, the keyboard rule's step.</summary>
    private void ScrollByViewport(int direction)
    {
        var step = Math.Max(120, ChapterScroller.Viewport.Height * 0.9) * direction;
        var maxY = Math.Max(0, ChapterScroller.Extent.Height - ChapterScroller.Viewport.Height);
        var y = Math.Clamp(ChapterScroller.Offset.Y + step, 0, maxY);
        ChapterScroller.Offset = new Vector(0, y);
    }

    private void OnVmSessionClosed() => Closed?.Invoke();

    private void OnVmStateChanged() => Refresh();

    // ------------------------------------------------------------ refresh

    private void Refresh()
    {
        var vm = _vm;
        if (vm is null)
        {
            return;
        }

        var tokens = vm.Tokens;
        PaperBackground.Background = tokens.Paper;
        LoadingText.Foreground = tokens.InkSecondary;
        LoadingText.IsVisible = vm.IsBookOpen && !vm.IsCurrentPositionReady;
        StatusText.Foreground = tokens.InkSecondary;
        StatusText.Text = vm.StatusMessage ?? string.Empty;
        StatusText.IsVisible = !string.IsNullOrEmpty(vm.StatusMessage);

        var scrollMode = vm.PageMode == ReaderPageMode.Scroll;
        PageControl.IsVisible = !scrollMode;
        ChapterScroller.IsVisible = scrollMode;
        PageControl.AnimateTurns = vm.PageMode != ReaderPageMode.None;

        if (!scrollMode)
        {
            if (!PageControl.IsInteracting)
            {
                var layout = vm.CurrentLayout;
                var page = vm.CurrentPageIndex;
                if (!ReferenceEquals(layout, _shownLayout) || page != _shownPage)
                {
                    PageControl.ShowPage(layout, page, tokens.Paper, tokens.PlaceholderInk);
                    _shownLayout = layout;
                    _shownPage = page;
                }
            }
        }
        else
        {
            RefreshScrollStream(vm);
        }

        // Auto-play drive follows the VM's run state and the mode:
        // the 50 ms timer for the paged modes, the frame loop for
        // scroll mode (see StartAutoScrollFrameLoop for why the
        // timer's staircase cannot drive smooth scrolling).
        var scrollAutoPlay = vm.IsAutoPlayRunning && scrollMode;
        if (vm.IsAutoPlayRunning && !scrollAutoPlay && !_autoPlayTimer.IsEnabled)
        {
            _autoPlayLastTick = DateTimeOffset.UtcNow;
            _autoPlayTimer.Start();
        }
        else if ((!vm.IsAutoPlayRunning || scrollAutoPlay) && _autoPlayTimer.IsEnabled)
        {
            _autoPlayTimer.Stop();
        }

        if (scrollAutoPlay)
        {
            StartAutoScrollFrameLoop();
        }
        else
        {
            _autoScrollFrameLoop = false;
        }

        // Selection state (B4) is pushed into both surfaces; each
        // renders only the span belonging to its own chapter.
        PageControl.Selection = vm.Selection;
        PageControl.TransientHighlight = vm.TransientHighlight;
        PageControl.SelectionBrush = tokens.Selection;
        foreach (var content in _streamContents)
        {
            content.Selection = vm.Selection;
            content.TransientHighlight = vm.TransientHighlight;
            content.SelectionBrush = tokens.Selection;
        }

        // The jump-back highlight's fade clock starts when a NEW
        // highlight appears (B4).
        if (vm.TransientHighlight is { } highlight && !ReferenceEquals(highlight, _shownHighlight))
        {
            _shownHighlight = highlight;
            _highlightTimer.Stop();
            _highlightTimer.Start();
        }
        else if (vm.TransientHighlight is null && _shownHighlight is not null)
        {
            _shownHighlight = null;
            _highlightTimer.Stop();
        }

        RefreshMenu(vm);
        RefreshSettings(vm);
        RefreshBookmarks(vm);
        RefreshExcerpts(vm);
        RefreshCatalogue(vm);
        RefreshSelectionOverlay();

        if (vm.IsBookOpen && !_wasOpen)
        {
            Focus();
        }

        _wasOpen = vm.IsBookOpen;
    }

    // ------------------------------------------------------------ scroll stream

    /// <summary>
    /// Projects the VM's seamless stream into the panel (B3 fix
    /// batch). Three cases, three offset treatments — the whole
    /// point is that only ONE of them may ever move the reader's eye:
    ///
    ///   • Explicit reposition (the VM's ScrollPositionRevision
    ///     moved — open, jump, mode switch, invalidation): re-anchor
    ///     absolutely to the anchor line, once the position is
    ///     readable. This is the settings-change restore of B2 fix
    ///     round 2 defect 4, generalized: while the new layout is
    ///     still growing the anchor waits, the completion Refresh
    ///     lands it.
    ///   • Window slide at an UNCHANGED revision (scroll adoption
    ///     re-centred the ±1 window: a chapter dropped above or was
    ///     inserted above): rebuild the children and shift the
    ///     offset by exactly the moved chapter's block-start delta
    ///     (ReaderScrollStream.ShiftBetween) — the visible lines'
    ///     viewport positions are unchanged by construction.
    ///   • Same segments: nothing structural. The current chapter's
    ///     child re-takes its (possibly growing) layout so its
    ///     measure follows the extent; offsets are never touched.
    ///
    /// Offset changes alone never reach this method's rebuild path:
    /// ScrollChanged only re-culls the children's windows
    /// (UpdateStreamWindows) — presentation is translation, not
    /// relayout.
    /// </summary>
    private void RefreshScrollStream(ViewModels.ReaderSessionViewModel vm)
    {
        var presentation = vm.BuildScrollPresentation();
        if (presentation is null)
        {
            if (_shownPresentation is not null)
            {
                ScrollStreamPanel.Children.Clear();
                _streamContents.Clear();
                _shownPresentation = null;
            }

            return;
        }

        var revisionChanged = vm.ScrollPositionRevision != _shownScrollRevision;
        if (!SegmentsEqual(_shownPresentation, presentation))
        {
            double? shift = null;
            if (!revisionChanged
                && _shownPresentation is { } old
                && old.Stream.Contains(vm.CurrentChapterIndex)
                && presentation.Stream.Contains(vm.CurrentChapterIndex))
            {
                shift = ReaderScrollStream.ShiftBetween(old.Stream, presentation.Stream, vm.CurrentChapterIndex);
            }

            RebuildStreamChildren(presentation, vm.Tokens);
            _shownPresentation = presentation;
            if (shift is { } delta && Math.Abs(delta) > 0.01)
            {
                var target = Math.Max(0, ChapterScroller.Offset.Y + delta);
                Dispatcher.UIThread.Post(
                    () => ChapterScroller.Offset = new Vector(0, target),
                    DispatcherPriority.Loaded);
            }
        }
        else
        {
            _shownPresentation = presentation;
            // Same segment set: only the current chapter can be in
            // motion (its session growing/completing in place — the
            // layout object is the same one the session grew, so
            // nothing reference-wise changes). Re-assigning it makes
            // the child re-measure against the live line table.
            foreach (var (chapterIndex, layout) in presentation.Chapters)
            {
                if (chapterIndex == vm.CurrentChapterIndex
                    && ChildForChapter(presentation, chapterIndex) is { } child)
                {
                    child.Layout = layout;
                }
            }
        }

        if (revisionChanged)
        {
            _shownScrollRevision = vm.ScrollPositionRevision;
            _scrollReanchorPending = true;
        }

        if (_scrollReanchorPending && vm.IsCurrentPositionReady)
        {
            _scrollReanchorPending = false;
            var anchorY = vm.GetScrollOffsetForAnchor();
            Dispatcher.UIThread.Post(
                () => ChapterScroller.Offset = new Vector(0, anchorY),
                DispatcherPriority.Loaded);
        }

        UpdateStreamWindows();
    }

    private static bool SegmentsEqual(ReaderScrollPresentation? shown, ReaderScrollPresentation next)
    {
        if (shown is null || shown.Chapters.Count != next.Chapters.Count)
        {
            return false;
        }

        for (var i = 0; i < shown.Chapters.Count; i++)
        {
            if (shown.Chapters[i].ChapterIndex != next.Chapters[i].ChapterIndex
                || !ReferenceEquals(shown.Chapters[i].Layout, next.Chapters[i].Layout))
            {
                return false;
            }
        }

        return true;
    }

    private ReaderScrollContent? ChildForChapter(ReaderScrollPresentation presentation, int chapterIndex)
    {
        for (var i = 0; i < presentation.Chapters.Count; i++)
        {
            if (presentation.Chapters[i].ChapterIndex == chapterIndex)
            {
                return _streamContents[i];
            }
        }

        return null;
    }

    private void RebuildStreamChildren(ReaderScrollPresentation presentation, ReaderThemeTokens tokens)
    {
        ScrollStreamPanel.Children.Clear();
        _streamContents.Clear();
        _chapterEndLabels.Clear();
        for (var i = 0; i < presentation.Chapters.Count; i++)
        {
            if (i > 0)
            {
                // The inline chapter separator: a quiet centred
                // line of text between two chapters — presentation
                // only, its height lives in ReaderScrollStream's
                // account, never in a line table.
                var endLabel = new TextBlock
                {
                    Text = L("Reader.ChapterEnd"),
                    FontSize = 12.5,
                    Foreground = tokens.InkSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                _chapterEndLabels.Add(endLabel);
                ScrollStreamPanel.Children.Add(new Border
                {
                    Height = ReaderScrollStream.SeparatorHeight,
                    Child = endLabel,
                });
            }

            var content = new ReaderScrollContent
            {
                Layout = presentation.Chapters[i].Layout,
                PlaceholderInk = tokens.PlaceholderInk,
                Selection = _vm?.Selection,
                TransientHighlight = _vm?.TransientHighlight,
                SelectionBrush = tokens.Selection,
            };
            ScrollStreamPanel.Children.Add(content);
            _streamContents.Add(content);
        }
    }

    /// <summary>Re-culls every presented chapter's draw window to the current offset. Translation only — no child is rebuilt, measured or re-laid-out here.</summary>
    private void UpdateStreamWindows()
    {
        if (_shownPresentation is not { } presentation)
        {
            return;
        }

        var offsetY = ChapterScroller.Offset.Y;
        var viewportHeight = ChapterScroller.Viewport.Height;
        for (var i = 0; i < presentation.Chapters.Count; i++)
        {
            var chapterIndex = presentation.Chapters[i].ChapterIndex;
            _streamContents[i].SetViewportWindow(
                offsetY - presentation.Stream.BlockStart(chapterIndex),
                viewportHeight);
        }
    }

    private void RefreshMenu(ViewModels.ReaderSessionViewModel vm)
    {
        if (vm.IsMenuVisible != _menuShown)
        {
            _menuShown = vm.IsMenuVisible;
            AnimateBar(TopBar, _menuShown ? 0 : -52, _menuShown, 200);
            AnimateBar(BottomBar, _menuShown ? 0 : 120, _menuShown, 200);
        }

        if (!_menuShown)
        {
            return;
        }

        TopBookTitle.Text = vm.BookTitle;
        TopChapterTitle.Text = vm.CurrentChapterTitle;
        if (!_seeking)
        {
            ProgressSlider.Value = vm.BookProgress;
        }

        PrevChapterButton.IsEnabled = vm.HasAdjacentChapter(-1);
        NextChapterButton2.IsEnabled = vm.HasAdjacentChapter(1);
    }

    private void RefreshSettings(ViewModels.ReaderSessionViewModel vm)
    {
        if (vm.IsSettingsOpen != _settingsShown)
        {
            _settingsShown = vm.IsSettingsOpen;
            SettingsScrim.IsVisible = _settingsShown;
            AnimateSheet(SettingsPanel, _settingsShown);
            if (_settingsShown)
            {
                RefreshSettingsPanel();
            }
        }
        else if (_settingsShown)
        {
            RefreshSettingsPanel();
        }
    }

    private void RefreshSettingsPanel()
    {
        var vm = _vm;
        if (vm is null)
        {
            return;
        }

        _refreshingSettings = true;
        _brightnessSlider.Value = vm.BrightnessValue;
        _brightnessSlider.IsEnabled = vm.IsBrightnessSliderEnabled;
        _brightnessSlider.Opacity = vm.BrightnessSliderOpacity;
        _followSwitch.IsChecked = vm.BrightnessFollowSystem;
        _followSwitch.IsEnabled = vm.SupportsWindowBrightness;
        _fontValue.Text = $"{vm.DisplaySettings.FontSize:0}";
        _lineSeg.SetSelected((int)vm.DisplaySettings.LineSpacingTier);
        _paragraphSeg.SetSelected((int)vm.DisplaySettings.ParagraphSpacingTier);
        _marginSeg.SetSelected((int)vm.DisplaySettings.MarginTier);
        _pageModeSeg.SetSelected((int)vm.PageMode);
        _autoPlaySeg.SetSelected((int)vm.AutoPlayTier);
        _autoPlaySwitch.IsChecked = vm.IsAutoPlayRunning;
        foreach (var (themeId, ring) in _themeSwatches)
        {
            var selected = themeId == vm.ThemeId;
            ring.BorderBrush = selected ? ReaderTheme.AccentAmber : ReaderTheme.MenuSwatchBaselineStroke;
            ring.BorderThickness = new Thickness(selected ? 2 : 1);
        }

        _refreshingSettings = false;
    }

    private void RefreshBookmarks(ViewModels.ReaderSessionViewModel vm)
    {
        if (vm.IsBookmarksOpen != _bookmarksShown)
        {
            _bookmarksShown = vm.IsBookmarksOpen;
            BookmarksScrim.IsVisible = _bookmarksShown;
            AnimateSheet(BookmarksPanel, _bookmarksShown);
            if (_bookmarksShown)
            {
                BuildBookmarkRows();
            }
        }
        else if (_bookmarksShown && !ReferenceEquals(vm.Bookmarks, _shownBookmarks))
        {
            BuildBookmarkRows();
        }
    }

    private void BuildBookmarkRows()
    {
        var vm = _vm;
        if (vm is null)
        {
            return;
        }

        _shownBookmarks = vm.Bookmarks;
        BookmarksCount.Text = F("Reader.BookmarkCount", vm.Bookmarks.Count);
        BookmarkRows.Children.Clear();
        if (vm.Bookmarks.Count == 0)
        {
            BookmarkRows.Children.Add(new TextBlock
            {
                Text = L("Reader.BookmarkEmpty"),
                FontSize = 12.5,
                Foreground = ReaderTheme.MenuInkSecondary,
                Margin = new Thickness(16, 18, 16, 8),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var bookmark in vm.Bookmarks)
        {
            BookmarkRows.Children.Add(BuildBookmarkRow(bookmark));
        }
    }

    private Control BuildBookmarkRow(ReaderBookmarkRecord bookmark)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var texts = new StackPanel { Spacing = 2 };
        texts.Children.Add(new TextBlock
        {
            Text = bookmark.ChapterTitle,
            FontSize = 13.5,
            Foreground = ReaderTheme.MenuInk,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        texts.Children.Add(new TextBlock
        {
            Text = "…" + bookmark.AnchorContext.Replace("\n", " "),
            FontSize = 11.5,
            Foreground = ReaderTheme.MenuInkSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var jump = new Button
        {
            Content = texts,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(16, 9, 8, 9),
        };
        jump.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.JumpToBookmarkAsync(bookmark);
            }
        };
        grid.Children.Add(jump);

        var delete = new Button
        {
            Content = L("Common.Delete"),
            FontSize = 12,
            Foreground = ReaderTheme.MenuDanger,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 6),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        delete.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.DeleteBookmarkAsync(bookmark.Id);
            }
        };
        Grid.SetColumn(delete, 1);
        grid.Children.Add(delete);

        return new Border
        {
            Child = grid,
            BorderBrush = ReaderTheme.MenuDivider,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
    }

    private void RefreshExcerpts(ViewModels.ReaderSessionViewModel vm)
    {
        if (vm.IsExcerptsOpen != _excerptsShown)
        {
            _excerptsShown = vm.IsExcerptsOpen;
            ExcerptsScrim.IsVisible = _excerptsShown;
            AnimateSheet(ExcerptsPanel, _excerptsShown);
            if (_excerptsShown)
            {
                BuildExcerptRows();
            }
        }
        else if (_excerptsShown && !ReferenceEquals(vm.Excerpts, _shownExcerpts))
        {
            BuildExcerptRows();
        }
    }

    private void BuildExcerptRows()
    {
        var vm = _vm;
        if (vm is null)
        {
            return;
        }

        _shownExcerpts = vm.Excerpts;
        ExcerptsCount.Text = F("Reader.ExcerptCount", vm.Excerpts.Count);
        ExcerptRows.Children.Clear();
        if (vm.Excerpts.Count == 0)
        {
            ExcerptRows.Children.Add(new TextBlock
            {
                Text = L("Reader.ExcerptEmpty"),
                FontSize = 12.5,
                Foreground = ReaderTheme.MenuInkSecondary,
                Margin = new Thickness(16, 18, 16, 8),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var excerpt in vm.Excerpts)
        {
            ExcerptRows.Children.Add(BuildExcerptRow(excerpt));
        }
    }

    private Control BuildExcerptRow(ReaderExcerptRecord excerpt)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var texts = new StackPanel { Spacing = 3 };
        texts.Children.Add(new TextBlock
        {
            Text = excerpt.Text.Replace("\n", " "),
            FontSize = 13.5,
            Foreground = ReaderTheme.MenuInk,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        texts.Children.Add(new TextBlock
        {
            Text = excerpt.ChapterTitle + " · " + UiFormat.DateTime(LocalizationService.Instance, excerpt.CreatedAt),
            FontSize = 11.5,
            Foreground = ReaderTheme.MenuInkSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var jump = new Button
        {
            Content = texts,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(16, 9, 8, 9),
        };
        jump.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.JumpToExcerptAsync(excerpt);
            }
        };
        grid.Children.Add(jump);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var copy = new Button
        {
            Content = L("Vault.Copy"),
            FontSize = 12,
            Foreground = ReaderTheme.MenuInk,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 6),
        };
        copy.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.CopyExcerptAsync(excerpt);
            }
        };
        actions.Children.Add(copy);

        if (_excerptDeleteArmed.Contains(excerpt.Id))
        {
            // Inline two-step confirm — the app's delete discipline
            // (the shelf's swap-to-confirm, shrunk to a row).
            var confirm = new Button
            {
                Content = L("Reader.ConfirmDelete"),
                FontSize = 12,
                Foreground = ReaderTheme.MenuDanger,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 6),
            };
            confirm.Click += async (_, _) =>
            {
                _excerptDeleteArmed.Remove(excerpt.Id);
                if (_vm is not null)
                {
                    await _vm.DeleteExcerptAsync(excerpt.Id);
                }
            };
            actions.Children.Add(confirm);
            var cancel = new Button
            {
                Content = L("Common.Cancel"),
                FontSize = 12,
                Foreground = ReaderTheme.MenuInkSecondary,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 6),
            };
            cancel.Click += (_, _) =>
            {
                _excerptDeleteArmed.Remove(excerpt.Id);
                BuildExcerptRows();
            };
            actions.Children.Add(cancel);
        }
        else
        {
            var delete = new Button
            {
                Content = L("Common.Delete"),
                FontSize = 12,
                Foreground = ReaderTheme.MenuDanger,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 6),
            };
            delete.Click += (_, _) =>
            {
                _excerptDeleteArmed.Add(excerpt.Id);
                BuildExcerptRows();
            };
            actions.Children.Add(delete);
        }

        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        return new Border
        {
            Child = grid,
            BorderBrush = ReaderTheme.MenuDivider,
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
    }

    private void RefreshCatalogue(ViewModels.ReaderSessionViewModel vm)
    {
        if (vm.IsCatalogueOpen == _catalogueShown)
        {
            return;
        }

        _catalogueShown = vm.IsCatalogueOpen;
        CatalogueView.IsVisible = _catalogueShown;
        if (_catalogueShown)
        {
            CatalogueView.Configure(
                vm.BookTitle,
                vm.BookAuthor,
                vm.Chapters,
                vm.CurrentChapterIndex,
                vm.Tokens,
                index => _ = vm.JumpToChapterFromCatalogueAsync(index));
        }
    }

    // ------------------------------------------------------------ selection overlay (B4)

    /// <summary>
    /// Positions the handle visuals and the selection menu over the
    /// reading surface. Anchors are recomputed from the same line
    /// table geometry the surfaces draw with: paged — the caret
    /// locations on the shown page; scroll — the caret locations in
    /// stream stack coordinates minus the live scroll offset (this
    /// runs on every ScrollChanged, so the handles ride the text).
    /// The START handle hangs below its line, the END handle above
    /// its line; the menu floats above the first selected line, or
    /// below the last when the top has no room.
    /// </summary>
    private void RefreshSelectionOverlay()
    {
        var vm = _vm;
        if (vm?.Selection is not { } selection || !vm.IsBookOpen || Bounds.Width <= 0)
        {
            SelectionOverlay.IsVisible = false;
            return;
        }

        var accent = vm.Tokens.AccentOnPaper;
        foreach (var panel in new[] { StartHandleVisual, EndHandleVisual })
        {
            foreach (var child in panel.Children)
            {
                if (child is Shape shape)
                {
                    shape.Fill = accent;
                }
            }
        }

        Point? startAnchor = null;
        Point? endAnchor = null;
        double firstLineTop = 0, lastLineBottom = 0;
        if (vm.PageMode == ReaderPageMode.Scroll)
        {
            var presentation = vm.BuildScrollPresentation();
            ChapterLayout? layout = null;
            if (presentation is not null)
            {
                foreach (var (chapterIndex, candidate) in presentation.Chapters)
                {
                    if (chapterIndex == selection.ChapterIndex)
                    {
                        layout = candidate;
                    }
                }
            }

            if (presentation is null || layout is null)
            {
                SelectionOverlay.IsVisible = false;
                return;
            }

            var offsetY = ChapterScroller.Offset.Y;
            var marginLeft = layout.Fingerprint.Settings.MarginLeft;
            var start = ReaderSelectionGeometry.LocateCaretInChapter(layout, selection.StartOffset, endCaret: false);
            var end = ReaderSelectionGeometry.LocateCaretInChapter(layout, selection.EndOffset, endCaret: true);
            var startTop = presentation.Stream.LineStackY(selection.ChapterIndex, start.Top) - offsetY;
            var endTop = presentation.Stream.LineStackY(selection.ChapterIndex, end.Top) - offsetY;
            startAnchor = new Point(marginLeft + start.X, startTop + start.Height);
            endAnchor = new Point(marginLeft + end.X, endTop);
            firstLineTop = startTop;
            lastLineBottom = endTop + end.Height;
        }
        else
        {
            var layout = vm.CurrentLayout;
            if (layout is null || layout.ChapterIndex != selection.ChapterIndex)
            {
                SelectionOverlay.IsVisible = false;
                return;
            }

            var settings = layout.Fingerprint.Settings;
            var page = vm.CurrentPageIndex;
            if (ReaderSelectionGeometry.LocateCaretOnPage(layout, page, selection.StartOffset, endCaret: false) is { } start)
            {
                startAnchor = new Point(settings.MarginLeft + start.X, settings.MarginTop + start.Top + start.Height);
                firstLineTop = settings.MarginTop + start.Top;
            }

            if (ReaderSelectionGeometry.LocateCaretOnPage(layout, page, selection.EndOffset, endCaret: true) is { } end)
            {
                endAnchor = new Point(settings.MarginLeft + end.X, settings.MarginTop + end.Top);
                lastLineBottom = settings.MarginTop + end.Top + end.Height;
            }

            if (startAnchor is null && endAnchor is null)
            {
                SelectionOverlay.IsVisible = false;
                return;
            }

            firstLineTop = startAnchor is not null ? firstLineTop : lastLineBottom - 24;
            lastLineBottom = endAnchor is not null ? lastLineBottom : firstLineTop + 24;
        }

        SelectionOverlay.IsVisible = true;
        if (startAnchor is { } sa)
        {
            StartHandleVisual.IsVisible = true;
            Canvas.SetLeft(StartHandleVisual, sa.X - 1);
            Canvas.SetTop(StartHandleVisual, sa.Y - 2);
        }
        else
        {
            StartHandleVisual.IsVisible = false;
        }

        if (endAnchor is { } ea)
        {
            EndHandleVisual.IsVisible = true;
            Canvas.SetLeft(EndHandleVisual, ea.X - 23);
            Canvas.SetTop(EndHandleVisual, ea.Y - 32);
        }
        else
        {
            EndHandleVisual.IsVisible = false;
        }

        // The menu: above the first line when there is room, else
        // below the last; horizontally centred on the selection,
        // clamped into the surface.
        var midX = startAnchor is { } s2 && endAnchor is { } e2
            ? (s2.X + e2.X) / 2
            : (startAnchor ?? endAnchor ?? new Point(Bounds.Width / 2, 0)).X;
        var menuX = Math.Clamp(midX - SelectionMenu.Width / 2, 6, Math.Max(6, Bounds.Width - SelectionMenu.Width - 6));
        var menuY = firstLineTop - SelectionMenu.Height - 10;
        if (menuY < 6)
        {
            menuY = lastLineBottom + 10;
        }

        Canvas.SetLeft(SelectionMenu, menuX);
        Canvas.SetTop(SelectionMenu, menuY);
    }

    /// <summary>
    /// The (chapter, caret) under a scroll-surface point (viewport
    /// coordinates), through the stream geometry and the line table
    /// — the scroll twin of the paged control's own hit test.
    /// </summary>
    private (int ChapterIndex, int Caret)? ScrollHitTest(Point viewportPoint)
    {
        var vm = _vm;
        if (vm is null || vm.BuildScrollPresentation() is not { } presentation)
        {
            return null;
        }

        var stackY = viewportPoint.Y + ChapterScroller.Offset.Y;
        var (chapterIndex, localY) = presentation.Stream.Locate(stackY);
        ChapterLayout? layout = null;
        foreach (var (candidateIndex, candidate) in presentation.Chapters)
        {
            if (candidateIndex == chapterIndex)
            {
                layout = candidate;
            }
        }

        if (layout is null || layout.Lines.Count == 0)
        {
            return null;
        }

        var line = layout.Lines[ReaderSelectionGeometry.FindLineIndexAtContentY(layout, localY)];
        var caret = ReaderSelectionGeometry.CaretFromLineX(line, viewportPoint.X - layout.Fingerprint.Settings.MarginLeft);
        return (chapterIndex, caret);
    }

    /// <summary>Handle grab test for the scroll surface, against the overlay anchors (viewport coordinates).</summary>
    private ReaderSelectionHandle? ScrollHitTestHandle(Point point)
    {
        if (_vm?.Selection is not { } selection)
        {
            return null;
        }

        // Recompute the anchors the overlay is showing, in viewport
        // space: the start handle's grab centre hangs below its
        // anchor, the end handle's above its anchor.
        var presentation = _vm.BuildScrollPresentation();
        if (presentation is null)
        {
            return null;
        }

        ChapterLayout? layout = null;
        foreach (var (candidateIndex, candidate) in presentation.Chapters)
        {
            if (candidateIndex == selection.ChapterIndex)
            {
                layout = candidate;
            }
        }

        if (layout is null)
        {
            return null;
        }

        var offsetY = ChapterScroller.Offset.Y;
        var marginLeft = layout.Fingerprint.Settings.MarginLeft;
        var start = ReaderSelectionGeometry.LocateCaretInChapter(layout, selection.StartOffset, endCaret: false);
        var end = ReaderSelectionGeometry.LocateCaretInChapter(layout, selection.EndOffset, endCaret: true);
        var startCentre = new Point(
            marginLeft + start.X,
            presentation.Stream.LineStackY(selection.ChapterIndex, start.Top) + start.Height - offsetY + 24);
        var endCentre = new Point(
            marginLeft + end.X,
            presentation.Stream.LineStackY(selection.ChapterIndex, end.Top) - offsetY - 24);
        var startDistance = Distance(point, startCentre);
        var endDistance = Distance(point, endCentre);
        if (startDistance > 30 && endDistance > 30)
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

    private void OnScrollLongPressTick(object? sender, EventArgs e)
    {
        _scrollLongPressTimer.Stop();
        var vm = _vm;
        if (vm is null || vm.PageMode != ReaderPageMode.Scroll || !vm.IsBookOpen)
        {
            return;
        }

        // The candidate is the tick's authority (B4 fix round 2):
        // a press that travelled — net or by accumulated path — or
        // whose page scrolled under it has already been killed and
        // must not select, however long the finger has now rested.
        if (!_scrollLongPress.TryFire())
        {
            return;
        }

        var press = _scrollLongPress.PressPoint;

        if (ScrollHitTest(press) is not { } hit)
        {
            return;
        }

        vm.HideMenu();
        vm.BeginSelectionAt(hit.ChapterIndex, hit.Caret);
        // The still-held press becomes a drag of the nearer handle,
        // exactly like the paged control's long-press flow — and the
        // drag takes the pointer capture with it (BeginScrollSelectionDrag):
        // up to this instant the ScrollViewer's gesture recognizer
        // has merely been TRACKING this press, so stealing the
        // capture now also pre-empts any scroll it would have
        // started, and ends any fling inertia still running from a
        // previous gesture.
        if (vm.Selection is { } selection)
        {
            _scrollDragHandle = Math.Abs(hit.Caret - selection.StartOffset) <= Math.Abs(hit.Caret - selection.EndOffset)
                ? ReaderSelectionHandle.Start
                : ReaderSelectionHandle.End;
            _scrollDragPoint = press;
            BeginScrollSelectionDrag(_selPointer);
        }
    }

    /// <summary>
    /// A scroll-mode selection handle drag begins (a handle grab, or
    /// the long-press converting its still-held press): the drag
    /// must own the pointer OUTRIGHT (B4 fix round). Observing the
    /// moves and marking them handled — B4's original wiring — does
    /// NOT stop the page scrolling under the finger: the
    /// ScrollViewer's pan is driven by ScrollGestureRecognizer,
    /// which the Pointer feeds through its gesture-target channel,
    /// independent of the routed events' Handled flag (probe on the
    /// real ScrollViewer, simulated touch: B4's exact wiring still
    /// panned ≈345 DIP during a 150 DIP drag). Capturing the
    /// pointer to the scroller itself is the lever that works: the
    /// recognizer receives PointerCaptureLost and ends its gesture —
    /// an in-flight fling's inertia included — while the moves keep
    /// routing through this view's tunnel handlers on the scroller,
    /// where the drag is applied. The gate decides when the steal
    /// happens (the idle→dragging transition only) and pins the
    /// rule that during a drag the ONLY legal offset source is the
    /// edge auto-scroll (plus programmatic repositioning).
    /// </summary>
    private void BeginScrollSelectionDrag(IPointer? pointer)
    {
        if (_selectionDragGate.BeginDrag())
        {
            pointer?.Capture(ChapterScroller);
        }

        _scrollEdgeTimer.Start();
    }

    /// <summary>Ends a scroll-mode selection handle drag (release / capture lost / detach): the gate re-opens the surface to gesture panning.</summary>
    private void EndScrollSelectionDrag()
    {
        _selectionDragGate.EndDrag();
        _scrollDragHandle = null;
        _scrollEdgeTimer.Stop();
    }

    /// <summary>One move of a scroll-mode handle drag: the caret follows the finger through the stream hit test.</summary>
    private void ApplyScrollSelectionDrag(Point point)
    {
        var vm = _vm;
        if (vm?.Selection is not { } selection || _scrollDragHandle is not { } handle)
        {
            return;
        }

        _scrollDragPoint = point;
        if (ScrollHitTest(point) is not { } hit || hit.ChapterIndex != selection.ChapterIndex)
        {
            return;
        }

        var (range, newHandle) = ReaderSelectionDragMath.ApplyDrag(selection, handle, hit.Caret);
        _scrollDragHandle = newHandle;
        if (!range.Equals(selection))
        {
            vm.UpdateSelection(range);
        }
    }

    /// <summary>
    /// Edge auto-scroll while a scroll-mode handle is held near the
    /// viewport's top/bottom edge: the surface glides and the caret
    /// re-reads at the held point, so the selection keeps growing
    /// into the text scrolling under the finger.
    /// </summary>
    private void OnScrollEdgeTick(object? sender, EventArgs e)
    {
        if (_scrollDragHandle is null || _vm is null)
        {
            _scrollEdgeTimer.Stop();
            return;
        }

        var viewportHeight = ChapterScroller.Viewport.Height;
        var direction = _scrollDragPoint.Y < 40 ? -1 : _scrollDragPoint.Y > viewportHeight - 40 ? 1 : 0;
        if (direction == 0 || viewportHeight <= 0)
        {
            return;
        }

        var maxY = Math.Max(0, ChapterScroller.Extent.Height - viewportHeight);
        var y = Math.Clamp(ChapterScroller.Offset.Y + direction * 7, 0, maxY);
        if (Math.Abs(y - ChapterScroller.Offset.Y) < 0.01)
        {
            return;
        }

        ChapterScroller.Offset = new Vector(0, y);
        ApplyScrollSelectionDrag(_scrollDragPoint);
    }

    // ------------------------------------------------------------ construction

    private void ApplyMenuTokens()
    {
        // Menu chrome is always dark (visual spec §1.1/§1.2) — the
        // tokens are constants, applied once here.
        TopBar.Background = ReaderTheme.MenuSurface;
        BackButton.Foreground = ReaderTheme.MenuInk;
        TopBookTitle.Foreground = ReaderTheme.MenuInk;
        TopChapterTitle.Foreground = ReaderTheme.MenuInkSecondary;
        AddBookmarkButton.Foreground = ReaderTheme.MenuInk;
        BottomBar.Background = ReaderTheme.MenuSurface;
        BottomDivider.Background = ReaderTheme.MenuDivider;
        PrevChapterButton.Foreground = ReaderTheme.MenuInk;
        NextChapterButton2.Foreground = ReaderTheme.MenuInk;
        ProgressSlider.Foreground = ReaderTheme.MenuAccent;
        foreach (var button in new[] { CatalogueButton, NightButton, SettingsButton, BookmarksButton, ExcerptsButton })
        {
            button.Foreground = ReaderTheme.MenuInk;
            if (button.Content is StackPanel stack && stack.Children.Count == 2)
            {
                ((TextBlock)stack.Children[0]).Foreground = ReaderTheme.MenuInk;
                ((TextBlock)stack.Children[1]).Foreground = ReaderTheme.MenuInkSecondary;
            }
        }

        SettingsScrim.Background = ReaderTheme.MenuScrim;
        SettingsPanel.Background = ReaderTheme.MenuSurface;
        BookmarksScrim.Background = ReaderTheme.MenuScrim;
        BookmarksPanel.Background = ReaderTheme.MenuSurface;
        BookmarksTitle.Foreground = ReaderTheme.MenuInk;
        BookmarksCount.Foreground = ReaderTheme.MenuInkSecondary;
        AddBookmarkButton2.Foreground = ReaderTheme.MenuAccent;

        ExcerptsScrim.Background = ReaderTheme.MenuScrim;
        ExcerptsPanel.Background = ReaderTheme.MenuSurface;
        ExcerptsTitle.Foreground = ReaderTheme.MenuInk;
        ExcerptsCount.Foreground = ReaderTheme.MenuInkSecondary;

        // Selection chrome (B4): the menu floats on the always-dark
        // menu tokens; the handle fills are theme accents, set per
        // Refresh in RefreshSelectionOverlay.
        SelectionMenu.Background = ReaderTheme.MenuSurface;
        SelectionCopyButton.Foreground = ReaderTheme.MenuInk;
        SelectionExcerptButton.Foreground = ReaderTheme.MenuAccent;
        ReaderToast.Background = ReaderTheme.MenuSurface;
        ReaderToastText.Foreground = ReaderTheme.MenuInk;
    }

    private static TextBlock RowLabel(string text) => new()
    {
        Text = text,
        FontSize = 13.5,
        Foreground = ReaderTheme.MenuInk,
        Width = 52,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private static Border SheetRow(Control content, double height, bool last = false) => new()
    {
        Child = content,
        Height = height,
        Padding = new Thickness(16, 0),
        BorderBrush = ReaderTheme.MenuDivider,
        BorderThickness = new Thickness(0, 0, 0, last ? 0 : 1),
    };

    private void BuildSettingsPanel()
    {
        var rows = new List<Control>();

        // Brightness: slider + follow-system switch (visual spec
        // §1.3 + the 2026-12-07 ruling: in follow mode the slider is
        // disabled at 38% opacity and only the switch exits follow).
        _brightnessSlider = new Slider
        {
            Minimum = 0.05,
            Maximum = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ReaderTheme.MenuAccent,
        };
        _brightnessSlider.ValueChanged += (_, e) =>
        {
            if (!_refreshingSettings && _vm is not null)
            {
                _ = _vm.SetBrightnessValueAsync(e.NewValue);
            }
        };
        _followSwitch = new ToggleSwitch
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        _followSwitch.IsCheckedChanged += (_, _) =>
        {
            if (!_refreshingSettings && _vm is not null && _followSwitch.IsChecked is { } follow)
            {
                _ = _vm.SetBrightnessFollowAsync(follow);
            }
        };
        var brightnessGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,*,Auto,Auto") };
        _brightnessLabel = RowLabel(L("Reader.Brightness"));
        brightnessGrid.Children.Add(_brightnessLabel);
        Grid.SetColumn(_brightnessSlider, 1);
        brightnessGrid.Children.Add(_brightnessSlider);
        _followLabel = new TextBlock
        {
            Text = L("Settings.Theme.System"),
            FontSize = 12,
            Foreground = ReaderTheme.MenuInkSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 6, 0),
        };
        Grid.SetColumn(_followLabel, 2);
        brightnessGrid.Children.Add(_followLabel);
        Grid.SetColumn(_followSwitch, 3);
        brightnessGrid.Children.Add(_followSwitch);
        rows.Add(SheetRow(brightnessGrid, 52));

        // Font size: steppers, NOT a slider (addendum 1).
        var minus = StepperButton("A−");
        minus.Click += (_, _) =>
        {
            if (_vm is not null)
            {
                _ = _vm.StepFontSizeAsync(-1);
            }
        };
        var plus = StepperButton("A＋");
        plus.Click += (_, _) =>
        {
            if (_vm is not null)
            {
                _ = _vm.StepFontSizeAsync(1);
            }
        };
        _fontValue = new TextBlock
        {
            FontSize = 14,
            Foreground = ReaderTheme.MenuInk,
            Width = 44,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var fontGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,Auto,44,Auto") };
        _fontLabel = RowLabel(L("Reader.FontSize"));
        fontGrid.Children.Add(_fontLabel);
        Grid.SetColumn(minus, 1);
        fontGrid.Children.Add(minus);
        Grid.SetColumn(_fontValue, 2);
        fontGrid.Children.Add(_fontValue);
        Grid.SetColumn(plus, 3);
        fontGrid.Children.Add(plus);
        rows.Add(SheetRow(fontGrid, 52));

        // Spacing tiers (addendum 1: segmented 紧凑/适中/宽松).
        var tiers = SpacingLabels();
        _lineSeg = new SegmentedControl(tiers, index =>
        {
            if (_vm is not null)
            {
                _ = _vm.ApplyDisplaySettingsAsync(_vm.DisplaySettings with { LineSpacingTier = (ReaderSpacingTier)index });
            }
        });
        _lineLabel = RowLabel(L("Reader.LineSpacing"));
        rows.Add(SheetRow(LabeledSegment(_lineLabel, _lineSeg), 48));
        _paragraphSeg = new SegmentedControl(SpacingLabels(), index =>
        {
            if (_vm is not null)
            {
                _ = _vm.ApplyDisplaySettingsAsync(_vm.DisplaySettings with { ParagraphSpacingTier = (ReaderSpacingTier)index });
            }
        });
        _paragraphLabel = RowLabel(L("Reader.ParagraphSpacing"));
        rows.Add(SheetRow(LabeledSegment(_paragraphLabel, _paragraphSeg), 48));
        _marginSeg = new SegmentedControl(SpacingLabels(), index =>
        {
            if (_vm is not null)
            {
                _ = _vm.ApplyDisplaySettingsAsync(_vm.DisplaySettings with { MarginTier = (ReaderSpacingTier)index });
            }
        });
        _marginLabel = RowLabel(L("Reader.Margin"));
        rows.Add(SheetRow(LabeledSegment(_marginLabel, _marginSeg), 48));

        // Theme swatches: the three Paper colors as 34-DIP circles.
        var themeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foreach (var (themeId, tokens) in new[]
        {
            (ReaderTheme.DayId, ReaderTheme.Day),
            (ReaderTheme.NightId, ReaderTheme.Night),
            (ReaderTheme.EyeCareId, ReaderTheme.EyeCare),
        })
        {
            var ring = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = tokens.Paper,
                BorderBrush = ReaderTheme.MenuSwatchBaselineStroke,
                BorderThickness = new Thickness(1),
            };
            var itemStack = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
            itemStack.Children.Add(ring);
            var themeName = new TextBlock
            {
                Text = ReaderTheme.DisplayName(themeId),
                FontSize = 10.5,
                Foreground = ReaderTheme.MenuInkSecondary,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            itemStack.Children.Add(themeName);
            _themeNames.Add((themeId, themeName));
            var item = new Button
            {
                Content = itemStack,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
            };
            item.Click += (_, _) =>
            {
                if (_vm is not null)
                {
                    _ = _vm.SetThemeAsync(themeId);
                }
            };
            themeRow.Children.Add(item);
            _themeSwatches.Add((themeId, ring));
        }

        var themeGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,*") };
        _themeLabel = RowLabel(L("Settings.Theme"));
        themeGrid.Children.Add(_themeLabel);
        Grid.SetColumn(themeRow, 1);
        themeGrid.Children.Add(themeRow);
        rows.Add(SheetRow(themeGrid, 64));

        // Page-turn modes (addendum 1: 平移/上下滚动/无动画 — no simulation).
        _pageModeSeg = new SegmentedControl(PageModeLabels(), index =>
        {
            if (_vm is not null)
            {
                _ = _vm.SetPageModeAsync((ReaderPageMode)index);
            }
        });
        _pageLabel = RowLabel(L("Reader.PageTurn"));
        rows.Add(SheetRow(LabeledSegment(_pageLabel, _pageModeSeg), 48));

        // Auto-reading (B3): the row B2 deliberately did NOT render
        // (addendum 1 discipline — no empty entry ahead of its
        // feature; the design's stacked panel simply gains this row
        // now that the feature exists). Tier segment （慢速/适中/快速）
        // + start switch on one row, in the panel's usual shape.
        // Starting closes the sheets and the menu: the reader must be
        // looking at the page, not the panel, when the first
        // automatic turn lands.
        _autoPlaySeg = new SegmentedControl(AutoPlayLabels(), index =>
        {
            if (_vm is not null)
            {
                _ = _vm.SetAutoPlayTierAsync((ReaderAutoPlayTier)index);
            }
        });
        _autoPlaySwitch = new ToggleSwitch
        {
            VerticalAlignment = VerticalAlignment.Center,
        };
        _autoPlaySwitch.IsCheckedChanged += (_, _) =>
        {
            if (_refreshingSettings || _vm is null || _autoPlaySwitch.IsChecked is not { } on)
            {
                return;
            }

            if (on)
            {
                _vm.StartAutoPlay();
                _vm.HideMenu();
            }
            else
            {
                _vm.StopAutoPlay();
            }
        };
        var autoGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,*,Auto") };
        _autoLabel = RowLabel(L("Reader.Auto"));
        autoGrid.Children.Add(_autoLabel);
        _autoPlaySeg.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_autoPlaySeg, 1);
        autoGrid.Children.Add(_autoPlaySeg);
        Grid.SetColumn(_autoPlaySwitch, 2);
        autoGrid.Children.Add(_autoPlaySwitch);
        rows.Add(SheetRow(autoGrid, 52, last: true));

        foreach (var row in rows)
        {
            SettingsRows.Children.Add(row);
        }
    }

    private void OnUiLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyReaderChrome();
        }
        else
        {
            Dispatcher.UIThread.Post(ApplyReaderChrome);
        }
    }

    private void ApplyReaderChrome()
    {
        if (_brightnessLabel is null)
        {
            return;
        }

        _brightnessLabel.Text = L("Reader.Brightness");
        _followLabel.Text = L("Settings.Theme.System");
        _fontLabel.Text = L("Reader.FontSize");
        _lineLabel.Text = L("Reader.LineSpacing");
        _paragraphLabel.Text = L("Reader.ParagraphSpacing");
        _marginLabel.Text = L("Reader.Margin");
        _themeLabel.Text = L("Settings.Theme");
        _pageLabel.Text = L("Reader.PageTurn");
        _autoLabel.Text = L("Reader.Auto");
        var spacing = SpacingLabels();
        _lineSeg.SetLabels(spacing);
        _paragraphSeg.SetLabels(spacing);
        _marginSeg.SetLabels(spacing);
        _pageModeSeg.SetLabels(PageModeLabels());
        _autoPlaySeg.SetLabels(AutoPlayLabels());
        foreach (var (themeId, name) in _themeNames)
        {
            name.Text = ReaderTheme.DisplayName(themeId);
        }

        foreach (var label in _chapterEndLabels)
        {
            label.Text = L("Reader.ChapterEnd");
        }

        if (_bookmarksShown)
        {
            BuildBookmarkRows();
        }

        if (_excerptsShown)
        {
            BuildExcerptRows();
        }

        if (_catalogueShown && _vm is { } vm)
        {
            CatalogueView.Configure(
                vm.BookTitle,
                vm.BookAuthor,
                vm.Chapters,
                vm.CurrentChapterIndex,
                vm.Tokens,
                index => _ = vm.JumpToChapterFromCatalogueAsync(index));
        }

        Refresh();
    }

    private static string[] SpacingLabels() =>
    [
        L("Reader.Spacing.Compact"),
        L("Reader.Spacing.Normal"),
        L("Reader.Spacing.Loose"),
    ];

    private static string[] PageModeLabels() =>
    [
        L("Reader.Page.Slide"),
        L("Reader.Page.Scroll"),
        L("Reader.Page.None"),
    ];

    private static string[] AutoPlayLabels() =>
    [
        L("Reader.Auto.Slow"),
        L("Reader.Spacing.Normal"),
        L("Reader.Auto.Fast"),
    ];

    private static Grid LabeledSegment(TextBlock label, SegmentedControl segment)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("52,*") };
        grid.Children.Add(label);
        segment.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(segment, 1);
        grid.Children.Add(segment);
        return grid;
    }

    private static Button StepperButton(string text) => new()
    {
        Content = text,
        Width = 40,
        Height = 40,
        Background = ReaderTheme.MenuControlBase,
        Foreground = ReaderTheme.MenuInk,
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(0),
        FontSize = 13,
        HorizontalContentAlignment = HorizontalAlignment.Center,
        VerticalContentAlignment = VerticalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void WireEvents()
    {
        PageControl.TurnCommitted += (layout, page) =>
        {
            _shownLayout = layout;
            _shownPage = page;
            _vm?.OnTurnCommitted(layout, page);
        };
        PageControl.EdgeTurnRequested += async direction =>
        {
            var vm = _vm;
            if (vm is null || !vm.HasAdjacentChapter(direction))
            {
                return;
            }

            if (direction > 0)
            {
                await AdvanceChapterAnimatedAsync();
            }
            else
            {
                await vm.GoToChapterLandingLastPageAsync(vm.CurrentChapterIndex - 1);
                PageControl.AnimateIn(direction);
            }
        };

        // Auto-play stops on ANY press inside the reading page (B3,
        // the plan's 点屏即停）: observed in the tunnel phase at the
        // root and never marked handled, so the press goes on to do
        // its normal job — a centre press still opens the menu (via
        // CenterTapped on release), a drag still turns the page
        // manually, panel controls still receive their clicks (the
        // press that flips the auto-play switch ON lands before the
        // toggle changes, when the machine is not running anyway).
        RootPanel.AddHandler(PointerPressedEvent, (_, _) => _vm?.StopAutoPlay(), RoutingStrategies.Tunnel);
        PageControl.CenterTapped += () => _vm?.ToggleMenu();

        // Text selection (B4): the paged control detects the
        // long-press and runs its own handle drags; the session owns
        // the span. A selection flip-commit adopts the page WITHOUT
        // dropping the selection (the drag continues there).
        PageControl.SelectionRequested += (chapterIndex, caret) =>
        {
            var vm = _vm;
            if (vm is null)
            {
                return;
            }

            vm.HideMenu();
            vm.BeginSelectionAt(chapterIndex, caret);
        };
        PageControl.SelectionChanged += range => _vm?.UpdateSelection(range);
        PageControl.SelectionDismissed += () => _vm?.ClearSelection();
        PageControl.SelectionFlipCommitted += (layout, page) =>
        {
            _shownLayout = layout;
            _shownPage = page;
            _vm?.OnTurnCommitted(layout, page, keepSelection: true);
        };
        SelectionCopyButton.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.CopySelectionAsync();
            }
        };
        SelectionExcerptButton.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.SaveExcerptFromSelectionAsync();
            }
        };

        ChapterScroller.ScrollChanged += (_, _) =>
        {
            if (_vm is not { } vm || vm.PageMode != ReaderPageMode.Scroll)
            {
                return;
            }

            // A held press whose page moves is a scroll, never a
            // hold (B4 fix round 2): any offset change while a
            // long-press candidate is pending — the finger's own
            // pan, or a previous fling's inertia still running when
            // the finger landed — kills the candidate for the rest
            // of this press. (After the candidate has fired, this
            // is a no-op: the handle drag's own edge auto-scroll
            // changes the offset too, and by then the candidacy is
            // already consumed.)
            if (_scrollLongPress.IsPending)
            {
                _scrollLongPress.Cancel();
                _scrollLongPressTimer.Stop();
            }

            UpdateStreamWindows();
            vm.NotifyScrolled(ChapterScroller.Offset.Y);
            _scrollIdleTimer.Stop();
            _scrollIdleTimer.Start();
            // The selection handles ride the text (B4).
            RefreshSelectionOverlay();
        };

        // Scroll-mode tap zones (B2 fix, defect 2): until now the
        // scroll surface had NO tap wiring at all — the only
        // CenterTapped subscriber was the paged control, which is
        // hidden in scroll mode, so centre taps died silently after
        // switching 翻页 to 上下滚动. The taps are OBSERVED in the
        // tunnel phase and never marked handled: the ScrollViewer
        // keeps full ownership of drag scrolling, and a press that
        // ends where it started, quickly, is classified afterwards
        // (ReaderScrollTap holds the pure rules). Presses starting
        // on a Button inside the content (「下一章」, the scrollbar)
        // are excluded — they belong to that control.
        ChapterScroller.AddHandler(PointerPressedEvent, (_, e) =>
        {
            _scrollPressPoint = null;
            _scrollLongPress.Cancel();
            _selPointer = null;
            _scrollLongPressTimer.Stop();
            if (_vm is not { } vm || vm.PageMode != ReaderPageMode.Scroll || !vm.IsBookOpen)
            {
                return;
            }

            if (ReaderScrollTap.StartsOnInteractive(e.Source as Control, ChapterScroller))
            {
                return;
            }

            var point = e.GetPosition(ChapterScroller);
            // The press's pointer is stashed: if the long-press
            // converts this press into a handle drag 550 ms later,
            // the tick steals THIS pointer's capture (see
            // BeginScrollSelectionDrag).
            _selPointer = e.Pointer;

            // Selection mode owns the surface (B4): a press on a
            // handle starts its drag — and takes the pointer capture
            // with it (BeginScrollSelectionDrag; marking the press
            // handled alone never stopped the ScrollViewer's gesture
            // recognizer, which is fed outside the routed events —
            // B4 fix round); a press anywhere else ends selection
            // mode and is swallowed — no tap classification, no
            // scroll.
            if (vm.IsSelecting)
            {
                _scrollDragHandle = ScrollHitTestHandle(point);
                _scrollDragPoint = point;
                if (_scrollDragHandle is not null)
                {
                    BeginScrollSelectionDrag(e.Pointer);
                }
                else
                {
                    vm.ClearSelection();
                }

                e.Handled = true;
                return;
            }

            _scrollPressPoint = point;
            _scrollPressTime = DateTimeOffset.UtcNow;
            // The long-press candidate (B4; fix round 2 rules in
            // ReaderLongPressCandidate): the same press the tap
            // observer records. Travel — net displacement or
            // accumulated path — cancels it (PointerMoved), any
            // scroll of the page under it cancels it
            // (ScrollChanged), and at 550 ms, if it is still
            // pending, it becomes a selection.
            _scrollLongPress.Press(point);
            _scrollLongPressTimer.Start();
        }, RoutingStrategies.Tunnel);
        ChapterScroller.AddHandler(PointerMovedEvent, (_, e) =>
        {
            var point = e.GetPosition(ChapterScroller);
            if (_scrollDragHandle is not null)
            {
                // The drag owns the pointer (captured to the
                // scroller at drag start — BeginScrollSelectionDrag),
                // so these moves reach ONLY this handler: the
                // gesture recognizer that would pan the page has
                // already ended. Handled is set for the remaining
                // routed consumers, but the capture is what keeps
                // the page still.
                ApplyScrollSelectionDrag(point);
                e.Handled = true;
                return;
            }

            if (_scrollLongPress.IsPending && !_scrollLongPress.ObserveMove(point))
            {
                // Travel killed the candidate (net displacement or
                // accumulated path — the rubbing case B4's net-only
                // rule let through). Stop the timer now; the tick
                // would refuse anyway.
                _scrollLongPressTimer.Stop();
            }
        }, RoutingStrategies.Tunnel);
        ChapterScroller.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            _scrollLongPressTimer.Stop();
            _scrollLongPress.Cancel();
            _selPointer = null;
            if (_scrollDragHandle is not null)
            {
                // A handle drag ends; selection mode persists. The
                // capture this pointer held is released by the
                // framework with the release itself.
                EndScrollSelectionDrag();
                _scrollPressPoint = null;
                return;
            }

            if (_vm is { IsSelecting: true })
            {
                // The press that dismissed the selection (handled
                // at press time) must not classify as a tap either.
                _scrollPressPoint = null;
                return;
            }

            if (_scrollPressPoint is not { } press || _vm is not { } vm || vm.PageMode != ReaderPageMode.Scroll)
            {
                _scrollPressPoint = null;
                return;
            }

            _scrollPressPoint = null;
            var release = e.GetPosition(ChapterScroller);
            if (!ReaderScrollTap.IsTap(press, release, DateTimeOffset.UtcNow - _scrollPressTime))
            {
                return;
            }

            switch (ReaderScrollTap.ClassifyZone(release.X, ChapterScroller.Bounds.Width))
            {
                case 0:
                    vm.ToggleMenu();
                    break;
                case -1:
                    ScrollByViewport(-1);
                    break;
                case 1:
                    ScrollByViewport(1);
                    break;
            }
        }, RoutingStrategies.Tunnel);
        ChapterScroller.AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            _scrollPressPoint = null;
            _scrollLongPress.Cancel();
            _selPointer = null;
            _scrollLongPressTimer.Stop();
            EndScrollSelectionDrag();
        }, RoutingStrategies.Tunnel);

        BackButton.Click += async (_, _) =>
        {
            // Direct exit (B2 fix round 4): this button is a visible
            // control the user taps ON PURPOSE to leave the book, so
            // it closes the book straight back to the shelf — it does
            // NOT walk the layer rule. Fix round 3 wired it to
            // CloseTopmostLayer (the system-back semantics), which
            // made leaving through it structurally impossible: the
            // button lives in the top bar, the top bar is only shown
            // while the menu is shown (RefreshMenu drives TopBar from
            // IsMenuVisible), and with the menu open the layer rule
            // always finds the menu first, closes it — hiding the bar
            // and the button with it — and returns true. Every press
            // could only ever close the menu; the close-book step was
            // unreachable. The layer walk remains the rule for system
            // back and Esc, whose presses can also arrive with no
            // menu open.
            CrashLog.Step("reader-exit: top-bar back button clicked (direct close)");
            if (_vm is not null)
            {
                await _vm.CloseBookAsync();
            }
        };
        AddBookmarkButton.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.AddBookmarkAsync();
            }
        };
        AddBookmarkButton2.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.AddBookmarkAsync();
            }
        };
        PrevChapterButton.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.PrevChapterAsync();
            }
        };
        NextChapterButton2.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.NextChapterAsync();
            }
        };
        CatalogueButton.Click += (_, _) => _vm?.OpenCatalogue();
        NightButton.Click += async (_, _) =>
        {
            if (_vm is not null)
            {
                await _vm.ToggleNightAsync();
            }
        };
        SettingsButton.Click += (_, _) => _vm?.OpenSettings();
        BookmarksButton.Click += (_, _) => _vm?.OpenBookmarks();
        ExcerptsButton.Click += (_, _) => _vm?.OpenExcerpts();
        CatalogueView.CloseRequested += () => _vm?.CloseCatalogue();
        SettingsScrim.PointerPressed += (_, _) => _vm?.CloseSettings();
        BookmarksScrim.PointerPressed += (_, _) => _vm?.CloseBookmarks();
        ExcerptsScrim.PointerPressed += (_, _) => _vm?.CloseExcerpts();

        ProgressSlider.AddHandler(PointerPressedEvent, (_, _) => _seeking = true, RoutingStrategies.Tunnel);
        ProgressSlider.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            _seeking = false;
            if (_vm is not null)
            {
                _ = _vm.SeekToProgressAsync(ProgressSlider.Value);
            }
        }, RoutingStrategies.Tunnel);
    }

    // ------------------------------------------------------------ keyboard (desktop D6)

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var vm = _vm;
        if (vm is null || !vm.IsBookOpen)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            // The layering rule lives in the VM (CloseTopmostLayer) —
            // the mobile shell's system-back dispatch walks the same
            // layers and only then closes the book. Esc itself never
            // closes the book.
            vm.CloseTopmostLayer();
            e.Handled = true;
            return;
        }

        if (vm.IsCatalogueOpen || vm.IsSettingsOpen || vm.IsBookmarksOpen)
        {
            return;
        }

        var direction = e.Key switch
        {
            Key.Right or Key.Down or Key.PageDown or Key.Space => 1,
            Key.Left or Key.Up or Key.PageUp => -1,
            _ => 0,
        };
        if (direction == 0)
        {
            return;
        }

        // A manual navigation key stops auto-play (B3): the reader
        // taking the page back always wins over the clock.
        vm.StopAutoPlay();

        if (vm.PageMode == ReaderPageMode.Scroll)
        {
            var step = Math.Max(120, ChapterScroller.Viewport.Height * 0.9) * direction;
            ChapterScroller.Offset = new Vector(0, Math.Max(0, ChapterScroller.Offset.Y + step));
        }
        else
        {
            PageControl.AnimateToAdjacent(direction);
        }

        e.Handled = true;
    }

    // ------------------------------------------------------------ panel animation

    /// <summary>Menu bars: 200 ms ease-out slide (visual spec §1.2).</summary>
    private void AnimateBar(Control control, double toY, bool show, int durationMs)
    {
        var transform = control.RenderTransform as TranslateTransform ?? new TranslateTransform();
        control.RenderTransform = transform;
        if (show)
        {
            control.IsVisible = true;
        }

        AnimateTransform(control, transform, toY, durationMs, () =>
        {
            if (!show)
            {
                control.IsVisible = false;
            }
        });
    }

    /// <summary>Bottom sheets: 220 ms ease-out slide from below (visual spec §1.2).</summary>
    private void AnimateSheet(Control control, bool show)
    {
        var transform = control.RenderTransform as TranslateTransform ?? new TranslateTransform();
        control.RenderTransform = transform;
        if (show)
        {
            control.IsVisible = true;
            // Height is known only after a layout pass; start the
            // slide on the next one.
            Dispatcher.UIThread.Post(() =>
            {
                var height = Math.Max(control.Bounds.Height, 200);
                transform.Y = height;
                AnimateTransform(control, transform, 0, 220, null);
            }, DispatcherPriority.Loaded);
        }
        else
        {
            var height = Math.Max(control.Bounds.Height, 200);
            AnimateTransform(control, transform, height, 220, () => control.IsVisible = false);
        }
    }

    private void AnimateTransform(Control control, TranslateTransform transform, double toY, int durationMs, Action? completed)
    {
        if (_panelAnimations.TryGetValue(control, out var old))
        {
            old.Stop();
            _panelAnimations.Remove(control);
        }

        var from = transform.Y;
        var start = DateTimeOffset.UtcNow;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _panelAnimations[control] = timer;
        timer.Tick += (_, _) =>
        {
            var t = (DateTimeOffset.UtcNow - start).TotalMilliseconds / durationMs;
            if (t >= 1)
            {
                timer.Stop();
                _panelAnimations.Remove(control);
                transform.Y = toY;
                completed?.Invoke();
                return;
            }

            var eased = 1 - Math.Pow(1 - t, 3);
            transform.Y = from + (toY - from) * eased;
        };
        timer.Start();
    }

    /// <summary>
    /// The spec's segmented control (visual spec §1.3): #3A3F42
    /// container, radius 10, height 36, padding 3; the selected
    /// segment is amber-filled with dark text.
    /// </summary>
    private sealed class SegmentedControl : Border
    {
        private readonly List<Button> _buttons = [];
        private readonly Action<int> _onSelect;
        private int _selected = -1;

        public SegmentedControl(IReadOnlyList<string> labels, Action<int> onSelect)
        {
            _onSelect = onSelect;
            Background = ReaderTheme.MenuControlBase;
            CornerRadius = new CornerRadius(10);
            Height = 36;
            Padding = new Thickness(3);
            var grid = new Grid();
            for (var i = 0; i < labels.Count; i++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                var index = i;
                var button = new Button
                {
                    Content = labels[i],
                    FontSize = 13,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(7),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                button.Click += (_, _) =>
                {
                    SetSelected(index);
                    _onSelect(index);
                };
                Grid.SetColumn(button, i);
                grid.Children.Add(button);
                _buttons.Add(button);
            }

            Child = grid;
        }

        public void SetLabels(IReadOnlyList<string> labels)
        {
            for (var i = 0; i < labels.Count && i < _buttons.Count; i++)
            {
                _buttons[i].Content = labels[i];
            }
        }

        public void SetSelected(int index)
        {
            if (index == _selected)
            {
                return;
            }

            _selected = index;
            for (var i = 0; i < _buttons.Count; i++)
            {
                var selected = i == index;
                _buttons[i].Background = selected ? ReaderTheme.MenuAccent : Brushes.Transparent;
                _buttons[i].Foreground = selected ? ReaderTheme.MenuOnAccent : ReaderTheme.MenuInkSecondary;
            }
        }
    }
}
