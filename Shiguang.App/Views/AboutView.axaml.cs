using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Shiguang.App.Views;

public partial class AboutView : UserControl
{
    public AboutView()
    {
        InitializeComponent();
        var version = typeof(AboutView).Assembly.GetName().Version;
        VersionText.Text = version is null ? "Version —" : $"Version {version.ToString(3)}";
    }

    private void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        (TopLevel.GetTopLevel(this) as Window)?.Close();
    }
}
