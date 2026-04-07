using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

public sealed class PlainMarkdownRenderService : IMarkdownRenderService
{
    public string RenderPreview(string markdown)
    {
        // Placeholder keeps the editor Markdown-first without introducing a renderer too early.
        return markdown;
    }
}
