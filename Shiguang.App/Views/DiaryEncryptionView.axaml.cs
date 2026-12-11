using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// The diary-encryption pages (Phase 3 B4): set / unlock / change
/// password / status, one view shared by both shells. All state lives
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
