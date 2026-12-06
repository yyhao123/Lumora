using Avalonia.Controls;

namespace Shiguang.App.Views;

/// <summary>
/// The About page （关于时光）. All state and behavior live in
/// AboutViewModel — version read at runtime, embedded offline content,
/// feedback email flow, placeholder rows — this code-behind only builds
/// the control tree; the page is hosted by the mobile shell (inside the
/// 我的 tab) and by a desktop dialog window.
/// </summary>
public partial class AboutView : UserControl
{
    public AboutView()
    {
        InitializeComponent();
    }
}
