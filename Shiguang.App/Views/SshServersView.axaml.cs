using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// The SSH host-management surface (SSH MVP B2). One view, two hosts:
/// the mobile shell embeds it in its full-screen servers overlay, the
/// desktop shell in a dialog window (plan D6). All state and gating
/// live in SshServersViewModel; this class is pure view plumbing.
/// </summary>
public partial class SshServersView : UserControl
{
    public SshServersView()
    {
        InitializeComponent();
    }
}
