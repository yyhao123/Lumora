namespace Shiguang.Core.Services;

/// <summary>
/// Renders Markdown source to an HTML fragment. One rendering
/// semantics serves every consumer: the editor's live preview, the
/// reading view, the Markdown → rich-text mode switch and export.
/// </summary>
public interface IMarkdownRenderService
{
    string RenderPreview(string markdown);
}
