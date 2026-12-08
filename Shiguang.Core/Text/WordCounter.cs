using System.Text;

namespace Shiguang.Core.Text;

/// <summary>
/// The single word-counting rule for the whole app (Word-style counting,
/// as used by Chinese writing tools):
/// <list type="bullet">
/// <item>each Han ideograph (and each kana / Hangul syllable) counts 1;</item>
/// <item>a run of other letters and/or digits (e.g. an English word, a
/// number) counts 1;</item>
/// <item>punctuation, symbols and whitespace count 0 and separate runs.</item>
/// </list>
/// Operates on plain text; callers strip markup first. Pure and shared by
/// the editor status, the stored <c>WordCount</c> column and statistics so
/// every surface reports the same number for the same entry.
/// </summary>
public static class WordCounter
{
    public static int Count(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return 0;
        }

        var count = 0;
        var inWordRun = false;
        foreach (var rune in plainText.EnumerateRunes())
        {
            if (IsPerCharacterScript(rune))
            {
                count++;
                inWordRun = false;
            }
            else if (Rune.IsLetter(rune) || Rune.IsDigit(rune))
            {
                if (!inWordRun)
                {
                    count++;
                    inWordRun = true;
                }
            }
            else
            {
                inWordRun = false;
            }
        }

        return count;
    }

    /// <summary>
    /// Scripts whose characters MS Word counts one by one instead of as
    /// whitespace-delimited words: Han ideographs (BMP + extension planes),
    /// hiragana, katakana and Hangul.
    /// </summary>
    private static bool IsPerCharacterScript(Rune rune)
    {
        var value = rune.Value;
        return value is
            (>= 0x1100 and <= 0x11FF)      // Hangul Jamo
            or (>= 0x3040 and <= 0x30FF)   // Hiragana + Katakana
            or (>= 0x3400 and <= 0x4DBF)   // Han Extension A
            or (>= 0x4E00 and <= 0x9FFF)   // Han unified ideographs
            or (>= 0xAC00 and <= 0xD7A3)   // Hangul syllables
            or (>= 0xF900 and <= 0xFAFF)   // Han compatibility ideographs
            or (>= 0xFF66 and <= 0xFF9D)   // Halfwidth katakana
            or (>= 0x20000 and <= 0x2A6DF) // Han Extension B
            or (>= 0x2A700 and <= 0x2B81F) // Han Extensions C + D
            or (>= 0x2B820 and <= 0x2CEAF) // Han Extensions E + F (partial)
            or (>= 0x2CEB0 and <= 0x2EBEF) // Han Extension F (rest)
            or (>= 0x30000 and <= 0x3134F); // Han Extensions G + H
    }
}
