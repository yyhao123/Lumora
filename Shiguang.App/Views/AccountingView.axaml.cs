using Avalonia;
using Avalonia.Controls;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// 记账 surface host plumbing: forwards the view-model's close
/// request and collapses the side columns on narrow (mobile)
/// widths, where statistics live in the center column instead.
/// </summary>
public partial class AccountingView : UserControl
{
    private AccountingViewModel? _viewModel;

    public AccountingView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;
    }

    public event EventHandler? CloseRequested;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnViewModelCloseRequested;
        }

        _viewModel = DataContext as AccountingViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnViewModelCloseRequested;
        }
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // Narrow (phone) header: drop the title text and tighten
        // paddings so back/month/eye/stats/export/quick-add all fit
        // one row at 390px instead of overlapping.
        var narrow = e.NewSize.Width < 640;
        TitleText.IsVisible = !narrow;
        var pad = narrow ? new Thickness(4, 4) : new Thickness(8, 4);
        HideButton.Padding = pad;
        StatsButton.Padding = pad;
        ExportButton.Padding = pad;

        var wide = e.NewSize.Width >= 900;
        LeftPanel.IsVisible = wide;
        RightPanel.IsVisible = wide;
        // The sync toggle lives in the left panel; on narrow shells
        // the center-column strip carries it instead.
        NarrowSyncPanel.IsVisible = !wide;
        BodyGrid.ColumnDefinitions = wide
            ? new ColumnDefinitions("220,*,300")
            : new ColumnDefinitions("0,*,0");
    }
}
