using Avalonia.Controls;
using Avalonia.Input;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
    }

    private void ArchiveTree_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        if (e.Source is not Control { DataContext: ArchiveNodeViewModel node })
        {
            return;
        }

        if (viewModel.OpenArchiveNodeCommand.CanExecute(node))
        {
            viewModel.OpenArchiveNodeCommand.Execute(node);
            e.Handled = true;
        }
    }
}
