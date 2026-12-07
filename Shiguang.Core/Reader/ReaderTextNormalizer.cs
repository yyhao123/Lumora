using System.Text;

namespace Shiguang.Core.Reader;

/// <summary>
/// Turns one chapter's raw lines (line-ending free, as decoded) into
/// the chapter's normalized text: paragraphs joined by single '\n',
/// paragraph-leading indentation stripped (readers render their own
/// indent), trailing whitespace dropped.
///
/// The paragraph strategy is the review's ruling 4.1, versioned as
/// part of the text pipeline: with hard-line-break merging ON, a line
/// joins the previous paragraph when the previous line does not end
/// with sentence-final punctuation and the line itself does not start
/// an indented paragraph — the shape of hard-wrapped archival text
/// (≈70-column Gutenberg files). With merging OFF every non-blank line
/// is its own paragraph (the modern web-novel shape). Blank lines
/// always break paragraphs in both modes.
/// </summary>
public static class ReaderTextNormalizer
{
    private static readonly HashSet<char> SentenceFinal =
        ['。', '！', '？', '…', '」', '』', '）', '”', '’', '.', '!', '?'];

    public static string BuildChapterText(IReadOnlyList<string> rawLines, bool mergeHardLineBreaks)
    {
        var paragraphs = new List<string>();
        var current = new StringBuilder();
        string lastContentLine = string.Empty;

        void FlushParagraph()
        {
            if (current.Length > 0)
            {
                paragraphs.Add(current.ToString());
                current.Clear();
            }
        }

        foreach (var rawLine in rawLines)
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0)
            {
                FlushParagraph();
                lastContentLine = string.Empty;
                continue;
            }

            var content = line.TrimStart(' ', '\t', '　');
            var indented = content.Length != line.Length;
            if (current.Length == 0)
            {
                current.Append(content);
            }
            else if (mergeHardLineBreaks && !indented && !EndsWithSentenceFinal(lastContentLine))
            {
                // Hard-wrap continuation: join without a break. Two
                // ASCII word characters at the seam take a space
                // (Latin text), CJK seams join directly.
                if (IsAsciiWordChar(current[^1]) && IsAsciiWordChar(content[0]))
                {
                    current.Append(' ');
                }

                current.Append(content);
            }
            else
            {
                FlushParagraph();
                current.Append(content);
            }

            lastContentLine = content;
        }

        FlushParagraph();
        return ReaderTextPurifier.Purify(string.Join('\n', paragraphs));
    }

    private static bool EndsWithSentenceFinal(string line)
    {
        return line.Length > 0 && SentenceFinal.Contains(line[^1]);
    }

    private static bool IsAsciiWordChar(char c)
    {
        return c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9');
    }
}
