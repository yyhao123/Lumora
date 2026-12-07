using Avalonia.Media.TextFormatting;

namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// One paragraph's layout, shared between engine and renderer: the
/// renderer draws this object's <see cref="TextLayout"/> lines
/// directly and never re-breaks anything (design §2.3 — the spike's
/// paragraph-segment layer, the hiding place of the renderer's
/// re-breaking drift, does not exist here).
/// Owns its <see cref="TextLayout"/>; disposal happens exactly once,
/// through the owning <see cref="ChapterLayout"/>.
/// </summary>
public sealed class ParagraphLayout : IDisposable
{
    /// <summary>Character offset of the paragraph's first character within the chapter text.</summary>
    public required int StartOffset { get; init; }

    /// <summary>Character length of the paragraph (the '\n' separator belongs to no paragraph).</summary>
    public required int Length { get; init; }

    /// <summary>The paragraph's layout object (also the source of every line's draw handle).</summary>
    public required TextLayout Layout { get; init; }

    /// <summary>This paragraph's rows in the chapter line table, in order.</summary>
    public required IReadOnlyList<LineBox> Lines { get; init; }

    public bool IsDisposed { get; private set; }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        Layout.Dispose();
    }
}
