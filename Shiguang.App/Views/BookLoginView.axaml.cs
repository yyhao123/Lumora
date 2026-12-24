using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Threading;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// Whole-book login page (C2). Enter in the password box submits —
/// the view-model's single-flight guard makes repeat Enter harmless
/// while the Argon2id derivation runs.
///
/// Layout recovery (2026-12-24 device bug): background auto-lock
/// presents this page while the app is backgrounded; on Android
/// resume the first frame can show the column arranged against a
/// stale/collapsed width (badge, password box and forgot card
/// scattered, password field reduced to its eye button) until a
/// tap forces a relayout. Whenever the page becomes effectively
/// visible again, is re-attached, or regains a real width, queue
/// one measure/arrange invalidation at Loaded priority so the
/// first presented frame is already laid out at the host width —
/// no tap needed. The XAML column is Stretch+MaxWidth for the
/// same reason (never shrink-to-fit).
/// </summary>
public partial class BookLoginView : UserControl
{
    private bool _relayoutQueued;
    private readonly List<Control> _watchedAncestors = [];

    public BookLoginView()
    {
        InitializeComponent();
        PasswordBox.KeyDown += OnPasswordKeyDown;
        AttachedToVisualTree += OnAttached;
        DetachedFromVisualTree += OnDetached;
        SizeChanged += OnSizeChanged;
    }

    // The mobile host toggles IsVisible on the overlay Grid that
    // contains this view (our own IsVisible never changes), so
    // watch every ancestor's IsVisible: gate presenting after a
    // background auto-lock is exactly an ancestor flip.
    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        foreach (var ancestor in this.GetVisualAncestors().OfType<Control>())
        {
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
            _watchedAncestors.Add(ancestor);
        }

        QueueRelayout();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        foreach (var ancestor in _watchedAncestors)
        {
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        }

        _watchedAncestors.Clear();
    }

    private void OnAncestorPropertyChanged(
        object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty && IsEffectivelyVisible)
        {
            QueueRelayout();
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // Surface regained a real width after backgrounding (the
        // stale frame was arranged at ~0): re-measure once the new
        // size has settled into the tree.
        if (e.PreviousSize.Width <= 1 && e.NewSize.Width > 1)
        {
            QueueRelayout();
        }
    }

    private void QueueRelayout()
    {
        if (_relayoutQueued)
        {
            return;
        }

        _relayoutQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _relayoutQueued = false;
            InvalidateMeasure();
            InvalidateArrange();
            InvalidateVisual();
        }, DispatcherPriority.Loaded);
    }

    private void OnPasswordKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is BookLoginViewModel viewModel)
        {
            e.Handled = true;
            viewModel.SubmitCommand.Execute(null);
        }
    }
}
