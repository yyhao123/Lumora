using System.Text.RegularExpressions;

namespace Shiguang.Core.Reader;

/// <summary>
/// The chapter-heading rule table, shared by the TXT scanner and the
/// EPUB section splitter so both formats yield the same chapters from
/// the same text. Rules are data (compiled patterns + guards) rather
/// than scattered conditionals so the corpus can grow new forms
/// without code archaeology (review R1: the table must be extensible —
/// the spike's 「○ as digit zero」 miss is the standing lesson).
///
/// A line is a heading only when a pattern matches AND the
/// false-positive guards pass. The guards exist because real prose
/// contains lines like 「第一部魔影剧，是要面向大众的……」 and
/// 「第七章第十七条是什么？」 — both match the naive prefix pattern
/// and both were mis-split by the spike pipeline on the user's real
/// 《黎明之剑》 (sample archive in the plan). The two sentences are
/// pinned in the regression corpus verbatim.
/// </summary>
public sealed class ChapterHeadingRules
{
    // Chinese numerals incl. ○/〇 (U+3007/U+4E28-style zero used in
    // 回目）, full-width digits, and the formal 大写 numerals （壹贰…).
    private const string Numerals = "0-9０-９零○〇一二三四五六七八九十百千万萬两兩壹贰叁肆伍陆柒捌玖拾佰仟";

    private static readonly Regex NumberedHeading = new(
        $@"^第\s*[{Numerals}]+\s*[回章節节卷集幕部篇]",
        RegexOptions.Compiled);

    private static readonly Regex SpecialHeading = new(
        @"^(序章|楔子|序言|前言|引子|序幕|尾声|尾聲|后记|後記|番外|附录|附錄|终章|終章|大结局)",
        RegexOptions.Compiled);

    private static readonly Regex EnglishHeading = new(
        @"^(CHAPTER|Chapter)\s+([0-9]+|[IVXLC]+)\b",
        RegexOptions.Compiled);

    /// <summary>Characters that mark a line as prose, not a title, when they appear in the title tail (CJK lines).</summary>
    private static readonly char[] ProsePunctuation = ['。', '！', '？', '；', '，', '、', '…'];

    public static ChapterHeadingRules Default { get; } = new();

    /// <summary>Maximum length of a heading line; longer lines are prose by definition here.</summary>
    public int MaxHeadingLength { get; init; } = 50;

    /// <summary>
    /// True when <paramref name="line"/> opens a chapter; the chapter's
    /// title is the whole trimmed line (heading lines stay in the text
    /// as the chapter's first line, matching the spike's model).
    /// </summary>
    public bool IsChapterHeading(string line, out string title)
    {
        title = string.Empty;
        var trimmed = line.Trim();
        if (trimmed.Length < 2 || trimmed.Length > MaxHeadingLength)
        {
            return false;
        }

        var numbered = NumberedHeading.Match(trimmed);
        if (numbered.Success)
        {
            if (!PassGuards(trimmed, numbered.Length))
            {
                return false;
            }

            title = trimmed;
            return true;
        }

        if (SpecialHeading.IsMatch(trimmed))
        {
            if (ContainsProsePunctuation(trimmed))
            {
                return false;
            }

            title = trimmed;
            return true;
        }

        if (EnglishHeading.IsMatch(trimmed))
        {
            title = trimmed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Guards on the part of the line AFTER the 「第X章」 prefix:
    /// a real title tail never contains sentence punctuation (a comma
    /// already gives it away as a sentence), and never starts with
    /// another 「第」 — 「第七章第十七条」 is a reference inside prose,
    /// not a title.
    /// </summary>
    private static bool PassGuards(string trimmed, int prefixLength)
    {
        var tail = trimmed[prefixLength..];
        if (tail.StartsWith('第'))
        {
            return false;
        }

        return !ContainsProsePunctuation(tail);
    }

    private static bool ContainsProsePunctuation(string text)
    {
        return text.IndexOfAny(ProsePunctuation) >= 0;
    }
}
