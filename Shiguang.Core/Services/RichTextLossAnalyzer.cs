using System.Text.RegularExpressions;

namespace Shiguang.Core.Services;

/// <summary>One kind of formatting a rich-text → Markdown conversion cannot express.</summary>
public enum RichTextLossKind
{
    /// <summary>Underline (&lt;u&gt;/&lt;ins&gt;) — pasted HTML only; the editor never produced it.</summary>
    Underline,

    /// <summary>Inline style text colour / background / font size — pasted HTML only.</summary>
    InlineStyle,

    /// <summary>A list nested inside another list item; conversion flattens it.</summary>
    NestedList,

    /// <summary>Table cell alignment (align attribute / text-align style).</summary>
    TableAlignment,

    /// <summary>Merged table cells (colspan/rowspan).</summary>
    TableMergedCells,

    /// <summary>A table whose first row is not a header row; Markdown forces one.</summary>
    TableForcedHeader,
}

/// <summary>One measured loss: what kind, and how many places in this document.</summary>
public sealed record RichTextLoss(RichTextLossKind Kind, int Count);

/// <summary>
/// Measures what converting THIS document from stored rich-text
/// HTML to Markdown would actually simplify, so the UI can say
/// 「无损」 when that is true and name the real items when it is
/// not — instead of the old static worst-case warning that
/// trained users to confirm blindly (decision package §二/§五).
///
/// The analyzer must stay honest against
/// <see cref="EntryMarkdownExporter.ConvertBody"/>: headings
/// h1–h6, heading/quote inline formatting, code-block language,
/// image alt text and attachment hrefs (attachments/…) all
/// survive conversion and are therefore NOT reported. Only
/// constructs the converter genuinely drops are counted.
/// </summary>
public static partial class RichTextLossAnalyzer
{
    /// <summary>Empty when the conversion of this document is lossless.</summary>
    public static IReadOnlyList<RichTextLoss> Analyze(string? html)
    {
        if (string.IsNullOrWhiteSpace(html) || !html.TrimStart().StartsWith('<'))
        {
            return [];
        }

        var losses = new List<RichTextLoss>();

        Add(losses, RichTextLossKind.Underline, UnderlineRegex().Matches(html).Count);
        Add(losses, RichTextLossKind.InlineStyle, InlineStyleRegex().Matches(html).Count);
        Add(losses, RichTextLossKind.NestedList, CountNestedLists(html));
        Add(losses, RichTextLossKind.TableAlignment, TableAlignmentRegex().Matches(html).Count);
        Add(losses, RichTextLossKind.TableMergedCells, MergedCellRegex().Matches(html).Count);
        Add(losses, RichTextLossKind.TableForcedHeader, CountForcedHeaderTables(html));

        return losses;
    }

    private static void Add(List<RichTextLoss> losses, RichTextLossKind kind, int count)
    {
        if (count > 0)
        {
            losses.Add(new RichTextLoss(kind, count));
        }
    }

    /// <summary>
    /// A list start tag seen while another list is still open.
    /// Depth tracking over start/end tags; malformed HTML simply
    /// under-counts, never throws.
    /// </summary>
    private static int CountNestedLists(string html)
    {
        var depth = 0;
        var nested = 0;
        foreach (Match match in ListTagRegex().Matches(html))
        {
            if (match.Value.StartsWith("</", StringComparison.Ordinal))
            {
                depth = Math.Max(0, depth - 1);
            }
            else
            {
                if (depth > 0)
                {
                    nested++;
                }

                depth++;
            }
        }

        return nested;
    }

    /// <summary>
    /// Tables whose first row has no &lt;th&gt;: GFM pipe tables
    /// always carry a header row, so the first data row is
    /// promoted to header on conversion.
    /// </summary>
    private static int CountForcedHeaderTables(string html)
    {
        var count = 0;
        foreach (Match table in TableRegex().Matches(html))
        {
            var firstRow = TableRowRegex().Match(table.Groups["body"].Value);
            if (firstRow.Success && !HeaderCellRegex().IsMatch(firstRow.Groups["body"].Value))
            {
                count++;
            }
        }

        return count;
    }

    [GeneratedRegex(@"<(?:u|ins)\b", RegexOptions.IgnoreCase)]
    private static partial Regex UnderlineRegex();

    // style="…color…/font-size…/background…" or a <font> tag: the
    // pasted-HTML formatting family Markdown cannot express.
    // text-align inside table cells is counted separately below,
    // so it is deliberately not in this pattern.
    [GeneratedRegex(@"<font\b|style\s*=\s*""[^""]*(?:color|font-size|background)[^""]*""", RegexOptions.IgnoreCase)]
    private static partial Regex InlineStyleRegex();

    [GeneratedRegex(@"</?(?:ul|ol)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListTagRegex();

    [GeneratedRegex(@"<t[dh]\b[^>]*(?:align\s*=|style\s*=\s*""[^""]*text-align)", RegexOptions.IgnoreCase)]
    private static partial Regex TableAlignmentRegex();

    [GeneratedRegex(@"<t[dh]\b[^>]*(?:colspan|rowspan)\s*=\s*""?[2-9]", RegexOptions.IgnoreCase)]
    private static partial Regex MergedCellRegex();

    [GeneratedRegex(@"<table[^>]*>(?<body>.*?)</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableRegex();

    [GeneratedRegex(@"<tr[^>]*>(?<body>.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex(@"<th\b", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderCellRegex();
}
