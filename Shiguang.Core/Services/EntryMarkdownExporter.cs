using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

/// <summary>
/// Builds a single-entry Markdown document (title, date / mood / weather /
/// tag header, then the body) for the mobile entry info page's export and
/// share actions. The body conversion is deliberately minimal: stored
/// content is HTML, and the converter covers the constructs the editor
/// produces — paragraphs, line breaks, headings, bold / italic /
/// strikethrough, ordered and unordered lists, quotes, code blocks,
/// inline code, links, dividers, images (kept as their stored
/// "attachments/…" relative reference) and tables (HTML
/// &lt;table&gt; → GFM pipe table, first row as header).
/// Legacy plain-text / markdown content (not starting with '&lt;')
/// passes through unchanged.
///
/// <see cref="ConvertBody"/> is also the rich-text → Markdown
/// conversion used by the editor's mode switch (Phase 2 package D).
/// Its degradation rules are the documented contract of that switch:
/// inline styles with no Markdown equivalent (underline, text color,
/// font size) are dropped keeping the text; nested lists are
/// flattened; tables convert to GFM pipe tables (first row as the
/// header row, cell pipes escaped, empty cells kept).
/// </summary>
public static partial class EntryMarkdownExporter
{
    public static string Build(DiaryEntry entry, IReadOnlyList<string> tagNames, IFuXLocalizer? localizer = null)
    {
        var text = localizer ?? LocalizationService.Instance;
        var builder = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(entry.Title) ? text.GetString("Export.Untitled") : entry.Title.Trim();
        builder.Append("# ").Append(title).Append("\n\n");

        var date = entry.DiaryDate;
        var culture = text.CurrentLanguage.GetCultureInfo();
        var weekday = culture.DateTimeFormat.GetAbbreviatedDayName(date.DayOfWeek);
        var dateText = text.GetFormatString("Format.Date", date.ToDateTime(TimeOnly.MinValue));
        builder.Append("- ").Append(text.GetString("Export.Date")).Append(dateText).Append(' ').Append(weekday).Append('\n');
        if (!string.IsNullOrWhiteSpace(entry.Mood))
        {
            builder.Append("- ").Append(text.GetString("Export.Mood")).Append(DisplayMeta(text, entry.Mood, DiaryMoods.ResourceKey)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(entry.Weather))
        {
            builder.Append("- ").Append(text.GetString("Export.Weather")).Append(DisplayMeta(text, entry.Weather, DiaryWeathers.ResourceKey)).Append('\n');
        }

        if (tagNames.Count > 0)
        {
            builder.Append("- ").Append(text.GetString("Export.Tags"))
                .Append(string.Join(text.GetString("Export.TagSeparator"), tagNames)).Append('\n');
        }

        builder.Append("\n---\n\n");
        // Markdown is the canonical format: its body is already
        // Markdown and is exported verbatim (even when it happens
        // to start with '<', e.g. an HTML block). Only legacy
        // rich-text bodies go through conversion.
        builder.Append(entry.EditorMode == EntryEditorMode.Markdown
            ? entry.Content.Trim()
            : ConvertBody(entry.Content, text));
        builder.Append('\n');
        return builder.ToString();
    }

    public static string ConvertBody(string? content, IFuXLocalizer? localizer = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var text = localizer ?? LocalizationService.Instance;
        var trimmed = content.Trim();
        if (!trimmed.StartsWith('<'))
        {
            // Legacy entries store plain text / markdown already.
            return trimmed;
        }

        var html = trimmed;

        // Code blocks first: their content must not be treated as markup.
        var preBlocks = new List<string>();
        html = PreBlockRegex().Replace(html, match =>
        {
            var inner = StripTags(match.Groups["body"].Value);
            var language = CodeLanguageRegex().Match(match.Value).Groups["lang"].Value;
            preBlocks.Add("```" + language + "\n" + WebUtility.HtmlDecode(inner).Trim() + "\n```");
            return $"\n\n{preBlocks.Count - 1}\n\n";
        });

        // Images: keep the stored relative source when present.
        html = ImageTagRegex().Replace(html, match =>
        {
            var tag = match.Value;
            var stored = ImageStoredSourceRegex().Match(tag).Groups["src"].Value;
            var source = stored.Length > 0 ? stored : ImageSourceRegex().Match(tag).Groups["src"].Value;
            var alt = ImageAltRegex().Match(tag).Groups["alt"].Value;
            var label = string.IsNullOrWhiteSpace(alt) ? text.GetString("Export.Image") : WebUtility.HtmlDecode(alt);
            return $"\n\n![{label}]({source})\n\n";
        });

        // Attachment cards (Phase 2 package C): degrade to a labelled
        // link with the file name as the placeholder text, mirroring
        // the image form. Runs before the generic link pass so the
        // card is not flattened into a bare [name (size)](href) link.
        html = AttachmentCardRegex().Replace(html, match =>
        {
            var name = StripTags(match.Groups["text"].Value).Trim();
            var sizeSuffix = CardSizeSuffixRegex().Match(name);
            if (sizeSuffix.Success)
            {
                name = name[..sizeSuffix.Index].Trim();
            }

            return $"\n\n[{text.GetFormatString("Export.Attachment", WebUtility.HtmlDecode(name))}]({match.Groups["href"].Value})\n\n";
        });

        // Ordered lists first: their items are numbered before the
        // generic list-item pass turns every remaining <li> into a
        // bullet. Nested lists flatten into the parent sequence.
        html = OrderedListRegex().Replace(html, match =>
        {
            var items = ListItemRegex().Matches(match.Groups["body"].Value);
            var lines = new StringBuilder();
            for (var i = 0; i < items.Count; i++)
            {
                lines.Append("\n").Append(i + 1).Append(". ").Append(items[i].Groups[1].Value);
            }

            return lines.Append('\n').ToString();
        });

        // Tables (phase 1): an HTML <table> becomes a GFM pipe
        // table — the first row is the header row (even with no
        // <th>), then a separator row; cell pipes are escaped and
        // empty cells keep their slot. Inline formatting inside a
        // cell converts with the same passes as body text. Runs
        // before those passes so they still apply inside cells.
        html = TableRegex().Replace(html, match => ConvertTable(match.Groups["body"].Value));

        // Stray cells outside a <table> (malformed foreign HTML)
        // keep the old degradation: pipe-separated text lines.
        html = TableCellEndRegex().Replace(html, " | ");
        html = TableRowEndRegex().Replace(html, "\n");

        html = HeadingRegex().Replace(html, match =>
        {
            var level = int.Parse(match.Groups["level"].Value);
            return $"\n\n{new string('#', level)} {ConvertInline(match.Groups["body"].Value)}\n\n";
        });

        html = LinkRegex().Replace(html, match =>
            $"[{StripTags(match.Groups["text"].Value).Trim()}]({match.Groups["href"].Value})");
        html = BoldRegex().Replace(html, "**$1**");
        html = ItalicRegex().Replace(html, "*$1*");
        html = StrikeRegex().Replace(html, "~~$1~~");
        html = InlineCodeRegex().Replace(html, "`$1`");
        html = ListItemRegex().Replace(html, "\n- $1");
        html = DividerRegex().Replace(html, "\n\n---\n\n");
        html = BlockquoteRegex().Replace(html, match =>
            "\n\n> " + ConvertInline(match.Groups["body"].Value).Replace("\n", "\n> ") + "\n\n");
        html = LineBreakRegex().Replace(html, "\n");
        html = BlockEndRegex().Replace(html, "\n\n");

        var decoded = WebUtility.HtmlDecode(StripTags(html));
        decoded = MultiNewlineRegex().Replace(decoded, "\n\n").Trim();

        // Restore the fenced code blocks extracted above.
        for (var i = 0; i < preBlocks.Count; i++)
        {
            decoded = decoded.Replace($"{i}", preBlocks[i]);
        }

        return decoded;
    }

    /// <summary>
    /// Inline formatting inside a heading / quote body: the same
    /// passes the main flow applies to body text, so **bold** in a
    /// heading survives instead of being stripped to plain text.
    /// </summary>
    private static string ConvertInline(string innerHtml)
    {
        var text = innerHtml;
        text = LinkRegex().Replace(text, match =>
            $"[{StripTags(match.Groups["text"].Value).Trim()}]({match.Groups["href"].Value})");
        text = BoldRegex().Replace(text, "**$1**");
        text = ItalicRegex().Replace(text, "*$1*");
        text = StrikeRegex().Replace(text, "~~$1~~");
        text = InlineCodeRegex().Replace(text, "`$1`");
        text = LineBreakRegex().Replace(text, "\n");
        text = BlockEndRegex().Replace(text, "\n");
        return WebUtility.HtmlDecode(StripTags(text)).Trim();
    }

    private static string ConvertTable(string tableBody)
    {
        var rows = new List<List<string>>();
        foreach (Match row in TableRowRegex().Matches(tableBody))
        {
            var cells = new List<string>();
            foreach (Match cell in TableCellRegex().Matches(row.Groups["body"].Value))
            {
                cells.Add(ConvertTableCell(cell.Groups["body"].Value));
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
            }
        }

        if (rows.Count == 0)
        {
            // No parsable rows (malformed table): keep the old
            // pipe-separated-text degradation for its content.
            var fallback = TableCellEndRegex().Replace(tableBody, " | ");
            return TableRowEndRegex().Replace(fallback, "\n");
        }

        var columnCount = rows.Max(row => row.Count);
        var lines = new StringBuilder();
        for (var i = 0; i < rows.Count; i++)
        {
            var cells = rows[i];
            while (cells.Count < columnCount)
            {
                cells.Add(string.Empty);
            }

            lines.Append("| ").Append(string.Join(" | ", cells.Take(columnCount))).Append(" |");
            if (i == 0)
            {
                lines.Append('\n').Append("| ")
                    .Append(string.Join(" | ", Enumerable.Repeat("---", columnCount)))
                    .Append(" |");
            }

            if (i < rows.Count - 1)
            {
                lines.Append('\n');
            }
        }

        return "\n\n" + lines + "\n\n";
    }

    /// <summary>
    /// One table cell's inner HTML → Markdown cell text: the same
    /// inline passes as body text, then line breaks become spaces,
    /// remaining tags drop, and a literal pipe is escaped so the
    /// cell never splits the row.
    /// </summary>
    private static string ConvertTableCell(string cellHtml)
    {
        var text = cellHtml;
        text = LinkRegex().Replace(text, match =>
            $"[{StripTags(match.Groups["text"].Value).Trim()}]({match.Groups["href"].Value})");
        text = BoldRegex().Replace(text, "**$1**");
        text = ItalicRegex().Replace(text, "*$1*");
        text = StrikeRegex().Replace(text, "~~$1~~");
        text = InlineCodeRegex().Replace(text, "`$1`");
        text = LineBreakRegex().Replace(text, " ");
        text = StripTags(text);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
        return text.Replace("|", "\\|", StringComparison.Ordinal).Trim();
    }

    private static string DisplayMeta(IFuXLocalizer localizer, string stored, Func<string?, string?> resourceKey)
    {
        var trimmed = stored.Trim();
        return resourceKey(trimmed) is { } key ? localizer.GetString(key) : trimmed;
    }

    private static string StripTags(string html)
    {
        return TagRegex().Replace(html, string.Empty);
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex("<pre[^>]*>(?<body>.*?)</pre>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PreBlockRegex();

    [GeneratedRegex("<img[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ImageTagRegex();

    [GeneratedRegex("<a\\b[^>]*class=\"shiguang-attachment\"[^>]*href=\"(?<href>[^\"]*)\"[^>]*>(?<text>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex AttachmentCardRegex();

    // The size suffix baked into a stored card's text: "（1.2 MB）"
    // (full-width or half-width parentheses, size-shaped content).
    [GeneratedRegex("\\s*[（(][0-9]+(?:\\.[0-9]+)?\\s*(?:B|KB|MB|GB)[）)]\\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CardSizeSuffixRegex();

    [GeneratedRegex("data-shiguang-src=\"(?<src>[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ImageStoredSourceRegex();

    [GeneratedRegex("alt=\"(?<alt>[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ImageAltRegex();

    [GeneratedRegex("class=\"[^\"]*language-(?<lang>[A-Za-z0-9#+._-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CodeLanguageRegex();

    [GeneratedRegex("(?<![-\\w])src=\"(?<src>[^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ImageSourceRegex();

    [GeneratedRegex("<h(?<level>[1-6])[^>]*>(?<body>.*?)</h\\k<level>>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex("<(?:strong|b)>(.*?)</(?:strong|b)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BoldRegex();

    [GeneratedRegex("<(?:em|i)>(.*?)</(?:em|i)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ItalicRegex();

    [GeneratedRegex("<ol[^>]*>(?<body>.*?)</ol>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex("<table[^>]*>(?<body>.*?)</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableRegex();

    [GeneratedRegex("<tr[^>]*>(?<body>.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex("<t[dh][^>]*>(?<body>.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableCellRegex();

    [GeneratedRegex("</t[dh]>", RegexOptions.IgnoreCase)]
    private static partial Regex TableCellEndRegex();

    [GeneratedRegex("</tr>", RegexOptions.IgnoreCase)]
    private static partial Regex TableRowEndRegex();

    [GeneratedRegex("<a[^>]*href=\"(?<href>[^\"]*)\"[^>]*>(?<text>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkRegex();

    [GeneratedRegex("<(?:s|del|strike)>(.*?)</(?:s|del|strike)>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StrikeRegex();

    [GeneratedRegex("<code>(.*?)</code>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex("<li[^>]*>(.*?)</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ListItemRegex();

    [GeneratedRegex("<hr[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex DividerRegex();

    [GeneratedRegex("<blockquote[^>]*>(?<body>.*?)</blockquote>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex BlockquoteRegex();

    [GeneratedRegex("<br[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreakRegex();

    [GeneratedRegex("</(?:p|div|ul|ol)>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEndRegex();

    [GeneratedRegex("\n{3,}")]
    private static partial Regex MultiNewlineRegex();
}
