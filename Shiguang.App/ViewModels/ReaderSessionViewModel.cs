using System.Diagnostics;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Reader;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Reader.Layout;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The reading session (design §3–§7): one open book, its layout
/// cache window (current chapter ±1), the incremental pagination
/// sessions feeding it, the anchor-based position, and the debounced
/// progress writer. The view owns the frame pump (a DispatcherTimer
/// calling <see cref="PumpPagination"/>) and the gestures; this VM
/// owns every fact.
///
/// Position truth is the ANCHOR (chapter index + character offset),
/// never a page number: the current page is a derived value
/// (layout.FindPageIndex(anchor)), which is what makes settings
/// changes land by re-finding the anchor in the new table (§3.5) and
/// theme changes keep the landing for free — the anchor does not
/// move and the table is provably identical (§7.2, determinism
/// test), so the derived page is the same page.
/// </summary>
public sealed class ReaderSessionViewModel : LocalizedViewModelBase
{
    private const string FontSizeKey = "reader.fontSize";
    private const string LineTierKey = "reader.lineSpacingTier";
    private const string ParagraphTierKey = "reader.paragraphSpacingTier";
    private const string MarginTierKey = "reader.marginTier";
    private const string ThemeKey = "reader.theme";
    private const string PageModeKey = "reader.pageMode";
    private const string BrightnessFollowKey = "reader.brightnessFollow";
    private const string BrightnessValueKey = "reader.brightnessValue";
    private const string AutoPlayTierKey = "reader.autoPlayTier";

    private readonly IReaderRepository _repository;
    private readonly IReaderLibraryService _library;
    private readonly ISettingsService _settings;
    private readonly IWindowBrightnessService _brightness;
    private readonly IKeepScreenOnService _keepScreenOn;
    private readonly IImmersiveModeService _immersive;
    private readonly ISecureClipboardService? _clipboard;
    private readonly ReaderProgressTracker _progressTracker;
    private readonly ChapterLayoutCache _layoutCache = new();
    private readonly Dictionary<int, PaginationSession> _sessions = [];
    private readonly Dictionary<int, string> _chapterTexts = [];
    private readonly ReaderAutoPlay _autoPlay = new();
    private int _tilingRepairCount;

    private ReaderBookRecord? _book;
    private IReadOnlyList<ReaderChapterRecord> _chapters = [];
    private int _chapterIndex;
    private int _charOffset;
    private long _scrollPositionRevision;
    private double _viewportWidth;
    private double _viewportHeight;
    private LayoutFingerprint? _activeFingerprint;
    private int _generation;
    private Stopwatch? _openStopwatch;
    private TimeSpan? _t1TextReady;
    private TimeSpan? _t2FirstPage;
    private TimeSpan? _t3ChapterComplete;
    private bool _settingsLoaded;
    private string? _statusKey;
    private object?[] _statusArgs = [];

    public ReaderSessionViewModel(
        IReaderRepository repository,
        IReaderLibraryService library,
        ISettingsService settings,
        IWindowBrightnessService brightness,
        IKeepScreenOnService keepScreenOn,
        IImmersiveModeService immersive,
        ISecureClipboardService? clipboard = null,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _brightness = brightness ?? throw new ArgumentNullException(nameof(brightness));
        _keepScreenOn = keepScreenOn ?? throw new ArgumentNullException(nameof(keepScreenOn));
        _immersive = immersive ?? throw new ArgumentNullException(nameof(immersive));
        // Optional so headless fixtures construct the session without
        // a clipboard; the app shell always injects the real one.
        _clipboard = clipboard;
        _progressTracker = new ReaderProgressTracker(repository);
    }

    /// <summary>Raised whenever anything the view renders may have changed.</summary>
    public event Action? StateChanged;

    /// <summary>A transient confirmation for the view to flash （已复制 / 已存为书摘） — the reader's own toast, shell-independent.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>Raised when the session ends (book closed) — shells close the page/window.</summary>
    public event Action? SessionClosed;

    // ------------------------------------------------------------ state

    public bool IsBookOpen => _book is not null;

    public string BookTitle => _book?.Title ?? string.Empty;

    public string BookAuthor => _book?.Author ?? string.Empty;

    public IReadOnlyList<ReaderChapterRecord> Chapters => _chapters;

    public int CurrentChapterIndex => _chapterIndex;

    public string CurrentChapterTitle =>
        _chapterIndex >= 0 && _chapterIndex < _chapters.Count ? _chapters[_chapterIndex].Title : string.Empty;

    public int CurrentCharOffset => _charOffset;

    public string? StatusMessage => _statusKey is null
        ? null
        : Localizer.GetFormatString(_statusKey, _statusArgs);

    private void SetStatus(string? key, params object?[] args)
    {
        _statusKey = key;
        _statusArgs = args;
    }

    protected override void OnLanguageChanged()
    {
        StateChanged?.Invoke();
        base.OnLanguageChanged();
    }

    public ReaderDisplaySettings DisplaySettings { get; private set; } = new();

    public string ThemeId { get; private set; } = ReaderTheme.DayId;

    public ReaderThemeTokens Tokens => ReaderTheme.Tokens(ThemeId);

    public ReaderPageMode PageMode { get; private set; } = ReaderPageMode.Slide;

    public bool IsMenuVisible { get; private set; }

    public bool IsSettingsOpen { get; private set; }

    public bool IsBookmarksOpen { get; private set; }

    public bool IsExcerptsOpen { get; private set; }

    public bool IsCatalogueOpen { get; private set; }

    public IReadOnlyList<ReaderBookmarkRecord> Bookmarks { get; private set; } = [];

    public IReadOnlyList<ReaderExcerptRecord> Excerpts { get; private set; } = [];

    /// <summary>
    /// The active text selection (B4), or null outside selection
    /// mode. Lives entirely in the chapter-offset anchor system;
    /// the view renders it as a draw-time overlay on the line table
    /// and never lets it touch layout.
    /// </summary>
    public ReaderSelectionRange? Selection { get; private set; }

    public bool IsSelecting => Selection is not null;

    /// <summary>
    /// A short-lived highlight shown after jumping back from an
    /// excerpt (B4): the excerpt's own span, rendered like a
    /// selection but with no handles and no menu. The view clears
    /// it on a timer (and any new press clears it immediately).
    /// </summary>
    public ReaderSelectionRange? TransientHighlight { get; private set; }

    public ReaderOpenTimings? LastOpenTimings { get; private set; }

    /// <summary>The layout to render for the current chapter (cache entry or the in-flight session's growing table).</summary>
    public ChapterLayout? CurrentLayout =>
        _sessions.TryGetValue(_chapterIndex, out var session)
            ? session.Layout
            : _activeFingerprint is { } fingerprint
                ? _layoutCache.TryGet(_chapterIndex, fingerprint, ThemeId)
                : null;

    public bool IsCurrentChapterComplete =>
        _activeFingerprint is { } fingerprint
        && _layoutCache.TryGet(_chapterIndex, fingerprint, ThemeId) is not null;

    /// <summary>The current page, derived from the anchor (see class remarks).</summary>
    public int CurrentPageIndex => CurrentLayout is { } layout ? layout.FindPageIndex(_charOffset) : 0;

    /// <summary>True when the produced pages already cover the anchor position.</summary>
    public bool IsCurrentPositionReady =>
        CurrentLayout is { Pages.Count: > 0 } layout
        && (_sessions.TryGetValue(_chapterIndex, out var session) && session.IsComplete
            || _charOffset <= layout.Pages[^1].EndOffset);

