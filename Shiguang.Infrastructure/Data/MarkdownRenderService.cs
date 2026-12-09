using Markdig;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// The real <see cref="IMarkdownRenderService"/> (Phase 2 package D),
/// replacing the pass-through placeholder. Renders Markdown source to
/// an HTML fragment with Markdig's advanced extensions (tables,
/// strikethrough, task lists, auto-links, footnotes). The fragment is
/// what the live preview, the reading view and the Markdown →
/// rich-text mode switch all consume; callers wrap it in their own
/// document shell and theme. Raw inline HTML in the source is passed
/// through (Markdig's default), matching how the rich editor treats
/// stored HTML as trusted first-party content.
/// </summary>
public sealed class MarkdownRenderService : IMarkdownRenderService
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    public string RenderPreview(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        return Markdown.ToHtml(markdown, Pipeline);
    }
}
