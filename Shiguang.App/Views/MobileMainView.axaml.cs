using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Reader;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MobileMainView : UserControl
{
    private static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(550);

    private MobileMainViewModel? _viewModel;

    // Keyboard-slim mode （编辑页键盘态瘦身方案）: the editor page
    // tracks the greatest height it has ever been laid out at; when
    // the soft keyboard's adjustResize compression shrinks it below
    // KeyboardSlimThreshold of that maximum, the page slims (chip
    // row collapses; in Markdown mode the insert bar and the native
    // toolbar merge into one row) and restores when the height
    // comes back. A keyboard compresses 40–45%, far past the 25%
    // threshold; gesture-bar flicker (~5%) never triggers it.
    private const double KeyboardSlimThreshold = 0.75;
    private double _editorPageMaxHeight;
    private bool _keyboardSlim;

    private DispatcherTimer? _longPressTimer;
    private MobileEntryCardViewModel? _longPressCandidate;
    private MobileExcerptCardViewModel? _longPressExcerptCandidate;

    /// <summary>
    /// Whether the armed press is still a hold — the reader's
    /// candidacy rule (B4 fix round 2), reused as-is: the press
    /// dies on net travel, on accumulated path (rubbing, however
    /// small its net), or on an external cancel (the list scrolled
    /// under the press); death is final within the press, and the
    /// 550 ms tick asks the rule via TryFire instead of trusting
    /// its own timer. One instance serves both card kinds — a
    /// press arms exactly one candidacy.
    /// </summary>
    private readonly ReaderLongPressCandidate _pressCandidate = new();

    public MobileMainView()
    {
        _backDispatch = () =>
        {
            // The editor's keyboard insert panel is view state, the
            // topmost editor layer: back collapses it before the
            // shell walk can close the editor page itself.
            if (_openInsertPanel is not null && _viewModel is { Editor.IsEditorOpen: true })
            {
                CloseInsertPanel();
                return true;
            }

            return _viewModel?.HandleBackRequested() ?? false;
        };
        _onThisDayDispatch = () => _viewModel?.OpenOnThisDayFromNotification();
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DataContextChanged += OnDataContextChanged;
        EditorPageGrid.SizeChanged += OnEditorPageSizeChanged;

        // Card long-presses are observed here, at the shell level, not on
        // the card buttons: Button handles PointerPressed internally
        // (IsHandled = true while building its Click), so a handler
        // attached to the button itself — in XAML or otherwise — never
        // runs for a primary press. Tunnel routing sees the press on its
        // way down, before the button can swallow it, and
        // handledEventsToo keeps the observation independent of which
        // control in between marks the event handled. See
        // CardLongPressTarget for how a press is mapped back to a card.
        AddHandler(PointerPressedEvent, OnShellPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnShellPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnShellPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, OnShellPointerCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);

        // A press that lands on a still-moving list (inertia from
        // the previous fling) or that the user turns into a scroll
        // must never become a long-press, however still the finger
        // itself is: any descendant scroller's offset actually
        // changing under an armed press cancels the candidacy.
        // Extent/viewport-only changes (a refresh settling) carry
        // no offset delta and do not count as scrolling.
        AddHandler(ScrollViewer.ScrollChangedEvent, OnShellScrollChanged, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    // System back (Android gesture / button) reaches the shell
    // through ShellBackNavigation: the Android head's MainActivity
    // forwards it (OnBackPressed pre-API 33, its own AndroidX
    // OnBackPressedCallback on API 33+) and this dispatch is the ONE
    // consumer — MobileMainViewModel.HandleBackRequested walks the
    // overlay stack in z-order, and only a consumed press is
    // reported handled, so with nothing open the platform default
    // (leaving the app) still applies. The first fix round instead
    // subscribed TopLevel.BackRequested; on device that event never
    // arrived (B2 fix round 2, defect 1 — see ShellBackNavigation).
    private readonly Func<bool> _backDispatch;

    /// <summary>
    /// Notification taps reach the shell through NotificationDeepLink:
    /// the Android head's MainActivity forwards the "on this day"
    /// intent target, and this dispatch is the consumer — the same
    /// registration lifetime as the back dispatch above.
    /// </summary>
    private readonly Action _onThisDayDispatch;

    /// <summary>
    /// The shared VaultView's header back button: closing stays the
    /// shell's own CloseVaultCommand, so the overlay, the back-key
    /// chain and the FLAG_SECURE wiring keep exactly one path.
    /// </summary>
    private void OnVaultCloseRequested(object? sender, EventArgs e) =>
        _viewModel?.CloseVaultCommand.Execute(null);

    private void OnDiaryCardViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (sender is Control control && e.EffectiveViewport.Intersects(new Rect(control.Bounds.Size)))
        {
            RequestCardContent(control);
        }
    }

    private void OnDiaryCardContextChanged(object? sender, EventArgs e)
    {
        // Recycled cards may change context without moving in the viewport.
        if (sender is Control { IsLoaded: true } control)
        {
            RequestCardContent(control);
        }
    }

    private void RequestCardContent(Control control)
    {
        if (_viewModel is { ShowBookContent: true } shell && control.DataContext is MobileEntryCardViewModel card)
        {
            _ = shell.Diary.LoadCardThumbnailsAsync(card);
            // Snippet hydration rides the same viewport hook: cards
            // past the first screen arrive metadata-only.
            _ = shell.Diary.LoadCardSnippetAsync(card);
        }
    }

    private void OnEntryReadingCloseRequested(object? sender, EventArgs e) =>
        _viewModel?.CloseEntryReadingCommand.Execute(null);

    private void OnAccountingCloseRequested(object? sender, EventArgs e) =>
        _viewModel?.CloseAccountingCommand.Execute(null);

    private void OnReportCloseRequested(object? sender, EventArgs e) =>
        _viewModel?.CloseReportCommand.Execute(null);

    private void OnAiChatCloseRequested(object? sender, EventArgs e) =>
        _viewModel?.CloseAiChatCommand.Execute(null);

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // Same TopLevel registration as the desktop shell: the file picker
        // service (Insert Image in the editor) reaches the StorageProvider
        // through it. The registration lives on the shell itself, so it is
        // unaffected by the editor view being created lazily below.
        StorageProviderFilePickerService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelSecureClipboardService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelExternalLinkService.TopLevel = TopLevel.GetTopLevel(this);
        TopLevelFileOpenService.TopLevel = TopLevel.GetTopLevel(this);

        ShellBackNavigation.Register(_backDispatch);
        NotificationDeepLink.RegisterOnThisDay(_onThisDayDispatch);

        // Registration-side marker (B2 fix round 4): the fix3 early
        // log carried markers only for back presses ARRIVING, so it
        // could not separate "the handler was never registered" from
        // "registered but the press never arrived". This pair (with
        // MainActivity's registration markers and its OnResume
        // timeline) cuts that silence into segments.
        CrashLog.Step("shell-back: MobileMainView registered the back dispatch with ShellBackNavigation");
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ShellBackNavigation.Unregister(_backDispatch);
        NotificationDeepLink.UnregisterOnThisDay(_onThisDayDispatch);
        CrashLog.Step("shell-back: MobileMainView unregistered the back dispatch from ShellBackNavigation");
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.Editor.PropertyChanged -= OnEditorSessionPropertyChanged;
            _viewModel.Editor.DiaryEditor.PropertyChanged -= OnDiaryEditorPropertyChanged;
            _viewModel.PropertyChanged -= OnShellPropertyChanged;
            _viewModel.AppLock.PropertyChanged -= OnAppLockPropertyChanged;
            _viewModel.ScrollToMonthRequested -= OnScrollToMonthRequested;
            _viewModel.ScrollToTopRequested -= OnScrollToTopRequested;
        }

        _viewModel = DataContext as MobileMainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.Editor.PropertyChanged += OnEditorSessionPropertyChanged;
            _viewModel.Editor.DiaryEditor.PropertyChanged += OnDiaryEditorPropertyChanged;
            _viewModel.PropertyChanged += OnShellPropertyChanged;
            _viewModel.AppLock.PropertyChanged += OnAppLockPropertyChanged;
            _viewModel.ScrollToMonthRequested += OnScrollToMonthRequested;
            _viewModel.ScrollToTopRequested += OnScrollToTopRequested;

            // The editor page may already be open when a view-model is
            // attached; make sure the editor view exists in that case too.
            EnsureEditorView();

            // The lock may already be engaged by the time this view is
            // attached (startup initialization ran first): treat the
            // attachment as the lock screen being shown.
            if (_viewModel.AppLock.IsLocked)
            {
                _ = _viewModel.AppLock.OnLockScreenShownAsync();
            }
        }
    }

    private void OnAppLockPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The lock overlay becoming visible is the biometric
        // auto-prompt's trigger; the view-model spends at most one
        // automatic prompt per lock episode and falls back to the PIN
        // pad on any non-success, so this fire-and-forget is safe to
        // raise on every lock engagement.
        if (e.PropertyName == nameof(AppLockViewModel.IsLocked)
            && _viewModel is { AppLock.IsLocked: true })
        {
            _ = _viewModel.AppLock.OnLockScreenShownAsync();
        }
    }

    private void OnScrollToMonthRequested(object? sender, DateOnly date)
    {
        if (_viewModel is null)
        {
            return;
        }

        var month = _viewModel.Diary.DiaryMonths.FirstOrDefault(
            candidate => candidate.Year == date.Year && candidate.Month == date.Month);
        if (month is null)
        {
            return;
        }

        // Post at Loaded priority: the calendar / archive page has just
        // closed or switched, so let the diary tab finish its layout pass
        // before scrolling.
        Dispatcher.UIThread.Post(() => DiaryListBox.ScrollIntoView(month), DispatcherPriority.Loaded);
    }

    private void OnScrollToTopRequested(object? sender, EventArgs e)
    {
        // The diary stream is newest-first, so "back to today" is the top.
        if (_viewModel is { Diary.DiaryMonths.Count: > 0 })
        {
            var first = _viewModel.Diary.DiaryMonths[0];
            Dispatcher.UIThread.Post(() => DiaryListBox.ScrollIntoView(first), DispatcherPriority.Loaded);
        }
    }

    private void OnEditorSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileEditorSessionViewModel.IsEditorOpen))
        {
            MarkdownToolsToggle.IsChecked = false;
            EnsureEditorView();
        }
    }

    private void OnDiaryEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DiaryEditorViewModel.IsMarkdownMode))
        {
            MarkdownToolsToggle.IsChecked = false;
            ApplyKeyboardSlimState();
        }
    }

    private void OnEditorPageSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var height = e.NewSize.Height;
        if (height <= 0)
        {
            return;
        }

        if (height > _editorPageMaxHeight)
        {
            _editorPageMaxHeight = height;
        }

        var slim = _editorPageMaxHeight > 0
            && height < _editorPageMaxHeight * KeyboardSlimThreshold;
        if (slim != _keyboardSlim)
        {
            _keyboardSlim = slim;
            if (slim)
            {
                MarkdownToolsToggle.IsChecked = false;
            }

            ApplyKeyboardSlimState();
        }
    }

    /// <summary>
    /// Vditor keeps the meta chip row behind the tools button, but the
    /// insert bar (image / attachment / photo / …) rides above the soft
    /// keyboard automatically: whenever the keyboard is up (slim), the
    /// insert row shows without tapping "+". With the keyboard down the
    /// writing page stays clean and both rows are on demand via "+".
    /// Native Markdown merges its action bars when the window is short.
    /// </summary>
    private void ApplyKeyboardSlimState()
    {
        var slim = _keyboardSlim;
        var markdown = _viewModel?.Editor.DiaryEditor.IsMarkdownMode ?? false;
        var editorView = EditorHost.Content as DiaryEditorView;
        var vditor = markdown && editorView is { UseVditorMarkdownSurface: true };
        var toolsOpen = MarkdownToolsToggle.IsChecked == true;
        MarkdownToolsToggle.IsVisible = false;
        MarkdownToolsToggle.Content = toolsOpen ? "−" : "+";
        // meta chips live in the ⋮ bottom panel now, never a permanent row
        InsertBarBorder.Classes.Set("markdown-insert-tools", vditor);
        InsertBarBorder.IsVisible = vditor ? toolsOpen || slim : !slim || !markdown;
        MergedBarBorder.IsVisible = slim && markdown && !vditor;
        if (editorView is not null)
        {
            editorView.KeyboardSlim = slim;
            SyncMergedPreviewLabel(editorView);
        }
    }

    private void OnMarkdownToolsClick(object? sender, RoutedEventArgs e) => ApplyKeyboardSlimState();

    private string? _openInsertPanel;
    private void OnInsertPanelClick(object? sender, RoutedEventArgs e)
    {
        var tag = (sender as Control)?.Tag as string;
        _openInsertPanel = _openInsertPanel == tag ? null : tag;
        PanelPlus.IsVisible = _openInsertPanel == "plus";
        PanelAa.IsVisible = _openInsertPanel == "aa";
        PanelImage.IsVisible = _openInsertPanel == "image";
        PanelList.IsVisible = _openInsertPanel == "list";
        PanelPara.IsVisible = _openInsertPanel == "para";
        PanelTable.IsVisible = _openInsertPanel == "table";
        InsertPanelBorder.IsVisible = _openInsertPanel is not null;
    }

    private void CloseInsertPanel()
    {
        _openInsertPanel = null;
        InsertPanelBorder.IsVisible = false;
    }

    private void OnHideKeyboardClick(object? sender, RoutedEventArgs e) => CloseInsertPanel();

    private void SyncMergedPreviewLabel(DiaryEditorView editorView)
    {
        MergedPreviewLabel.Text = LocalizationService.Instance.GetString(
            editorView.IsNativeMdPreviewOn
                ? "Diary.Editor.Markdown.Edit"
                : "Diary.Editor.Markdown.Preview");
    }

    private void OnMergedFormatButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string action }
            && EditorHost.Content is DiaryEditorView editorView)
        {
            editorView.ApplyNativeMdToolbarAction(action);
            SyncMergedPreviewLabel(editorView);
        }
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileMainViewModel.IsEntryInfoOpen)
            && _viewModel is { IsEntryInfoOpen: true })
        {
            // The soft keyboard is a native window above every Avalonia
            // overlay, and the editor WebView holding text focus is what
            // keeps it alive (on device it covered the info page's lower
            // half). The shell view-model hides it natively through
            // ISoftKeyboardService; here the focus additionally moves to
            // the info page's back button so the WebView releases its
            // input focus and cannot pull the keyboard back up. Posted at
            // Loaded priority so the overlay is visible before focusing.
            Dispatcher.UIThread.Post(() => EntryInfoBackButton.Focus(), DispatcherPriority.Loaded);
        }
    }

    private void EnsureEditorView()
    {
        // DiaryEditorView is created lazily on first open: constructing it
        // builds the platform WebView (NativeWebView) adapter, and creating
        // that native control inside the collapsed editor overlay during
        // the first frame is the suspected cause of the Android launch
        // crash. The single instance is reused across open/close cycles, so
        // the DiaryEditorViewModel binding and the auto-save timer (started
        // by the view's constructor) behave exactly as before from the
        // first open onwards.
        if (_viewModel is { Editor.IsEditorOpen: true })
        {
            // ShowMetaBar=false: the desktop-width meta bar is replaced by
            // the mobile chip row + bottom sheets in MobileMainView.
            // ShowFormatBar=false: the desktop formatting toolbar is hidden
            // for a clean editing surface; the mobile insert bar at the
            // bottom of the editor page covers the insert actions.
            // ShowHeaderBar=false: the editor page top bar already shows
            // the date and save state; the view's header status row is
            // desktop chrome (tag hint / editor mode labels).
            // UseVditorMarkdownSurface: mobile Markdown routes
            // through the Vditor page while
            // MarkdownSurfaceSelection.PreferVditor holds; the
            // native surface stays wired as the fallback.
            EditorHost.Content ??= new DiaryEditorView { DataContext = _viewModel.Editor.DiaryEditor, ShowMetaBar = false, ShowFormatBar = false, ShowHeaderBar = false, UsePaperLayout = false, UseNativeMarkdownSurface = true, UseVditorMarkdownSurface = MarkdownSurfaceSelection.PreferVditor };
            // Reused single instance: re-push the appearance on
            // every open so a theme change made while the editor
            // was closed (or a push lost while hidden) is applied
            // before the user sees the page.
            (EditorHost.Content as DiaryEditorView)?.RefreshEditorAppearance();
            ApplyKeyboardSlimState();
        }
    }

    private void OnCalendarOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Only a press on the dim backdrop itself (not on the sheet panel,
        // which is a child) dismisses the sheet.
        if (e.Source == sender)
        {
            _viewModel?.CloseCalendarCommand.Execute(null);
        }
    }

    private void OnMetaSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.Editor.CloseMetaSheetCommand.Execute(null);
        }
    }

    private void OnTemplateSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.Editor.CloseTemplateSheetCommand.Execute(null);
        }
    }

    private void OnCardSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.CardActions.CloseCardSheetCommand.Execute(null);
        }
    }

    private void OnExcerptSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.Diary.ExcerptActions.CloseExcerptSheetCommand.Execute(null);
        }
    }

    private void OnCardTagPanelOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.CardActions.CloseCardTagPanelCommand.Execute(null);
        }
    }

    private void OnTagSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.Diary.CloseTagSheetCommand.Execute(null);
        }
    }

    private void OnMoreSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.CloseMoreSheetCommand.Execute(null);
        }
    }

    private void OnPinSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.AppLock.CancelPadCommand.Execute(null);
        }
    }

    private void OnInfoCategorySheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.EntryInfo.CloseCategorySheetCommand.Execute(null);
        }
    }

    private void OnInfoMoodSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.EntryInfo.CloseMoodSheetCommand.Execute(null);
        }
    }

    private void OnInfoWeatherSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.EntryInfo.CloseWeatherSheetCommand.Execute(null);
        }
    }

    private void OnInfoTagSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.EntryInfo.CloseTagSheetCommand.Execute(null);
        }
    }

    private void OnInfoAttachmentSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.EntryInfo.CloseAttachmentSheetCommand.Execute(null);
        }
    }

    // ---- Entry card long-press (opens the card action dialog) ----
    // The card is a Button whose click opens the entry, so the long-press
    // is timed manually from the shell-level pointer observation
    // registered in the constructor: a press inside a card arms a
    // candidacy (ReaderLongPressCandidate — the same rule the reader's
    // selection long-press settled on) and starts a 550 ms timer.
    // The candidacy is what decides, not the timer: the press stops
    // being a hold when the finger travels (net displacement), when
    // it accumulates path (a drag or a rub, however small its net),
    // when the list actually scrolls under it (offset change — a
    // press landing on a still-decelerating list, or the user
    // turning the press into a scroll), on release, or on capture
    // loss; death is final within the press, so a finger that
    // dragged and THEN rested never fires. A genuinely still hold
    // reaches the tick alive, the tick asks the candidacy via
    // TryFire, and only then is the view-model told to swallow the
    // click the finger-lift is about to produce and open the
    // action dialog instead.

    private void OnShellPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var card = CardLongPressTarget.FindCard(e.Source as Visual);
        var excerptCard = card is null ? CardLongPressTarget.FindExcerptCard(e.Source as Visual) : null;
        if (card is null && excerptCard is null)
        {
            return;
        }

        CancelLongPress();
        _longPressCandidate = card;
        _longPressExcerptCandidate = excerptCard;
        _pressCandidate.Press(e.GetPosition(this));
        _longPressTimer = new DispatcherTimer { Interval = LongPressDuration };
        _longPressTimer.Tick += OnLongPressTimerTick;
        _longPressTimer.Start();
    }

    private void OnShellPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_longPressCandidate is null && _longPressExcerptCandidate is null)
        {
            return;
        }

        if (!_pressCandidate.ObserveMove(e.GetPosition(this)))
        {
            CancelLongPress();
        }
    }

    private void OnShellScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_longPressCandidate is null && _longPressExcerptCandidate is null)
        {
            return;
        }

        // Only an actual offset change is scrolling; extent or
        // viewport changes from layout settling are not.
        if (e.OffsetDelta.X != 0 || e.OffsetDelta.Y != 0)
        {
            _pressCandidate.Cancel();
            CancelLongPress();
        }
    }

    private void OnShellPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        CancelLongPress();
    }

    private void OnShellPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelLongPress();
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        var card = _longPressCandidate;
        var excerptCard = _longPressExcerptCandidate;

        // The tick does not decide — the candidacy does. A press
        // that dragged, rubbed or scrolled is already dead here
        // (its handlers normally stop the timer first; this is the
        // same discipline the reader's tick follows).
        var fired = _pressCandidate.TryFire();
        CancelLongPress();
        if (!fired || _viewModel is null)
        {
            return;
        }

        if (card is not null)
        {
            _viewModel.CardActions.SuppressNextCardOpen(card.EntryId);
            _viewModel.CardActions.OpenCardActionsCommand.Execute(card);
        }
        else if (excerptCard is not null)
        {
            _viewModel.Diary.ExcerptActions.SuppressNextOpen(excerptCard.ExcerptId);
            _viewModel.Diary.ExcerptActions.OpenSheetCommand.Execute(excerptCard);
        }
    }

    private void CancelLongPress()
    {
        if (_longPressTimer is not null)
        {
            _longPressTimer.Stop();
            _longPressTimer.Tick -= OnLongPressTimerTick;
            _longPressTimer = null;
        }

        _pressCandidate.Cancel();
        _longPressCandidate = null;
        _longPressExcerptCandidate = null;
    }
}