    /// <summary>Whole-book progress 0..1 for the menu's progress row.</summary>
    public double BookProgress
    {
        get
        {
            if (_chapters.Count == 0)
            {
                return 0;
            }

            var layout = CurrentLayout;
            var within = PageMode == ReaderPageMode.Scroll
                ? layout is { Lines.Count: > 0 }
                    ? Math.Clamp((layout.Lines[layout.FindLineIndex(_charOffset)].AbsoluteY + 1) / Math.Max(1, layout.TotalContentHeight), 0, 1)
                    : 0
                : layout is { Pages.Count: > 0 }
                    ? (CurrentPageIndex + 1.0) / layout.Pages.Count
                    : 0;
            return Math.Clamp((_chapterIndex + within) / _chapters.Count, 0, 1);
        }
    }

    public bool NeedsPaginationPump => _sessions.Values.Any(s => !s.IsComplete);

    /// <summary>
    /// How many completed chapter layouts so far carried the tiling
    /// repair flag (B2's recorded fallback: when a paragraph's line
    /// intervals fail the tiling assertion, the session falls back
    /// to cumulative assignment and flags the layout instead of the
    /// design draft's discard-and-repaginate, which could never
    /// self-heal — the same input re-paginates identically). The
    /// behaviour is unchanged in B3; what B3 adds is observability:
    /// every flagged completion is counted here and written to the
    /// diagnostics channel (CrashLog → startup.log, mirrored to
    /// Download/ShiguangLogs) so a device round can see whether the
    /// fallback ever fires in the wild. The corpus asserts it never
    /// fires on representative texts.
    /// </summary>
    public int TilingRepairCount => _tilingRepairCount;

    private void NoteLayoutCompleted(ChapterLayout layout)
    {
        if (!layout.TilingRepaired)
        {
            return;
        }

        _tilingRepairCount++;
        CrashLog.Step(
            $"reader-diagnostics: tiling repair flagged on chapter {layout.ChapterIndex} (session total {_tilingRepairCount})");
    }

    // ------------------------------------------------------------ auto-play (B3)

    public bool IsAutoPlayRunning => _autoPlay.IsRunning;

    public ReaderAutoPlayTier AutoPlayTier => _autoPlay.Tier;

    /// <summary>
    /// Starts auto-reading. Deliberately NOT persisted: auto-play is
    /// a per-sitting decision and never resumes by itself after a
    /// relaunch, a backgrounding or a book switch.
    /// </summary>
    public void StartAutoPlay()
    {
        if (!IsBookOpen || _autoPlay.IsRunning)
        {
            return;
        }

        _autoPlay.Start();
        RaiseStateChanged();
    }

    /// <summary>
    /// Stops auto-reading. Every stop path funnels here: any pointer
    /// press on the reading surface (the view observes it in the
    /// tunnel phase — a centre press then goes on to open the menu,
    /// per the plan's 点屏即停）, a navigation key, backgrounding,
    /// closing the book, reaching the end of the book.
    /// </summary>
    public void StopAutoPlay()
    {
        if (!_autoPlay.IsRunning)
        {
            return;
        }

        _autoPlay.Stop();
        RaiseStateChanged();
    }

    public async Task SetAutoPlayTierAsync(ReaderAutoPlayTier tier)
    {
        _autoPlay.SetTier(tier);
        await _settings.SetAsync(AutoPlayTierKey, (int)tier);
        RaiseStateChanged();
    }

    /// <summary>
    /// One tick of the view's auto-play clock: the pure machine
    /// decides WHEN (dwell elapsed / scroll step), this method
    /// decides WHETHER the book can honour it right now. While any
    /// layer is open the clock is not even fed — auto-play and the
    /// menu never coexist (opening the menu is itself a press, which
    /// stops the machine; this gate is the second lock).
    /// </summary>
    public ReaderAutoPlayAction AutoPlayTick(TimeSpan elapsed)
    {
        if (!_autoPlay.IsRunning || _book is null
            || IsMenuVisible || IsSettingsOpen || IsBookmarksOpen || IsCatalogueOpen
            || IsExcerptsOpen || IsSelecting)
        {
            return ReaderAutoPlayAction.None;
        }

        var signal = _autoPlay.Tick(elapsed);
        switch (signal.Kind)
        {
            case ReaderAutoPlaySignalKind.ScrollBy:
                return ReaderAutoPlayAction.Scroll(signal.ScrollDeltaY);
            case ReaderAutoPlaySignalKind.PageDue:
                if (GetAdjacentPage(1) is not null)
                {
                    return ReaderAutoPlayAction.TurnPage;
                }

                if (IsCurrentChapterComplete
                    && CurrentLayout is { Pages.Count: > 0 } layout
                    && CurrentPageIndex >= layout.Pages.Count - 1)
                {
                    // The chapter is fully laid out and this is its
                    // last page: the turn crosses the chapter edge.
                    if (HasAdjacentChapter(1))
                    {
                        return ReaderAutoPlayAction.NextChapter;
                    }

                    // The last page of the last chapter: auto-play
                    // ends with the book.
                    StopAutoPlay();
                    return ReaderAutoPlayAction.Stopped;
                }

                // The next page simply is not laid out yet — the
                // pump is behind; wait for a later tick.
                return ReaderAutoPlayAction.None;
            default:
                return ReaderAutoPlayAction.None;
        }
    }

    // ------------------------------------------------------------ brightness

    public bool BrightnessFollowSystem { get; private set; } = true;

    public double BrightnessValue { get; private set; } = 0.8;

    public bool SupportsWindowBrightness => _brightness.SupportsWindowBrightness;

    /// <summary>The slider is usable only with window-brightness support and follow-system off (visual spec §1.3, ruling 2026-12-07).</summary>
    public bool IsBrightnessSliderEnabled => SupportsWindowBrightness && !BrightnessFollowSystem;

    /// <summary>38% opacity while the slider is disabled by the follow state (visual spec §1.3).</summary>
    public double BrightnessSliderOpacity => IsBrightnessSliderEnabled ? 1.0 : 0.38;

    // ------------------------------------------------------------ open / close

