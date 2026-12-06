using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MobileMainView : UserControl
{
    private static readonly TimeSpan LongPressDuration = TimeSpan.FromMilliseconds(550);

    private MobileMainViewModel? _viewModel;
    private DispatcherTimer? _longPressTimer;
    private Button? _longPressCandidate;

    public MobileMainView()
    {
        InitializeComponent();
        AttachedToVisualTree += OnAttachedToVisualTree;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        // Same TopLevel registration as the desktop shell: the file picker
        // service (Insert Image in the editor) reaches the StorageProvider
        // through it. The registration lives on the shell itself, so it is
        // unaffected by the editor view being created lazily below.
        StorageProviderFilePickerService.TopLevel = TopLevel.GetTopLevel(this);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.Editor.PropertyChanged -= OnEditorSessionPropertyChanged;
            _viewModel.ScrollToMonthRequested -= OnScrollToMonthRequested;
            _viewModel.ScrollToTopRequested -= OnScrollToTopRequested;
        }

        _viewModel = DataContext as MobileMainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.Editor.PropertyChanged += OnEditorSessionPropertyChanged;
            _viewModel.ScrollToMonthRequested += OnScrollToMonthRequested;
            _viewModel.ScrollToTopRequested += OnScrollToTopRequested;

            // The editor page may already be open when a view-model is
            // attached; make sure the editor view exists in that case too.
            EnsureEditorView();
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
            EnsureEditorView();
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
            EditorHost.Content ??= new DiaryEditorView { DataContext = _viewModel.Editor.DiaryEditor, ShowMetaBar = false, ShowFormatBar = false, ShowHeaderBar = false };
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

    private void OnCardSheetOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source == sender)
        {
            _viewModel?.CardActions.CloseCardSheetCommand.Execute(null);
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

    // ---- Entry card long-press (opens the card action sheet) ----
    // The card is a Button whose click opens the entry, so the long-press
    // is timed manually: press starts a 550 ms timer, release / capture
    // loss (list scroll) cancels it. When the timer fires, the view-model
    // is told to swallow the click that the finger-lift is about to
    // produce, and the action sheet opens instead.

    private void OnEntryCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Button { DataContext: MobileEntryCardViewModel } button)
        {
            return;
        }

        CancelLongPress();
        _longPressCandidate = button;
        _longPressTimer = new DispatcherTimer { Interval = LongPressDuration };
        _longPressTimer.Tick += OnLongPressTimerTick;
        _longPressTimer.Start();
    }

    private void OnEntryCardPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        CancelLongPress();
    }

    private void OnEntryCardPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        CancelLongPress();
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        var button = _longPressCandidate;
        CancelLongPress();
        if (button?.DataContext is MobileEntryCardViewModel card && _viewModel is not null)
        {
            _viewModel.CardActions.SuppressNextCardOpen(card.EntryId);
            _viewModel.CardActions.OpenCardActionsCommand.Execute(card);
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

        _longPressCandidate = null;
    }
}
