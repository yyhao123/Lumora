using Avalonia.Controls;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// 本地年报/月报 host plumbing: forwards the view-model's close
/// request to whichever shell hosts the surface (mobile overlay /
/// desktop window), the AccountingView pattern.
/// </summary>
public partial class LocalReportView : UserControl
{
    private LocalReportViewModel? _viewModel;

    public LocalReportView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    public event EventHandler? CloseRequested;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnViewModelCloseRequested;
        }

        _viewModel = DataContext as LocalReportViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnViewModelCloseRequested;
        }
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);
}
