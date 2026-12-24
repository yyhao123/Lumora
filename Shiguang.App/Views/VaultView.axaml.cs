using Avalonia;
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
    /// <summary>Desktop main-window page hosting: the module rail
    /// is the navigation, so the header back button goes away
    /// （立即锁定 stays). Mobile overlay hosting keeps the back.</summary>
    public static readonly StyledProperty<bool> IsEmbeddedInDesktopShellProperty =
        AvaloniaProperty.Register<VaultView, bool>(nameof(IsEmbeddedInDesktopShell));

    public bool IsEmbeddedInDesktopShell
    {
        get => GetValue(IsEmbeddedInDesktopShellProperty);
        set => SetValue(IsEmbeddedInDesktopShellProperty, value);
    }

    public VaultView()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEmbeddedInDesktopShellProperty)
        {
            BackButton.IsVisible = !IsEmbeddedInDesktopShell;
        }
    }

    /// <summary>The header back button was tapped.</summary>
    public event EventHandler? CloseRequested;

    private void OnCloseClick(object? sender, RoutedEventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);
}
