using Avalonia.Controls;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

public partial class ReaderShelfView : UserControl
{
    // The mobile shell loads the shelf on each open, including the first one.
    public bool LoadOnBind { get; set; } = true;

    public ReaderShelfView()
    {
        InitializeComponent();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (LoadOnBind && DataContext is ReaderShelfViewModel viewModel)
        {
            _ = viewModel.LoadAsync();
        }
    }
}
