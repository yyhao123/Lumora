namespace Shiguang.Core.Services;

/// <summary>
/// One sparse anchor of the block span map (Markdown live-render
/// design §2.5): the plain-text offset <see cref="TextOffset"/> inside
/// a rendered block corresponds to the source offset
/// <see cref="SourceOffset"/> inside the block's Markdown slice. Both
/// offsets are relative to the block slice that was rendered.
/// </summary>
public sealed record MdSpanAnchor(int TextOffset, int SourceOffset);

/// <summary>
/// The result of rendering one block slice: the HTML fragment plus
/// its span map for click-to-source caret placement.
/// </summary>
public sealed record MdBlockRenderResult(string Html, IReadOnlyList<MdSpanAnchor> SpanMap);

public interface IMarkdownRenderService
{
    string RenderPreview(string markdown);

    /// <summary>
    /// Renders ONE top-level block slice (Markdown live-render design
    /// §3.2) and returns its span map alongside the HTML. The whole-
    /// document pipeline (<see cref="RenderPreview"/>) is untouched;
    /// this is an additional per-block entry point over the same
    /// Markdig pipeline, so editing surface, reading view and export
    /// keep a single rendering semantics.
    /// </summary>
    MdBlockRenderResult RenderBlock(string markdownSlice);
}
