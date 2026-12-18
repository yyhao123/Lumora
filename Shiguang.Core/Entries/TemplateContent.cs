using Shiguang.Core.Services;

namespace Shiguang.Core.Entries;

/// <summary>
/// Template content under the Markdown-unique model: templates
/// are Markdown. Built-ins ship as Markdown; user templates saved
/// before the switch (stored HTML) are converted when applied —
/// the template row itself is never rewritten behind the user's
/// back, and no template is lost.
/// </summary>
public static class TemplateContent
{
    /// <summary>Template content as Markdown, converting legacy stored HTML.</summary>
    public static string ToMarkdown(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        return content.TrimStart().StartsWith('<')
            ? EntryMarkdownExporter.ConvertBody(content)
            : content;
    }
}
