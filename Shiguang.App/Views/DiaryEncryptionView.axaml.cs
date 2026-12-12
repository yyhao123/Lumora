using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// The diary-book management page (C1): book card plus set / unlock /
/// change password / status sections, one view shared by both shells.
/// All state lives
/// in <see cref="ViewModels.DiaryEncryptionViewModel"/>; this control
/// is pure layout.
/// </summary>
public partial class DiaryEncryptionView : UserControl
{
    public DiaryEncryptionView()
    {
        InitializeComponent();
    }
}
