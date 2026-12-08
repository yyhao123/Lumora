using System.Text.RegularExpressions;

namespace Shiguang.App.Views;

/// <summary>
/// Pure text operators behind the native Markdown editing surface
/// (mobile fallback for the WebView live-render channel, MDLive
/// fallback ruling): list continuation on Enter, bracket/backtick
/// auto-pairing, and the toolbar's syntax insertions. Everything is
/// a pure function over (text, selection) so the editing rules are
/// unit-testable without a view; the view only applies the result.
/// The document model stays the whole Markdown source string, edited
/// in place — the same lossless source the WebView channel keeps.
/// </summary>
public static class MarkdownTextEditing
{
    private static readonly Regex TaskItem = new(
        @"^(\s*)([-*+])\s+\[( |x|X)\]\s+", RegexOptions.Compiled);
    private static readonly Regex BulletItem = new(
        @"^(\s*)([-*+])\s+", RegexOptions.Compiled);
    private static readonly Regex OrderedItem = new(
        @"^(\s*)(\d+)([.)])\s+", RegexOptions.Compiled);
    private static readonly Regex QuoteLine = new(
        @"^(\s*>\s?)", RegexOptions.Compiled);

    /// <summary>
    /// Handles Enter inside a list/quote line. Returns false when the
    /// caret's line is not a list or quote line (the caller lets the
    /// newline through untouched). When the item is empty, Enter
    /// exits the list: the marker is stripped from the current line
    /// and no newline is inserted. Otherwise a newline plus the
    /// continuation marker (next number for ordered lists, a fresh
    /// unchecked box for task lists) is inserted at the caret.
    /// </summary>
    public static bool TryHandleEnter(string text, int caret, out string newText, out int newCaret)
    {
        newText = text;
        newCaret = caret;
        caret = Math.Clamp(caret, 0, text.Length);
        var lineStart = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
        var lineEnd = text.IndexOf('\n', caret);
        if (lineEnd < 0)
        {
            lineEnd = text.Length;
        }

        var line = text[lineStart..lineEnd];

        string? continuation = null;
        var markerLength = 0;
        if (TaskItem.Match(line) is { Success: true } task)
        {
            markerLength = task.Length;
            continuation = $"{task.Groups[1].Value}{task.Groups[2].Value} [ ] ";
        }
        else if (OrderedItem.Match(line) is { Success: true } ordered
            && long.TryParse(ordered.Groups[2].Value, out var number))
        {
            markerLength = ordered.Length;
            continuation = $"{ordered.Groups[1].Value}{number + 1}{ordered.Groups[3].Value} ";
        }
        else if (BulletItem.Match(line) is { Success: true } bullet)
        {
            markerLength = bullet.Length;
            continuation = $"{bullet.Groups[1].Value}{bullet.Groups[2].Value} ";
        }
        else if (QuoteLine.Match(line) is { Success: true } quote)
        {
            markerLength = quote.Length;
            continuation = "> ";
        }

        if (continuation is null || caret < lineStart + markerLength)
        {
            return false;
        }

        var content = line[markerLength..];
        if (string.IsNullOrWhiteSpace(content))
        {
            // Enter on an empty item exits the list: drop the marker,
            // keep the caret on the (now plain) line, insert nothing.
            var indent = line[..(line.Length - line.TrimStart().Length)];
            newText = text[..lineStart] + indent + text[lineEnd..];
            newCaret = lineStart + indent.Length;
            return true;
        }

        newText = text[..caret] + "\n" + continuation + text[caret..];
        newCaret = caret + 1 + continuation.Length;
        return true;
    }

    /// <summary>
    /// Auto-pairs an opening bracket or a backtick. With a selection,
    /// the selection is wrapped; without one, the pair is inserted
    /// and the caret lands between the two characters. Returns false
    /// for characters that do not pair.
    /// </summary>
    public static bool TryAutoPair(
        string text, int selStart, int selEnd, char typed,
        out string newText, out int newSelStart, out int newSelEnd)
    {
        var close = typed switch
        {
            '(' => ')',
            '[' => ']',
            '`' => '`',
            _ => '\0',
        };
        newText = text;
        newSelStart = selStart;
        newSelEnd = selEnd;
        if (close == '\0')
        {
            return false;
        }

        selStart = Math.Clamp(selStart, 0, text.Length);
        selEnd = Math.Clamp(selEnd, selStart, text.Length);
        var selected = text[selStart..selEnd];
newText = text[..selStart] + typed + selected + close + text[selEnd..];
        newSelStart = selStart + 1;
        newSelEnd = selEnd + 1;
        return true;
    }

