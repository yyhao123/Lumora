using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Shiguang.App.Views;

/// <summary>
/// The password-vault surface (five pages), extracted from the mobile
/// shell overlay so both shells host the same view: the mobile shell
/// in its full-screen overlay, the desktop shell in a dialog window
/// from the Tools menu — the SshServersView/ReaderShelfView pattern.
/// All state and gating live in VaultViewModel; this class is pure
/// view plumbing. The header back button raises
/// <see cref="CloseRequested"/> and each host decides what closing
/// means (mobile: close the overlay, keeping the back-key chain and
/// FLAG_SECURE wiring in MobileMainViewModel; desktop: close the
/// window).
/// </summary>
public partial class VaultView : UserControl
{
    public VaultView()
    {
        InitializeComponent();
    }

    /// <summary>The header back button was tapped.</summary>
    public event EventHandler? CloseRequested;

    private void OnCloseClick(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);
}
