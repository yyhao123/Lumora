using Avalonia.Controls;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// AI 聊天问答 + 整理日记 host plumbing: forwards the view-model's close
/// request to whichever shell hosts the surface (mobile overlay /
/// desktop window), the LocalReportView pattern.
/// </summary>
public partial class AiChatView : UserControl
{
    private AiChatViewModel? _viewModel;

    public AiChatView()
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

        _viewModel = DataContext as AiChatViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnViewModelCloseRequested;
        }
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);
}
