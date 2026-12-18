using System.Net;
using System.Text.RegularExpressions;
using Shiguang.Core.Entities;
using Shiguang.Core.Text;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Plain-text statistics for stored diary content (HTML or legacy text).
/// Word counting delegates to <see cref="WordCounter"/> — the one shared
/// rule — so the WordCount column the repository maintains matches what
/// the editor status bar displays. Public so the app layer can reuse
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

        return WordCounter.Count(ToPlainText(content));
    }

    /// <summary>
    /// Word count under the entry's stored format: Markdown
    /// markers never count as words (the canonical format since
    /// the Markdown-unique switch), legacy rich text strips HTML.
    /// </summary>
    public static int CountWords(string? content, EntryEditorMode editorMode)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return 0;
        }

        return WordCounter.Count(ToPlainText(content, editorMode));
    }

    /// <summary>Plain text under the entry's stored format (see <see cref="CountWords(string, EntryEditorMode)"/>).</summary>
    public static string ToPlainText(string? content, EntryEditorMode editorMode)
    {
        return editorMode == EntryEditorMode.Markdown
            ? MarkdownPlainText.Strip(content)
            : ToPlainText(content);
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

        // Attachment cards degrade exactly like images (Phase 2
        // package C): an <img> contributes no text at all, so the
        // whole card anchor — file name and size included — is
        // removed before stripping, keeping file names out of word
        // counts, the search index and snippets.
        //
        // Tables (phase 1): a row end is a line break and a cell
        // end is a tab, so adjacent cells' letter/digit runs never
        // glue together ("12"+"34" counts 2 words, not 1) and
        // snippets never粘连.
        var withoutCards = AttachmentCardRegex().Replace(content, " ");
        var withCellBreaks = HtmlTableCellEndRegex().Replace(withoutCards, "\t");
        var withLineBreaks = HtmlLineBreakRegex().Replace(withCellBreaks, "\n");
        var plainText = HtmlTagRegex().Replace(withLineBreaks, " ");
        return WebUtility.HtmlDecode(plainText);
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("<a\\b[^>]*class=\"shiguang-attachment\"[^>]*>.*?</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AttachmentCardRegex();

    [GeneratedRegex(@"<(br|/p|/div|/li|/h1|/h2|/h3|/blockquote|/pre|/tr|hr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlLineBreakRegex();

    [GeneratedRegex("</t[dh]>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlTableCellEndRegex();
}
