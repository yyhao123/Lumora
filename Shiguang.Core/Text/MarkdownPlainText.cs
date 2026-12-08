using System.Text.RegularExpressions;

namespace Shiguang.Core.Text;

/// <summary>
/// Reduces Markdown source to readable plain text for word counting,
/// statistics and snippets (Phase 2 package D) — the Markdown sibling
/// of the HTML stripping the document service does for rich text.
/// Block markers (headings, quotes, list bullets, rules) and inline
/// markers (emphasis, code, links, images) are removed while the text
/// they wrap is kept; fenced code keeps its content. Deliberately
/// approximate: this feeds counts and previews, never storage.
/// </summary>
public static partial class MarkdownPlainText
{
    public static string Strip(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var text = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        text = ImageRegex().Replace(text, "$1");
        text = LinkRegex().Replace(text, "$1");
        text = HeadingRegex().Replace(text, "$1");
        text = QuoteRegex().Replace(text, "$1");
        text = ListMarkerRegex().Replace(text, "$1");
        text = EmphasisRegex().Replace(text, match =>
            match.Groups[2].Success ? match.Groups[2].Value
            : match.Groups[4].Success ? match.Groups[4].Value
            : match.Groups[5].Value);
        text = CodeFenceRegex().Replace(text, string.Empty);
        text = InlineCodeRegex().Replace(text, "$1");
        text = RuleRegex().Replace(text, string.Empty);
        return text.Trim();
    }

    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex ImageRegex();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"(?m)^\s{0,3}#{1,6}\s+(.*)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"(?m)^\s*>\s?(.*)$")]
    private static partial Regex QuoteRegex();

    [GeneratedRegex(@"(?m)^\s*(?:[-*+]|\d+\.)\s+(.*)$")]
    private static partial Regex ListMarkerRegex();

    [GeneratedRegex(@"(\*\*|__)(.+?)\1|(\*|_)(.+?)\3|~~(.+?)~~", RegexOptions.Singleline)]
    private static partial Regex EmphasisRegex();

    [GeneratedRegex(@"(?m)^\s*```.*$")]
    private static partial Regex CodeFenceRegex();

    [GeneratedRegex(@"`([^`]*)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"(?m)^\s*(?:-{3,}|\*{3,}|_{3,})\s*$")]
    private static partial Regex RuleRegex();
}
