using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;

namespace Shiguang.App.Views;

/// <summary>Build a mobile page on first use and retain its controls across navigation.</summary>
public sealed class DeferredPage : Decorator
{
    public IDataTemplate? PageTemplate { get; set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EnsurePage();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && this.IsAttachedToVisualTree())
        {
            EnsurePage();
        }
    }

    private void EnsurePage()
    {
        if (IsVisible && Child is null)
        {
            Child = PageTemplate?.Build(DataContext);
        }
    }
}
