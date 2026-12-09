using System.Text;
using Markdig;
using Markdig.Syntax;

namespace Shiguang.Infrastructure.Data;

public static class MarkdownMermaidRecovery
{
    private const string MermaidFence = "```mermaid";

    /// <summary>Recovers a complete flowchart wrapped in another code fence or pasted twice.</summary>
    public static string RecoverNestedFlowcharts(string markdown)
    {
        if (!markdown.Contains(MermaidFence, StringComparison.Ordinal))
        {
            return markdown;
        }

        StringBuilder? recovered = null;
        foreach (var block in Markdown.Parse(markdown).OfType<FencedCodeBlock>().Reverse())
        {
            if (block.ClosingFencedCharCount == 0 ||
                (!string.IsNullOrEmpty(block.Info) && !string.Equals(block.Info, "mermaid", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var text = block.Lines.ToString();
            var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var snippet = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
            var drawing = RecoverFlowchart(snippet);
            if (drawing is null)
            {
                continue;
            }

            recovered ??= new StringBuilder(markdown);
            recovered.Remove(block.Span.Start, block.Span.Length);
            recovered.Insert(block.Span.Start, MermaidFence + newline + drawing.Replace("\n", newline) + newline + "```");
        }

        return recovered?.ToString() ?? markdown;
    }

    private static string? RecoverFlowchart(string snippet)
    {
        const string opening = MermaidFence + "\n";
        const string closing = "\n```";
        if (!snippet.StartsWith(opening, StringComparison.Ordinal))
        {
            return null;
        }

        var copies = snippet[opening.Length..].Split("\n" + opening, StringSplitOptions.TrimEntries);
        if (copies.Length is not (1 or 2))
        {
            return null;
        }

        var last = copies[^1];
        var hasClosingFence = last.EndsWith(closing, StringComparison.Ordinal);
        if (hasClosingFence)
        {
            last = last[..^closing.Length].TrimEnd();
        }

        var recoverable = copies.Length == 1 ? hasClosingFence : copies[0] == last;
        return recoverable &&
            (last.StartsWith("flowchart ", StringComparison.Ordinal) || last.StartsWith("graph ", StringComparison.Ordinal)) &&
            !last.Split('\n').Any(line => line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            ? last
            : null;
    }
}
