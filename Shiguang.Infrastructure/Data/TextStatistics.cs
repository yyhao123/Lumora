using System.Net;
using System.Text.RegularExpressions;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Plain-text statistics for stored diary content (HTML or legacy text).
/// Mirrors the counting rules used by <see cref="EditorDocumentService"/> so
/// the WordCount column the repository maintains matches what the editor
/// status bar displays. Public so the app layer can reuse
/// <see cref="ToPlainText"/> as the single stored-content → plain-text
/// conversion (the card action menu's 复制内容 uses it too) instead of
/// growing a second HTML-stripping implementation.
/// </summary>
public static partial class TextStatistics
{
    public static int CountWords(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return 0;
        }

        var compactText = WhitespaceRegex().Replace(ToPlainText(content), " ").Trim();
        return compactText.Length == 0 ? 0 : WordRegex().Matches(compactText).Count;
    }

    /// <summary>
    /// Converts stored diary content (HTML or legacy plain text) to readable
    /// plain text: block-level tags become line breaks, all other tags are
    /// dropped and entities decoded. Used for search indexing and snippets.
    /// </summary>
    public static string ToPlainText(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var withLineBreaks = HtmlLineBreakRegex().Replace(content, "\n");
        var plainText = HtmlTagRegex().Replace(withLineBreaks, " ");
        return WebUtility.HtmlDecode(plainText);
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
