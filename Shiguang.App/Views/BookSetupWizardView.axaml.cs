using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// The first-use book-creation wizard (C1): name the book, optionally
/// set its password. One view shared by both shells — the mobile shell
/// hosts it as a full-screen overlay, the desktop shell in a dialog.
/// All state lives in
/// <see cref="ViewModels.BookSetupWizardViewModel"/>; this control is
/// pure layout.
/// </summary>
public partial class BookSetupWizardView : UserControl
{
    public BookSetupWizardView()
    {
        InitializeComponent();
    }
}
