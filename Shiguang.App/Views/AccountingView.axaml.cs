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
        // Wide = desktop three columns （左概览 / 中流水 / 右资产+目标）;
        // narrow = phone layout with asset/goal cards in the center
        // column instead of the right rail.
        var wide = e.NewSize.Width >= 900;
        LeftPanel.IsVisible = wide;
        RightPanel.IsVisible = wide;
        WealthCardsRow.IsVisible = !wide;
        BodyGrid.ColumnDefinitions = wide
            ? new ColumnDefinitions("220,*,320")
            : new ColumnDefinitions("0,*,0");
    }
}