    public async Task OpenBookAsync(Guid bookId)
    {
        _openStopwatch = Stopwatch.StartNew();
        _t1TextReady = _t2FirstPage = _t3ChapterComplete = null;
        LastOpenTimings = null;
        SetStatus(null);
        try
        {
            await LoadSettingsOnceAsync();
            var book = await _repository.GetBookAsync(bookId);
            if (book is null)
            {
                SetStatus("Reader.Error.Gone");
                SessionClosed?.Invoke();
                return;
            }

            _book = book;
            // A book always starts layer-free: reset every layer
            // flag the back walk consults, whatever state a previous
            // abnormal path left behind (close-out batch
            // ghost-layer audit). Auto-play likewise never carries
            // into a newly opened book (B3).
            IsMenuVisible = IsSettingsOpen = IsBookmarksOpen = IsExcerptsOpen = IsCatalogueOpen = false;
            Selection = null;
            TransientHighlight = null;
            _autoPlay.Stop();
            _chapters = await _repository.GetChaptersAsync(bookId);
            Bookmarks = await _repository.ListBookmarksAsync(bookId);
            Excerpts = await _repository.ListExcerptsAsync(bookId);

            // Restore: the stored anchor goes through B1's relocation
            // machinery whenever the text may have changed (pipeline
            // version mismatch). When the version matches, the texts
            // are identical by construction (a book's texts only ever
            // change through a pipeline re-run, which is exactly what
            // the version records), so the stored position IS the
            // relocation result and the whole-book text load the
            // relocator needs can be skipped.
            var progress = await _repository.GetProgressAsync(bookId);
            _chapterIndex = 0;
            _charOffset = 0;
            if (progress is not null && _chapters.Count > 0)
            {
                if (progress.PipelineVersion == TextPipeline.CurrentVersion)
                {
                    _chapterIndex = Math.Clamp(progress.ChapterIndex, 0, _chapters.Count - 1);
                    _charOffset = Math.Max(0, progress.CharOffset);
                }
                else
                {
                    var chapterTexts = new List<ReaderChapterText>(_chapters.Count);
                    foreach (var chapter in _chapters)
                    {
                        var text = await _library.ReadChapterTextAsync(bookId, chapter.Ordinal);
                        chapterTexts.Add(new ReaderChapterText(chapter.Title, text));
                    }

                    var stored = new ReaderAnchor(
                        progress.ChapterIndex, progress.CharOffset, progress.ChapterTitle,
                        progress.AnchorContext, progress.PipelineVersion);
                    var relocated = ReaderAnchorRelocator.Relocate(stored, chapterTexts, TextPipeline.CurrentVersion);
                    _chapterIndex = Math.Clamp(relocated.ChapterIndex, 0, _chapters.Count - 1);
                    _charOffset = Math.Max(0, relocated.CharOffset);
                }
            }

            await EnsureChapterTextAsync(_chapterIndex);
            _t1TextReady = _openStopwatch.Elapsed;

            _scrollPositionRevision++;
            _keepScreenOn.SetKeepScreenOn(true);
            _immersive.SetImmersive(true);
            ApplyBrightness();

            // The view may have reported its size before the book
            // was open (SetViewport stores it without acting); apply
            // it now so pagination can start. Idempotent — the view
            // also calls SetViewport after opening.
            if (_viewportWidth > 0 && _viewportHeight > 0)
            {
                var width = _viewportWidth;
                var height = _viewportHeight;
                _activeFingerprint = null;
                SetViewport(width, height);
            }

            StartPaginationIfReady();
            RaiseStateChanged();
        }
        catch (Exception ex)
        {
            SetStatus("Reader.Error.Open", ex.Message);
            SessionClosed?.Invoke();
        }
    }

