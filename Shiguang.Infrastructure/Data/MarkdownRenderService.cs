using Markdig;
using Markdig.Renderers;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// The real <see cref="IMarkdownRenderService"/> (Phase 2 package D),
/// replacing the pass-through placeholder. Renders Markdown source to
/// an HTML fragment with Markdig's advanced extensions (tables,
/// strikethrough, task lists, auto-links, footnotes). The fragment is
/// what the live preview, the reading view and the Markdown →
/// rich-text mode switch all consume; callers wrap it in their own
/// document shell and theme. Raw inline HTML in the source is passed
/// through (Markdig's default), matching how the rich editor treats
/// stored HTML as trusted first-party content.
///
/// Markdown live-render batch 1 adds <see cref="RenderBlock"/>: a
/// per-block entry point over the SAME pipeline (design §3.1 — one
/// rendering semantics), returning a span map built from Markdig's
/// AST <c>Span</c>s for click-to-source caret placement (§2.5), plus
/// an FNV-1a-keyed LRU cache (§3.2). The whole-document path is
/// untouched.
/// </summary>
public sealed class MarkdownRenderService : IMarkdownRenderService
{
    private static readonly MarkdownPipeline Pipeline =
        new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    private const int BlockCacheCapacity = 256;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, MdBlockRenderResult>>> _cache = new();
    private readonly LinkedList<KeyValuePair<string, MdBlockRenderResult>> _cacheLru = new();

    public string RenderPreview(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        return Markdown.ToHtml(markdown, Pipeline);
    }

    public MdBlockRenderResult RenderBlock(string markdownSlice)
    {
        if (string.IsNullOrWhiteSpace(markdownSlice))
        {
            return new MdBlockRenderResult(string.Empty, Array.Empty<MdSpanAnchor>());
        }

        var key = Fnv1a64.Hash(markdownSlice);
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                return node.Value.Value;
            }
        }

        var document = Markdown.Parse(markdownSlice, Pipeline);
        string html;
        using (var writer = new StringWriter())
        {
            var renderer = new HtmlRenderer(writer);
            Pipeline.Setup(renderer);
            renderer.Render(document);
            writer.Flush();
            html = writer.ToString();
        }

        var result = new MdBlockRenderResult(html, BuildSpanMap(document));
        lock (_cacheGate)
        {
            if (!_cache.ContainsKey(key))
            {
                var node = new LinkedListNode<KeyValuePair<string, MdBlockRenderResult>>(
                    new KeyValuePair<string, MdBlockRenderResult>(key, result));
                _cacheLru.AddFirst(node);
                _cache[key] = node;
                while (_cache.Count > BlockCacheCapacity)
                {
                    var last = _cacheLru.Last!;
                    _cacheLru.RemoveLast();
                    _cache.Remove(last.Value.Key);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the sparse anchor list from the AST. Day-1 verification
    /// (2026-12-08, Markdig 0.41.3, advanced extensions): Literal /
    /// Code / Link / Emphasis / TaskList spans are complete and
    /// consistent (Span.End is inclusive), but footnote structures
    /// are NOT — <c>FootnoteGroup</c> / link-reference-definition
    /// group spans overlap the whole document and the footnote
    /// back-link carries Span 0..-1. Anchors inside any footnote
    /// subtree are therefore skipped, which leaves footnote-bearing
    /// blocks with no usable anchors; the JS side then degrades those
    /// blocks to "enter at block start" (design §8 ruling 1).
    /// </summary>
    private static IReadOnlyList<MdSpanAnchor> BuildSpanMap(MarkdownDocument document)
    {
        var anchors = new List<MdSpanAnchor>();
        var textOffset = 0;
        foreach (var block in document)
        {
            WalkBlock(block, anchors, ref textOffset);
        }

        // Sort by text offset and drop exact duplicates (container and
        // first-child anchors often coincide).
        anchors.Sort((a, b) => a.TextOffset != b.TextOffset
            ? a.TextOffset.CompareTo(b.TextOffset)
            : a.SourceOffset.CompareTo(b.SourceOffset));
        var deduped = new List<MdSpanAnchor>(anchors.Count);
        foreach (var anchor in anchors)
        {
            if (deduped.Count == 0 || deduped[^1].TextOffset != anchor.TextOffset)
            {
                deduped.Add(anchor);
            }
        }

        return deduped;
    }

    private static void WalkBlock(Block block, List<MdSpanAnchor> anchors, ref int textOffset)
    {
        if (block.GetType().Name.Contains("Footnote"))
        {
            return;
        }

        if (block is LeafBlock leaf && leaf.Inline is not null)
        {
            WalkInline(leaf.Inline, anchors, ref textOffset);
        }
        else if (block is CodeBlock code)
        {
            // Code blocks carry no inline tree; their rendered text
            // is the code lines verbatim, so each source line maps
            // 1:1 onto a rendered line.
            foreach (var line in code.Lines.Lines)
            {
                if (line.Slice.Length > 0)
                {
                    anchors.Add(new MdSpanAnchor(textOffset, line.Slice.Start));
                    textOffset += line.Slice.Length + 1;
                }
            }
        }

        if (block is ContainerBlock container)
        {
            foreach (var child in container)
            {
                WalkBlock(child, anchors, ref textOffset);
            }
        }
    }

    private static void WalkInline(Inline inline, List<MdSpanAnchor> anchors, ref int textOffset)
    {
        for (var node = inline; node is not null; node = node.NextSibling)
        {
            if (node.GetType().Name.Contains("Footnote"))
            {
                continue;
            }

            switch (node)
            {
                case LiteralInline literal:
                    if (literal.Content.Length > 0 && IsValidSpan(literal))
                    {
                        anchors.Add(new MdSpanAnchor(textOffset, literal.Span.Start));
                        textOffset += literal.Content.Length;
                    }

                    break;

                case CodeInline code:
                    if (IsValidSpan(code))
                    {
                        anchors.Add(new MdSpanAnchor(textOffset, code.Span.Start));
                    }

                    textOffset += code.Content.Length;
                    break;

                case LineBreakInline:
                    textOffset += 1;
                    break;

                case ContainerInline container:
                    // No anchor for the container itself: its span
                    // starts at the markup character ('*', '['), not
                    // at its first rendered character. The first leaf
                    // inside supplies the correct anchor.
                    if (container.FirstChild is not null)
                    {
                        WalkInline(container.FirstChild, anchors, ref textOffset);
                    }

                    break;

                // TaskList / HtmlInline / delimiters render no plain
                // text of their own and contribute no anchor.
            }
        }
    }

    private static bool IsValidSpan(Inline inline) => inline.Span.Start >= 0 && inline.Span.End >= inline.Span.Start;
}
