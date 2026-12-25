using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// Directories + AI access management surface, shared by the mobile
/// 目录 segment and the desktop settings AI page. All state lives in
/// DirectoriesViewModel; this code-behind only builds the tree.
/// </summary>
public partial class DirectoriesView : UserControl
{
    public DirectoriesView()
    {
        InitializeComponent();
    }
}
