namespace Shiguang.App.Views;

/// <summary>
/// The single switch that decides which Markdown surface both
/// shells route Markdown mode to. Vditor (the vendored wysiwyg
/// page) is the production Markdown surface on mobile and desktop
/// alike — the route the user settled on after the editor
/// research line closed.
///
/// <c>true</c> (the production default): Markdown mode opens the
/// Vditor page on both shells. Flip this one value to <c>false</c>
/// and both shells fall back to the native Avalonia surface — the
/// native pane, its bindings and its save path stay wired exactly
/// as before; nothing else needs to change. Rich-text mode never
/// consults this switch: it always uses the WebView shell.
/// </summary>
public static class MarkdownSurfaceSelection
{
    public static bool PreferVditor { get; set; } = true;
}
