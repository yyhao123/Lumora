using System.Net;
using System.Text.RegularExpressions;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Plain-text statistics for stored diary content (HTML or legacy text).
/// Mirrors the counting rules used by <see cref="EditorDocumentService"/> so
/// the WordCount column the repository maintains matches what the editor
/// status bar displays.
/// </summary>
internal static partial class TextStatistics
{
    public static int CountWords(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return 0;
        }

        var withLineBreaks = HtmlLineBreakRegex().Replace(content, "\n");
        var plainText = HtmlTagRegex().Replace(withLineBreaks, " ");
        plainText = WebUtility.HtmlDecode(plainText);

        var compactText = WhitespaceRegex().Replace(plainText, " ").Trim();
        return compactText.Length == 0 ? 0 : WordRegex().Matches(compactText).Count;
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"<(br|/p|/div|/li|/h1|/h2|/h3|/blockquote|/pre|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLineBreakRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\S+")]
    private static partial Regex WordRegex();
}