    /// <summary>
    /// Wraps the selection with an inline marker (bold/italic/code).
    /// With no selection the marker pair is inserted around
    /// <paramref name="placeholder"/>, which stays selected so typing
    /// replaces it.
    /// </summary>
    public static (string Text, int SelStart, int SelEnd) WrapInline(
        string text, int selStart, int selEnd, string marker, string placeholder)
    {
        selStart = Math.Clamp(selStart, 0, text.Length);
        selEnd = Math.Clamp(selEnd, selStart, text.Length);
        var inner = selEnd > selStart ? text[selStart..selEnd] : placeholder;
var newText = text[..selStart] + marker + inner + marker + text[selEnd..];
        return (newText, selStart + marker.Length, selStart + marker.Length + inner.Length);
    }

    /// <summary>
    /// Builds a Markdown link around the selection: the selection
    /// becomes the link text and the placeholder URL stays selected
    /// for overtyping. With no selection, placeholder text and URL
    /// are inserted and the text placeholder is selected.
    /// </summary>
    public static (string Text, int SelStart, int SelEnd) MakeLink(
        string text, int selStart, int selEnd, string textPlaceholder, string urlPlaceholder)
    {
        selStart = Math.Clamp(selStart, 0, text.Length);
        selEnd = Math.Clamp(selEnd, selStart, text.Length);
        if (selEnd > selStart)
        {
            var selected = text[selStart..selEnd];
var newText = text[..selStart] + "[" + selected + "](" + urlPlaceholder + ")" + text[selEnd..];
            var urlStart = selStart + selected.Length + 3;
            return (newText, urlStart, urlStart + urlPlaceholder.Length);
        }

        var inserted = $"[{textPlaceholder}]({urlPlaceholder})";
        var combined = text[..selStart] + inserted + text[selEnd..];
        return (combined, selStart + 1, selStart + 1 + textPlaceholder.Length);
    }

    public enum LinePrefixKind
    {
        Heading,
        Quote,
        Bullet,
    }

    /// <summary>
    /// Toggles a line-level prefix (heading / quote / bullet) on
    /// every line touched by the selection. Heading strips an
    /// existing ATX marker or applies "## "; quote and bullet toggle
    /// their marker per line (a line that already carries it loses
    /// it). The caret is kept on the first touched line, shifted by
    /// that line's prefix delta.
    /// </summary>
    public static (string Text, int Caret) ApplyLinePrefix(
        string text, int selStart, int selEnd, LinePrefixKind kind)
    {
        selStart = Math.Clamp(selStart, 0, text.Length);
        selEnd = Math.Clamp(selEnd, selStart, text.Length);
        var firstLineStart = selStart == 0 ? 0 : text.LastIndexOf('\n', selStart - 1) + 1;
        var lastLineEnd = text.IndexOf('\n', selEnd);
        if (lastLineEnd < 0)
        {
            lastLineEnd = text.Length;
        }

        var region = text[firstLineStart..lastLineEnd];
        var lines = region.Split('\n');
        var firstDelta = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var transformed = ToggleLinePrefix(lines[i], kind, out var delta);
            if (i == 0)
            {
                firstDelta = delta;
            }

            lines[i] = transformed;
        }

        var newRegion = string.Join('\n', lines);
        var newText = text[..firstLineStart] + newRegion + text[lastLineEnd..];
        var caret = Math.Clamp(selStart + firstDelta, firstLineStart, firstLineStart + newRegion.Length);
        return (newText, caret);
    }

    private static string ToggleLinePrefix(string line, LinePrefixKind kind, out int delta)
    {
        switch (kind)
        {
            case LinePrefixKind.Heading:
            {
                var match = Regex.Match(line, @"^(\s*)#{1,6}\s+");
                if (match.Success)
                {
                    delta = -(match.Length - match.Groups[1].Length);
                    return line[..match.Groups[1].Length] + line[match.Length..];
                }

                delta = 3;
                return "## " + line;
            }
            case LinePrefixKind.Quote:
            {
                var match = Regex.Match(line, @"^(\s*)>\s?");
                if (match.Success)
                {
                    delta = -(match.Length - match.Groups[1].Length);
                    return line[..match.Groups[1].Length] + line[match.Length..];
                }

                delta = 2;
                return "> " + line;
            }
            default:
            {
                var match = Regex.Match(line, @"^(\s*)[-*+]\s+");
                if (match.Success)
                {
                    delta = -(match.Length - match.Groups[1].Length);
                    return line[..match.Groups[1].Length] + line[match.Length..];
                }

                delta = 2;
                return "- " + line;
            }
        }
    }
}
