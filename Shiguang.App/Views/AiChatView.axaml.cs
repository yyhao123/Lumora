using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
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
        QuestionBox.KeyDown += OnQuestionKeyDown;
    }

    public event EventHandler? CloseRequested;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnViewModelCloseRequested;
            _viewModel.Messages.CollectionChanged -= OnMessagesChanged;
        }

        _viewModel = DataContext as AiChatViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnViewModelCloseRequested;
            _viewModel.Messages.CollectionChanged += OnMessagesChanged;
        }
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    // Chat flow: keep the newest bubble in view.
    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(
            () => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);

    private void OnQuestionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _viewModel is { } vm
            && vm.AskCommand.CanExecute(null))
        {
            e.Handled = true;
            _ = vm.AskCommand.ExecuteAsync(null);
        }
    }
}