    /// <summary>
    /// Closes the book back to the shelf. EVERY step is failure-
    /// isolated (B2 fix round 4): this method used to start with an
    /// unguarded `await _progressTracker.FlushAsync()`, so a progress
    /// write that threw — or never returned — blocked everything
    /// after it, including the SessionClosed the shell's
    /// IsReadingOpen flip hangs on, and the reader was trapped in
    /// the book. Saving progress must never be able to veto leaving:
    /// the flush, the layout-session disposal, the cache reset and
    /// the platform-seam restore each run in their own guard, the
    /// state reset always runs, and SessionClosed is raised from a
    /// finally. The CrashLog steps are the exit chain's markers
    /// (startup.log, mirrored into Downloads/ShiguangLogs): a device
    /// report can now name the exact segment that went silent.
    /// </summary>
    public async Task CloseBookAsync()
    {
        CrashLog.Step("reader-exit: CloseBookAsync entered");
        try
        {
            try
            {
                CrashLog.Step("reader-exit: progress flush started");
                await _progressTracker.FlushAsync();
                CrashLog.Step("reader-exit: progress flush completed");
            }
            catch (Exception ex)
            {
                CrashLog.Step($"reader-exit: progress flush FAILED (isolated, exit continues): {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                _generation++;
                DisposeSessions();
            }
            catch (Exception ex)
            {
                CrashLog.Step($"reader-exit: layout session disposal FAILED (isolated, exit continues): {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                _layoutCache.InvalidateAll();
            }
            catch (Exception ex)
            {
                CrashLog.Step($"reader-exit: layout cache reset FAILED (isolated, exit continues): {ex.GetType().Name}: {ex.Message}");
            }

            _chapterTexts.Clear();
            _book = null;
            _chapters = [];
            Bookmarks = [];
            Excerpts = [];
            Selection = null;
            TransientHighlight = null;
            IsMenuVisible = IsSettingsOpen = IsBookmarksOpen = IsExcerptsOpen = IsCatalogueOpen = false;
            _autoPlay.Stop();

            try
            {
                _keepScreenOn.SetKeepScreenOn(false);
                _immersive.SetImmersive(false);
                _brightness.SetBrightness(null);
            }
            catch (Exception ex)
            {
                CrashLog.Step($"reader-exit: platform seam restore FAILED (isolated, exit continues): {ex.GetType().Name}: {ex.Message}");
            }

            RaiseStateChanged();
        }
        finally
        {
            CrashLog.Step("reader-exit: SessionClosed raised");
            SessionClosed?.Invoke();
        }
    }

    /// <summary>Backgrounding is an immediate-write trigger (design §5.1) — and it stops auto-play (B3): a backgrounded reader never keeps turning pages unseen.</summary>
    public Task NotifyBackgroundedAsync()
    {
        StopAutoPlay();
        return _progressTracker.FlushAsync();
    }

    // ------------------------------------------------------------ viewport & pump

    /// <summary>
    /// Reports the reading surface's size. The view debounces resize
    /// bursts (150 ms, design §3.5); a real size change re-paginates
    /// the current chapter and lands by the anchor — the anchor does
    /// not move, the derived page does.
    /// </summary>
    public void SetViewport(double width, double height)
    {
        if (width <= 0 || height <= 0 || !IsBookOpen)
        {
            _viewportWidth = Math.Max(0, width);
            _viewportHeight = Math.Max(0, height);
            return;
        }

        var fingerprint = LayoutFingerprint.Capture(DisplaySettings.ToLayoutSettings(), width, height);
        _viewportWidth = width;
        _viewportHeight = height;
        if (fingerprint.Equals(_activeFingerprint))
        {
            return;
        }

        _activeFingerprint = fingerprint;
        InvalidateLayouts();
        StartPaginationIfReady();
        RaiseStateChanged();
    }

    /// <summary>
    /// Total layout-work budget for one pump tick. The tick runs on
    /// the UI thread (16 ms DispatcherTimer in the view); the budget
    /// caps the whole tick — not each session — so input and render
    /// keep breathing room between ticks (B2 fix batch, defects 1/4:
    /// the old shape advanced EVERY session by a full slice per tick,
    /// up to 3 × 8 ms of UI-thread work per 16 ms tick, and gave the
    /// neighbour chapters two thirds of it before the first screen
    /// was even readable).
    /// </summary>
    private static readonly TimeSpan PumpTickBudget = TimeSpan.FromMilliseconds(16);

    /// <summary>
    /// Advances in-flight pagination sessions (current chapter first).
    /// Until the current position is readable, the tick's budget goes
    /// to the current chapter alone — first screen first (design §3);
    /// neighbours paginate once the reader can see text, sharing the
    /// same per-tick budget cap.
    /// </summary>
    public void PumpPagination()
    {
        if (_sessions.Count == 0)
        {
            return;
        }

        var positionReady = IsCurrentPositionReady;
        var stopwatch = Stopwatch.StartNew();
        var changed = false;
        foreach (var chapterIndex in _sessions.Keys.OrderBy(i => Math.Abs(i - _chapterIndex)).ToList())
        {
            if (chapterIndex != _chapterIndex && !positionReady
                && _sessions.TryGetValue(_chapterIndex, out var current) && !current.IsComplete)
            {
                // First screen not readable yet and the current
                // chapter is still paginating: neighbours wait.
                continue;
            }

            var remaining = PumpTickBudget - stopwatch.Elapsed;
            if (changed && remaining <= TimeSpan.Zero)
            {
                break;
            }

            var session = _sessions[chapterIndex];
            var wasFirstPage = session.HasFirstPage;
            session.Advance(remaining > TimeSpan.Zero ? remaining : PaginationSession.SliceBudget);
            changed = true;
            if (chapterIndex == _chapterIndex)
            {
                if (!wasFirstPage && session.HasFirstPage && _t2FirstPage is null && _openStopwatch is not null)
                {
                    _t2FirstPage = _openStopwatch.Elapsed;
                }

                if (session.IsComplete && _t3ChapterComplete is null && _openStopwatch is not null)
                {
                    _t3ChapterComplete = _openStopwatch.Elapsed;
                    PublishTimings();
                }
            }

            if (session.IsComplete)
            {
                var layout = session.TakeLayout();
                _sessions.Remove(chapterIndex);
                session.Dispose();
                NoteLayoutCompleted(layout);
                if (_activeFingerprint is { } fingerprint)
                {
                    _layoutCache.Put(chapterIndex, layout, fingerprint, ThemeId);
                }
                else
                {
                    layout.Dispose();
                }
            }
        }

        if (changed)
        {
            RaiseStateChanged();
        }
    }

    private void PublishTimings()
    {
        if (_t1TextReady is { } t1 && _t3ChapterComplete is { } t3)
        {
            LastOpenTimings = new ReaderOpenTimings(t1, _t2FirstPage ?? t3, t3);
        }
    }

    // ------------------------------------------------------------ page turns

    /// <summary>
    /// The page a turn in <paramref name="direction"/> (+1 next /
    /// −1 previous) would land on, including across the chapter edge
    /// when the neighbour's layout is complete; null when no target
    /// exists yet (the control then rebounds / the tap path falls
    /// back to <see cref="GoToChapterAsync"/>).
    /// </summary>
    public (ChapterLayout Layout, int PageIndex)? GetAdjacentPage(int direction)
    {
        var layout = CurrentLayout;
        if (layout is null || layout.Pages.Count == 0)
        {
            return null;
        }

        var page = CurrentPageIndex;
        if (direction > 0)
        {
            if (page + 1 < layout.Pages.Count)
            {
                return (layout, page + 1);
            }

            if (_chapterIndex + 1 < _chapters.Count
                && GetCompletedLayout(_chapterIndex + 1) is { Pages.Count: > 0 } next)
            {
                return (next, 0);
            }
        }
        else if (direction < 0)
        {
            if (page > 0)
            {
                return (layout, page - 1);
            }

            if (_chapterIndex - 1 >= 0
                && GetCompletedLayout(_chapterIndex - 1) is { Pages.Count: > 0 } prev)
            {
                return (prev, prev.Pages.Count - 1);
            }
        }

        return null;
    }

    public bool HasAdjacentChapter(int direction) =>
        direction > 0 ? _chapterIndex + 1 < _chapters.Count : _chapterIndex - 1 >= 0;

    /// <summary>
    /// A committed turn (tap or finished drag) reports where it
    /// landed; the session adopts the position and enqueues the
    /// progress write (merge window; an immediate flush when the turn
    /// crossed a chapter edge — chapter change is an immediate
    /// trigger, design §5.1).
    /// </summary>
    public void OnTurnCommitted(ChapterLayout landedLayout, int landedPageIndex, bool keepSelection = false)
    {
        if (landedLayout.Pages.Count == 0)
        {
            return;
        }

        // A turn the reader did not make through the selection's own
        // edge-flip (a keyboard turn is the reachable one) abandons
        // any active selection: its span belongs to the page that
        // was left. The edge-flip passes keepSelection — the drag
        // continues on the page it flipped to.
        if (!keepSelection)
        {
            Selection = null;
        }

        var chapterChanged = landedLayout.ChapterIndex != _chapterIndex;
        _chapterIndex = landedLayout.ChapterIndex;
        _charOffset = landedLayout.Pages[Math.Clamp(landedPageIndex, 0, landedLayout.Pages.Count - 1)].StartOffset;
        if (chapterChanged)
        {
            _layoutCache.RetainWindow(_chapterIndex);
            _ = EnsureChapterTextAsync(_chapterIndex - 1);
            _ = EnsureChapterTextAsync(_chapterIndex + 1);
            EnqueueProgress();
            _ = _progressTracker.FlushAsync();
        }
        else
        {
            EnqueueProgress();
        }

        RaiseStateChanged();
    }

    /// <summary>
    /// Chapter navigation (menu buttons, catalogue, bookmarks, edge
    /// taps whose neighbour was not ready): loads the chapter,
    /// completes its layout if needed, lands at
    /// <paramref name="charOffset"/> and writes progress immediately.
    /// </summary>
    public async Task GoToChapterAsync(int chapterIndex, int charOffset = 0)
    {
        if (_book is null || _chapters.Count == 0)
        {
            return;
        }

        chapterIndex = Math.Clamp(chapterIndex, 0, _chapters.Count - 1);
        Selection = null;
        var generation = _generation;
        await EnsureChapterTextAsync(chapterIndex);
        if (generation != _generation || _book is null)
        {
            return;
        }

        _chapterIndex = chapterIndex;
        _charOffset = Math.Max(0, charOffset);
        _scrollPositionRevision++;
        _layoutCache.RetainWindow(chapterIndex);
        StartPaginationIfReady();
        CompleteCurrentChapterIfNeeded();
        EnqueueProgress();
        await _progressTracker.FlushAsync();
        RaiseStateChanged();
    }

    public Task NextChapterAsync() => GoToChapterAsync(_chapterIndex + 1);

    public Task PrevChapterAsync() => GoToChapterAsync(_chapterIndex - 1);

    /// <summary>
    /// Edge tap backwards at a chapter's first page: land on the
    /// previous chapter's LAST page (the reader is backing into it),
    /// completing that chapter's layout first so the last page exists.
    /// </summary>
    public async Task GoToChapterLandingLastPageAsync(int chapterIndex)
    {
        await GoToChapterAsync(chapterIndex, 0);
        if (GetCompletedLayout(_chapterIndex) is { Pages.Count: > 0 } layout)
        {
            _charOffset = layout.Pages[^1].StartOffset;
            EnqueueProgress();
            await _progressTracker.FlushAsync();
            RaiseStateChanged();
        }
    }

    /// <summary>Progress-row seek: a fraction of the whole book maps to a chapter start.</summary>
    public Task SeekToProgressAsync(double fraction)
    {
        if (_chapters.Count == 0)
        {
            return Task.CompletedTask;
        }

        var target = Math.Clamp((int)(Math.Clamp(fraction, 0, 1) * _chapters.Count), 0, _chapters.Count - 1);
        return GoToChapterAsync(target);
    }

    // ------------------------------------------------------------ scroll mode

    /// <summary>
    /// Bumped by every EXPLICIT repositioning of the scroll surface
    /// (book open, chapter jump, mode switch, any layout
    /// invalidation — settings / theme / viewport): the view answers
    /// a bump with an absolute re-anchor to the anchor line. Scroll
    /// adoption (<see cref="NotifyScrolled"/>) deliberately does NOT
    /// bump it — a window slide caused by adoption is compensated
    /// continuously instead, so the visible lines never move.
    /// </summary>
    public long ScrollPositionRevision => _scrollPositionRevision;

    /// <summary>
    /// The chapters the seamless scroll stream presents right now
    /// (B3 fix batch): the current chapter (its layout may still be
    /// growing) plus each neighbour with a COMPLETED layout, as one
    /// contiguous run with the stream geometry over it. The next
    /// chapter is paginated by the ±1 prefetch long before the
    /// reader reaches it, so by the time the current chapter's tail
    /// is on screen its successor is already stacked below — no
    /// chapter-end stop, no button.
    /// </summary>
    public ReaderScrollPresentation? BuildScrollPresentation()
    {
        if (_book is null || _activeFingerprint is not { } fingerprint || CurrentLayout is null)
        {
            return null;
        }

        var chapters = new List<(int ChapterIndex, ChapterLayout Layout)>();
        var first = Math.Max(0, _chapterIndex - 1);
        var last = Math.Min(_chapters.Count - 1, _chapterIndex + 1);
        for (var i = first; i <= last; i++)
        {
            var layout = i == _chapterIndex ? CurrentLayout : GetCompletedLayout(i);
            if (layout is not null)
            {
                chapters.Add((i, layout));
            }
        }

        if (chapters.Count == 0)
        {
            return null;
        }

        var settings = fingerprint.Settings;
        var stream = ReaderScrollStream.Build(
            chapters.Select(c => (c.ChapterIndex, c.Layout.TotalContentHeight)).ToList(),
            settings.MarginTop,
            settings.MarginBottom);
        return new ReaderScrollPresentation(stream, chapters);
    }

    /// <summary>True when the presented stream already reaches the book's final chapter (auto-scroll's stop condition at the bottom).</summary>
    public bool ScrollStreamEndsAtBookEnd =>
        _chapters.Count > 0
        && BuildScrollPresentation() is { } presentation
        && presentation.Stream.TopChapter == _chapters.Count - 1;

    /// <summary>The scroll offset that shows the anchor line at the top (mode switch / restore), in stream stack coordinates.</summary>
    public double GetScrollOffsetForAnchor()
    {
        var layout = CurrentLayout;
        if (layout is null || layout.Lines.Count == 0)
        {
            return 0;
        }

        var line = layout.Lines[layout.FindLineIndex(_charOffset)];
        return BuildScrollPresentation() is { } presentation && presentation.Stream.Contains(_chapterIndex)
            ? presentation.Stream.LineStackY(_chapterIndex, line.AbsoluteY)
            : line.AbsoluteY;
    }

    /// <summary>
    /// Scroll sample (design §5.1): the anchor follows the top line;
    /// the write goes through the fallback-interval gate while
    /// scrolling continues.
    /// </summary>
    public void NotifyScrolled(double offsetY)
    {
        // While the current chapter is (re-)paginating — a settings
        // change or theme switch invalidated its layout — the scroll
        // surface's extent is a fraction of its final size, and the
        // offsets it reports are transient clamping artifacts (the
        // ScrollViewer clamping the old offset against the collapsed
        // extent), NOT the user's position. Adopting one rewrites
        // the anchor from that artifact and the reading position is
        // lost (B2 fix round 2, defect 4: stepping the font size
        // mid-chapter landed the reader on the chapter-end
        // connector). Samples count again once the layout completes;
        // the view re-anchors from the anchor at that moment.
        if (_sessions.ContainsKey(_chapterIndex))
        {
            return;
        }

        // The sample is a STREAM offset now (B3 fix batch): locate
        // the chapter whose content owns the viewport top, then the
        // line within it. While the separator below a chapter
        // crosses the top, that chapter still owns the position
        // (ReaderScrollStream.Locate) — the current chapter follows
        // the VISIBLE top line across the seam, in both directions.
        var presentation = BuildScrollPresentation();
        if (presentation is null)
        {
            return;
        }

        var (chapterIndex, localY) = presentation.Stream.Locate(offsetY);
        var layout = chapterIndex == _chapterIndex
            ? CurrentLayout
            : GetCompletedLayout(chapterIndex);
        if (layout is null || layout.Lines.Count == 0)
        {
            return;
        }

        var lineIndex = FindLineIndexAtY(layout, localY);
        var offset = layout.Lines[lineIndex].CharStart;
        var chapterChanged = chapterIndex != _chapterIndex;
        if (!chapterChanged && offset == _charOffset)
        {
            return;
        }

        _chapterIndex = chapterIndex;
        _charOffset = offset;
        if (chapterChanged)
        {
            // Adoption (the seamless crossing): the anchor is
            // re-based on the new chapter — its own character
            // offsets, never the old chapter's carried over — and
            // the side effects mirror a paged chapter-edge commit:
            // the ±1 window re-centres (prefetch starts on the new
            // neighbours, the far chapter's layout becomes
            // releasable) and progress writes immediately (chapter
            // change is an immediate trigger, §5.1). The scroll
            // POSITION is not touched: the view compensates the
            // window slide so the visible lines stay put.
            _layoutCache.RetainWindow(_chapterIndex);
            _ = EnsureChapterTextAsync(_chapterIndex - 1);
            _ = EnsureChapterTextAsync(_chapterIndex + 1);
            EnqueueProgress();
            _ = _progressTracker.FlushAsync();
        }
        else if (BuildProgressRecord() is { } record)
        {
            _progressTracker.EnqueueScrollSample(record);
        }

        RaiseStateChanged();
    }

    /// <summary>Scroll idle (600 ms stillness, judged by the view): the position writes now.</summary>
    public void NotifyScrollIdle()
    {
        EnqueueProgress();
        _ = _progressTracker.FlushAsync();
    }

    private static int FindLineIndexAtY(ChapterLayout layout, double offsetY)
    {
        int lo = 0, hi = layout.Lines.Count - 1, ans = 0;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (layout.Lines[mid].AbsoluteY <= offsetY)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (layout.Lines[ans].IsImagePlaceholder && ans + 1 < layout.Lines.Count)
        {
            ans++;
        }

        return ans;
    }

    // ------------------------------------------------------------ panels & settings

    public void ToggleMenu()
    {
        IsMenuVisible = !IsMenuVisible;
        if (!IsMenuVisible)
        {
            IsSettingsOpen = IsBookmarksOpen = IsExcerptsOpen = false;
        }

        RaiseStateChanged();
    }

    public void HideMenu()
    {
        if (IsMenuVisible || IsSettingsOpen || IsBookmarksOpen || IsExcerptsOpen)
        {
            IsMenuVisible = IsSettingsOpen = IsBookmarksOpen = IsExcerptsOpen = false;
            RaiseStateChanged();
        }
    }

    /// <summary>
    /// Closes the topmost open layer inside the reading page and
    /// reports whether there was one — the ONE layering rule shared
    /// by the desktop Esc key (ReaderView) and the mobile shell's
    /// system-back dispatch (B2 fix batch, defect 3): catalogue →
    /// settings → bookmarks → menu. When this returns false the
    /// caller owns the next step (for system back: closing the book
    /// itself); Esc deliberately goes no further.
    ///
    /// B4 adds two layers without disturbing the existing order for
    /// states that existed before it: an active text selection is
    /// the topmost thing there is (it floats above the page and
    /// captures the surface), so it clears first — with no selection
    /// active the walk is exactly the pre-B4 walk; the excerpts
    /// drawer joins the menu sheets between bookmarks and the menu
    /// itself, mirroring its sibling.
    /// </summary>
    public bool CloseTopmostLayer()
    {
        if (IsSelecting)
        {
            ClearSelection();
            return true;
        }

        if (IsCatalogueOpen)
        {
            CloseCatalogue();
            return true;
        }

        if (IsSettingsOpen)
        {
            CloseSettings();
            return true;
        }

        if (IsBookmarksOpen)
        {
            CloseBookmarks();
            return true;
        }

        if (IsExcerptsOpen)
        {
            CloseExcerpts();
            return true;
        }

        if (IsMenuVisible)
        {
            HideMenu();
            return true;
        }

        return false;
    }

    public void OpenSettings()
    {
        // The two menu sheets are alternatives on the same menu
        // row — only the last-opened one is ever presented (the
        // bookmarks panel sits above this one in the view's
        // z-order) — so opening one closes the other. Leaving both
        // flags set made the back walk spend a press closing the
        // covered, invisible sheet: a press with no visible effect
        // (close-out batch ghost-layer audit).
        IsSettingsOpen = true;
        IsBookmarksOpen = false;
        IsExcerptsOpen = false;
        RaiseStateChanged();
    }

    public void CloseSettings()
    {
        IsSettingsOpen = false;
        RaiseStateChanged();
    }

    public void OpenBookmarks()
    {
        // Mutual exclusion with the settings sheet — see
        // OpenSettings.
        IsBookmarksOpen = true;
        IsSettingsOpen = false;
        IsExcerptsOpen = false;
        RaiseStateChanged();
    }

    public void CloseBookmarks()
    {
        IsBookmarksOpen = false;
        RaiseStateChanged();
    }

    public void OpenExcerpts()
    {
        // Mutual exclusion with the other menu sheets — see
        // OpenSettings.
        IsExcerptsOpen = true;
        IsSettingsOpen = false;
        IsBookmarksOpen = false;
        RaiseStateChanged();
    }

    public void CloseExcerpts()
    {
        IsExcerptsOpen = false;
        RaiseStateChanged();
    }

    public void OpenCatalogue()
    {
        // The catalogue replaces the whole menu unit (full-screen),
        // so it clears the menu AND the menu's sheets. It used to
        // leave IsSettingsOpen / IsBookmarksOpen dangling: while the
        // catalogue covered the screen those flags claimed a sheet
        // was open that was nowhere visible, and once the catalogue
        // closed the back walk spent a press on the phantom sheet
        // before it could reach the book (close-out batch
        // ghost-layer audit).
        IsCatalogueOpen = true;
        IsMenuVisible = false;
        IsSettingsOpen = IsBookmarksOpen = IsExcerptsOpen = false;
        RaiseStateChanged();
    }

    public void CloseCatalogue()
    {
        IsCatalogueOpen = false;
        RaiseStateChanged();
    }

    public async Task JumpToChapterFromCatalogueAsync(int chapterIndex)
    {
        IsCatalogueOpen = false;
        await GoToChapterAsync(chapterIndex);
    }

    /// <summary>
    /// Night quick-toggle on the menu's function row: day/eye-care →
    /// night, night → day (the full three-theme choice lives in the
    /// settings panel's swatches).
    /// </summary>
    public Task ToggleNightAsync() =>
        SetThemeAsync(ThemeId == ReaderTheme.NightId ? ReaderTheme.DayId : ReaderTheme.NightId);

    public async Task SetThemeAsync(string themeId)
    {
        if (themeId == ThemeId)
        {
            return;
        }

        ThemeId = themeId;
        await _settings.SetAsync(ThemeKey, themeId);
        // Design §7.2: rebuild the drawables under the new ink through
        // the cache's single dispose path. The anchor does not move
        // and the new line table is identical (determinism test), so
        // the derived landing — page index, scroll Y — is preserved
        // WITHOUT being recomputed against different metrics: this
        // path never touches the position.
        InvalidateLayouts();
        StartPaginationIfReady();
        RaiseStateChanged();
    }

    public async Task ApplyDisplaySettingsAsync(ReaderDisplaySettings settings)
    {
        DisplaySettings = settings;
        await _settings.SetAsync(FontSizeKey, settings.FontSize);
        await _settings.SetAsync(LineTierKey, (int)settings.LineSpacingTier);
        await _settings.SetAsync(ParagraphTierKey, (int)settings.ParagraphSpacingTier);
        await _settings.SetAsync(MarginTierKey, (int)settings.MarginTier);
        if (_viewportWidth > 0 && _viewportHeight > 0)
        {
            // Settings change = re-pagination by anchor (design §3.5):
            // new fingerprint, new table, the anchor character is
            // re-found in it. The position itself never changes.
            _activeFingerprint = LayoutFingerprint.Capture(settings.ToLayoutSettings(), _viewportWidth, _viewportHeight);
        }

        InvalidateLayouts();
        StartPaginationIfReady();
        RaiseStateChanged();
    }

    public Task StepFontSizeAsync(int delta) =>
        ApplyDisplaySettingsAsync(DisplaySettings with
        {
            FontSize = Math.Clamp(
                DisplaySettings.FontSize + delta,
                ReaderDisplaySettings.MinFontSize,
                ReaderDisplaySettings.MaxFontSize),
        });

    public async Task SetPageModeAsync(ReaderPageMode mode)
    {
        if (mode == PageMode)
        {
            return;
        }

        // Mode inter-conversion is mediated by the character offset
        // (review ruling 4): the anchor stays, each view derives its
        // own presentation from the same line table.
        PageMode = mode;
        _scrollPositionRevision++;
        // Auto-play follows the mode switch (B3): the rhythm changes
        // (dwell ↔ continuous scroll), the run itself continues.
        _autoPlay.SetMode(mode);
        await _settings.SetAsync(PageModeKey, (int)mode);
        RaiseStateChanged();
    }

    public async Task SetBrightnessFollowAsync(bool follow)
    {
        BrightnessFollowSystem = follow;
        await _settings.SetAsync(BrightnessFollowKey, follow);
        ApplyBrightness();
        RaiseStateChanged();
    }

    public async Task SetBrightnessValueAsync(double value)
    {
        BrightnessValue = Math.Clamp(value, 0.05, 1.0);
        await _settings.SetAsync(BrightnessValueKey, BrightnessValue);
        ApplyBrightness();
        RaiseStateChanged();
    }

    private void ApplyBrightness()
    {
        // Follow-system state (design ruling 2026-12-07, visual spec
        // §1.3): the override clears and the slider is disabled —
        // leaving follow mode is the switch's job, never the slider's.
        _brightness.SetBrightness(BrightnessFollowSystem ? null : BrightnessValue);
    }

    // ------------------------------------------------------------ bookmarks

    public async Task AddBookmarkAsync()
    {
        if (_book is null || !_chapterTexts.TryGetValue(_chapterIndex, out var text))
        {
            return;
        }

        var anchor = ReaderAnchor.Capture(
            _chapterIndex, _charOffset, CurrentChapterTitle, text, TextPipeline.CurrentVersion);
        await _repository.SaveBookmarkAsync(new ReaderBookmarkRecord
        {
            Id = Guid.NewGuid(),
            BookId = _book.Id,
            ChapterIndex = anchor.ChapterIndex,
            ChapterTitle = anchor.ChapterTitle,
            CharOffset = anchor.CharOffset,
            AnchorContext = anchor.AnchorContext,
            PipelineVersion = anchor.PipelineVersion,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        Bookmarks = await _repository.ListBookmarksAsync(_book.Id);
        RaiseStateChanged();
    }

    public async Task DeleteBookmarkAsync(Guid bookmarkId)
    {
        if (_book is null)
        {
            return;
        }

        await _repository.DeleteBookmarkAsync(bookmarkId);
        Bookmarks = await _repository.ListBookmarksAsync(_book.Id);
        RaiseStateChanged();
    }

    public async Task JumpToBookmarkAsync(ReaderBookmarkRecord bookmark)
    {
        if (_book is null)
        {
            return;
        }

        IsBookmarksOpen = false;
        var offset = bookmark.CharOffset;
        if (bookmark.PipelineVersion != TextPipeline.CurrentVersion
            && bookmark.AnchorContext.Length > 0
            && bookmark.ChapterIndex >= 0 && bookmark.ChapterIndex < _chapters.Count
            && await _library.ReadChapterTextAsync(_book.Id, _chapters[bookmark.ChapterIndex].Ordinal) is { } text)
        {
            // Chapter-level relocation (the relocator's level 2):
            // the excerpt leads up to the anchor, so the landing is
            // hit + excerpt length, nearest hit to the old offset.
            offset = FindExcerptLanding(text, bookmark.AnchorContext, bookmark.CharOffset);
        }

        await GoToChapterAsync(bookmark.ChapterIndex, Math.Max(0, offset));
    }

    private static int FindExcerptLanding(string text, string excerpt, int oldOffset)
    {
        var best = -1;
        var from = 0;
        while (from <= text.Length - excerpt.Length)
        {
            var hit = text.IndexOf(excerpt, from, StringComparison.Ordinal);
            if (hit < 0)
            {
                break;
            }

            if (best < 0 || Math.Abs(hit + excerpt.Length - oldOffset) < Math.Abs(best + excerpt.Length - oldOffset))
            {
                best = hit;
            }

            from = hit + 1;
        }

        return best < 0 ? 0 : Math.Clamp(best + excerpt.Length, 0, text.Length);
    }

    // ------------------------------------------------------------ selection & excerpts (B4)

    /// <summary>
    /// A long-press landed at <paramref name="caretOffset"/> in
    /// <paramref name="chapterIndex"/>: the caret grows into its
    /// natural unit (ReaderSelectionUnit) and selection mode begins.
    /// Auto-play stops first (the press already stopped it at the
    /// view's tunnel observer; this is the second lock — selecting
    /// text on a moving page is not a thing).
    /// </summary>
    public void BeginSelectionAt(int chapterIndex, int caretOffset)
    {
        if (_book is null || chapterIndex < 0 || chapterIndex >= _chapters.Count
            || !_chapterTexts.TryGetValue(chapterIndex, out var text) || text.Length == 0)
        {
            return;
        }

        StopAutoPlay();
        TransientHighlight = null;
        var (start, end) = ReaderSelectionUnit.Expand(text, caretOffset);
        Selection = ReaderSelectionRange.Create(chapterIndex, start, end);
        RaiseStateChanged();
    }

    /// <summary>A handle drag (or any view-side adjustment) reports the selection's new span.</summary>
    public void UpdateSelection(ReaderSelectionRange selection)
    {
        if (_book is null || Selection is null || selection.ChapterIndex != Selection.ChapterIndex)
        {
            return;
        }

        Selection = selection;
        RaiseStateChanged();
    }

    public void ClearSelection()
    {
        if (Selection is null)
        {
            return;
        }

        Selection = null;
        RaiseStateChanged();
    }

    public void ClearTransientHighlight()
    {
        if (TransientHighlight is null)
        {
            return;
        }

        TransientHighlight = null;
        RaiseStateChanged();
    }

    /// <summary>The selected text itself, read from the chapter text the offsets index into.</summary>
    public string? GetSelectionText()
    {
        if (Selection is not { } selection || selection.IsEmpty
            || !_chapterTexts.TryGetValue(selection.ChapterIndex, out var text))
        {
            return null;
        }

        var start = Math.Clamp(selection.StartOffset, 0, text.Length);
        var end = Math.Clamp(selection.EndOffset, start, text.Length);
        return end > start ? text.Substring(start, end - start) : null;
    }

    /// <summary>复制： the selection goes to the system clipboard, selection mode ends, a toast confirms.</summary>
    public async Task CopySelectionAsync()
    {
        if (GetSelectionText() is not { } text)
        {
            return;
        }

        ClearSelection();
        if (_clipboard is not null)
        {
            await _clipboard.CopyTextAsync(text);
        }

        ToastRequested?.Invoke(Localizer.GetString("Reader.Toast.Copied"));
    }

    /// <summary>
    /// 存书摘： the selection is persisted with a verbatim snapshot
    /// of its text (schema v7), selection mode ends, a toast
    /// confirms. The snapshot — not the offsets — is the excerpt's
    /// durable value.
    /// </summary>
    public async Task SaveExcerptFromSelectionAsync()
    {
        if (_book is null || Selection is not { } selection || GetSelectionText() is not { } text)
        {
            return;
        }

        var chapterTitle = selection.ChapterIndex >= 0 && selection.ChapterIndex < _chapters.Count
            ? _chapters[selection.ChapterIndex].Title
            : string.Empty;
        await _repository.SaveExcerptAsync(new ReaderExcerptRecord
        {
            Id = Guid.NewGuid(),
            BookId = _book.Id,
            ChapterIndex = selection.ChapterIndex,
            StartOffset = selection.StartOffset,
            EndOffset = selection.EndOffset,
            ChapterTitle = chapterTitle,
            BookTitle = _book.Title,
            Text = text,
            PipelineVersion = TextPipeline.CurrentVersion,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        Excerpts = await _repository.ListExcerptsAsync(_book.Id);
        ClearSelection();
        ToastRequested?.Invoke(Localizer.GetString("Reader.Toast.Saved"));
    }

    public async Task DeleteExcerptAsync(Guid excerptId)
    {
        if (_book is null)
        {
            return;
        }

        await _repository.DeleteExcerptAsync(excerptId);
        Excerpts = await _repository.ListExcerptsAsync(_book.Id);
        RaiseStateChanged();
    }

    /// <summary>An excerpt row's copy button: the snapshot text, verbatim, to the clipboard.</summary>
    public async Task CopyExcerptAsync(ReaderExcerptRecord excerpt)
    {
        if (_clipboard is not null)
        {
            await _clipboard.CopyTextAsync(excerpt.Text);
        }

        ToastRequested?.Invoke(Localizer.GetString("Reader.Toast.Copied"));
    }

    /// <summary>
    /// An excerpt row tap: back to the passage it came from. The
    /// drawer closes, the session lands on the excerpt's span and
    /// the span flashes as the transient highlight. When the stored
    /// offsets were written against an older pipeline version they
    /// are NOT applied to the new text (the relocator's standing
    /// rule): the snapshot text is searched in the chapter instead,
    /// the hit nearest the old start wins, and the highlight covers
    /// the found span.
    /// </summary>
    public async Task JumpToExcerptAsync(ReaderExcerptRecord excerpt)
    {
        if (_book is null || excerpt.ChapterIndex < 0 || excerpt.ChapterIndex >= _chapters.Count)
        {
            return;
        }

        IsExcerptsOpen = false;
        var start = excerpt.StartOffset;
        var end = excerpt.EndOffset;
        if (excerpt.PipelineVersion != TextPipeline.CurrentVersion && excerpt.Text.Length > 0)
        {
            var text = await _library.ReadChapterTextAsync(_book.Id, _chapters[excerpt.ChapterIndex].Ordinal);
            var hit = FindSnapshotLanding(text, excerpt.Text, excerpt.StartOffset);
            if (hit >= 0)
            {
                start = hit;
                end = hit + excerpt.Text.Length;
            }
        }

        await GoToChapterAsync(excerpt.ChapterIndex, Math.Max(0, start));
        TransientHighlight = ReaderSelectionRange.Create(excerpt.ChapterIndex, start, Math.Max(start, end));
        RaiseStateChanged();
    }

    /// <summary>The occurrence of <paramref name="snapshot"/> nearest <paramref name="nearOffset"/>, or −1.</summary>
    private static int FindSnapshotLanding(string text, string snapshot, int nearOffset)
    {
        var best = -1;
        var from = 0;
        while (from <= text.Length - snapshot.Length)
        {
            var hit = text.IndexOf(snapshot, from, StringComparison.Ordinal);
            if (hit < 0)
            {
                break;
            }

            if (best < 0 || Math.Abs(hit - nearOffset) < Math.Abs(best - nearOffset))
            {
                best = hit;
            }

            from = hit + 1;
        }

        return best;
    }

    // ------------------------------------------------------------ internals

    private async Task LoadSettingsOnceAsync()
    {
        if (_settingsLoaded)
        {
            return;
        }

        _settingsLoaded = true;
        var fontSize = await _settings.GetAsync(FontSizeKey, ReaderDisplaySettings.DefaultFontSize);
        var lineTier = await _settings.GetAsync(LineTierKey, (int)ReaderSpacingTier.Comfortable);
        var paragraphTier = await _settings.GetAsync(ParagraphTierKey, (int)ReaderSpacingTier.Comfortable);
        var marginTier = await _settings.GetAsync(MarginTierKey, (int)ReaderSpacingTier.Comfortable);
        DisplaySettings = new ReaderDisplaySettings
        {
            FontSize = Math.Clamp(fontSize, ReaderDisplaySettings.MinFontSize, ReaderDisplaySettings.MaxFontSize),
            LineSpacingTier = (ReaderSpacingTier)Math.Clamp(lineTier, 0, 2),
            ParagraphSpacingTier = (ReaderSpacingTier)Math.Clamp(paragraphTier, 0, 2),
            MarginTier = (ReaderSpacingTier)Math.Clamp(marginTier, 0, 2),
        };
        ThemeId = await _settings.GetAsync(ThemeKey, ReaderTheme.DayId);
        var mode = await _settings.GetAsync(PageModeKey, (int)ReaderPageMode.Slide);
        PageMode = (ReaderPageMode)Math.Clamp(mode, 0, 2);
        var autoPlayTier = await _settings.GetAsync(AutoPlayTierKey, (int)ReaderAutoPlayTier.Medium);
        _autoPlay.SetTier((ReaderAutoPlayTier)Math.Clamp(autoPlayTier, 0, 2));
        _autoPlay.SetMode(PageMode);
        BrightnessFollowSystem = await _settings.GetAsync(BrightnessFollowKey, true);
        BrightnessValue = Math.Clamp(await _settings.GetAsync(BrightnessValueKey, 0.8), 0.05, 1.0);
    }

    private ChapterLayout? GetCompletedLayout(int chapterIndex) =>
        _activeFingerprint is { } fingerprint
            ? _layoutCache.TryGet(chapterIndex, fingerprint, ThemeId)
            : null;

    private async Task EnsureChapterTextAsync(int chapterIndex)
    {
        if (_book is null || chapterIndex < 0 || chapterIndex >= _chapters.Count)
        {
            return;
        }

        if (_chapterTexts.ContainsKey(chapterIndex))
        {
            return;
        }

        var text = await _library.ReadChapterTextAsync(_book.Id, _chapters[chapterIndex].Ordinal);
        _chapterTexts[chapterIndex] = text;

        // Text cache follows the same ±1 window as the layout cache
        // — around the CURRENT chapter. The chapter just loaded is
        // never evicted by its own load: GoToChapterAsync loads the
        // target BEFORE moving _chapterIndex to it, so for any jump
        // wider than one chapter the window (still keyed on the old
        // chapter) evicted the target text itself, no pagination
        // session was ever created for the target, and the reader
        // sat on "正在排版…" forever (B2 fix round 2, defect 3).
        foreach (var key in _chapterTexts.Keys
                     .Where(k => k != chapterIndex && Math.Abs(k - _chapterIndex) > 1)
                     .ToList())
        {
            _chapterTexts.Remove(key);
        }

        StartSessionIfNeeded(chapterIndex);
    }

    private void StartPaginationIfReady()
    {
        if (_book is null || _activeFingerprint is null)
        {
            return;
        }

        // The current chapter's text is ensured here too, not only
        // the neighbours': a state where the current chapter has no
        // text (the defect-3 eviction was one way to reach it) must
        // self-heal instead of leaving the pump with nothing to do.
        _ = EnsureChapterTextAsync(_chapterIndex);
        StartSessionIfNeeded(_chapterIndex);
        // Neighbour prefetch (review ruling 3): sessions for ±1
        // chapters paginate in the same pump, current chapter first.
        _ = EnsureChapterTextAsync(_chapterIndex - 1);
        _ = EnsureChapterTextAsync(_chapterIndex + 1);
    }

    private void StartSessionIfNeeded(int chapterIndex)
    {
        if (_activeFingerprint is not { } fingerprint
            || chapterIndex < 0 || chapterIndex >= _chapters.Count
            || _sessions.ContainsKey(chapterIndex)
            || _layoutCache.TryGet(chapterIndex, fingerprint, ThemeId) is not null
            || !_chapterTexts.TryGetValue(chapterIndex, out var text))
        {
            return;
        }

        var tokens = Tokens;
        _sessions[chapterIndex] = new PaginationSession(
            chapterIndex,
            text,
            fingerprint,
            tokens.Ink,
            tokens.PlaceholderInk,
            _chapters[chapterIndex].SubstantiveImageCount > 0);
    }

    /// <summary>
    /// Edge taps must always work (design §4.3): when the neighbour
    /// layout is still paginating, the chapter switch finishes it in
    /// generous slices instead of waiting for the pump.
    /// </summary>
    private void CompleteCurrentChapterIfNeeded()
    {
        if (_sessions.TryGetValue(_chapterIndex, out var session))
        {
            while (!session.Advance(TimeSpan.FromSeconds(2)))
            {
            }

            var layout = session.TakeLayout();
            _sessions.Remove(_chapterIndex);
            session.Dispose();
            NoteLayoutCompleted(layout);
            if (_activeFingerprint is { } fingerprint)
            {
                _layoutCache.Put(_chapterIndex, layout, fingerprint, ThemeId);
            }
            else
            {
                layout.Dispose();
            }
        }
    }

    private void InvalidateLayouts()
    {
        _generation++;
        _scrollPositionRevision++;
        DisposeSessions();
        _layoutCache.InvalidateAll();
    }

    private void DisposeSessions()
    {
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }

        _sessions.Clear();
    }

    private ReaderProgressRecord? BuildProgressRecord()
    {
        if (_book is null || !_chapterTexts.TryGetValue(_chapterIndex, out var text))
        {
            return null;
        }

        var anchor = ReaderAnchor.Capture(
            _chapterIndex, _charOffset, CurrentChapterTitle, text, TextPipeline.CurrentVersion);
        return new ReaderProgressRecord
        {
            BookId = _book.Id,
            ChapterIndex = anchor.ChapterIndex,
            ChapterTitle = anchor.ChapterTitle,
            CharOffset = anchor.CharOffset,
            AnchorContext = anchor.AnchorContext,
            PipelineVersion = anchor.PipelineVersion,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
    }

    private void EnqueueProgress()
    {
        if (BuildProgressRecord() is { } record)
        {
            _progressTracker.Enqueue(record);
        }
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(BookProgress));
        StateChanged?.Invoke();
    }
}
