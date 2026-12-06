using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MobileMainView : UserControl
{
    private MobileMainViewModel? _viewModel;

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
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.ScrollToDateRequested -= OnScrollToDateRequested;
        }

        _viewModel = DataContext as MobileMainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ScrollToDateRequested += OnScrollToDateRequested;

            // The editor page may already be open when a view-model is
            // attached; make sure the editor view exists in that case too.
            EnsureEditorView();
        }
    }

    private void OnScrollToDateRequested(object? sender, DateOnly date)
    {
        if (_viewModel is null)
        {
            return;
        }

        var day = _viewModel.DiaryDays.FirstOrDefault(candidate => candidate.Date == date);
        if (day is null)
        {
            return;
        }

        // Post at Loaded priority: the calendar sheet has just closed, so
        // let the diary tab finish its layout pass before scrolling.
        Dispatcher.UIThread.Post(() => DiaryListBox.ScrollIntoView(day), DispatcherPriority.Loaded);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileMainViewModel.IsEditorOpen))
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
        if (_viewModel is { IsEditorOpen: true })
        {
            // ShowMetaBar=false: the desktop-width meta bar is replaced by
            // the mobile chip row + bottom sheets in MobileMainView.
            EditorHost.Content ??= new DiaryEditorView { DataContext = _viewModel.DiaryEditor, ShowMetaBar = false };
        }
    }

    private void OnBackToTodayClick(object? sender, RoutedEventArgs e)
    {
        // The diary stream is newest-first, so "back to today" is the top.
        if (_viewModel is { DiaryDays.Count: > 0 })
        {
            DiaryListBox.ScrollIntoView(_viewModel.DiaryDays[0]);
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
            _viewModel?.CloseMetaSheetCommand.Execute(null);
        }
    }
}
