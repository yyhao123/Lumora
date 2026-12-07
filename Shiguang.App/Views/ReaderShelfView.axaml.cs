using Avalonia.Controls;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class ReaderShelfView : UserControl
{
    public ReaderShelfView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is ReaderShelfViewModel viewModel)
        {
            _ = viewModel.LoadAsync();
        }
    }
}
