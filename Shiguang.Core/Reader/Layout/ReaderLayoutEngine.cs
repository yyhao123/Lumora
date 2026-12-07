using Avalonia.Media;

namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// Synchronous entry point over <see cref="PaginationSession"/>:
/// builds a whole chapter layout in one call. The reading session
/// drives the incremental session directly (time slices, first page
/// first); this form exists for tests and tooling that need the
/// finished table at once.
/// </summary>
public static class ReaderLayoutEngine
{
    public static ChapterLayout BuildChapter(
        int chapterIndex,
        string text,
        LayoutFingerprint fingerprint,
        IBrush inkBrush,
        IBrush placeholderInkBrush,
        bool hasSubstantiveImages)
    {
        using var session = new PaginationSession(
            chapterIndex, text, fingerprint, inkBrush, placeholderInkBrush, hasSubstantiveImages);
        session.Advance(TimeSpan.MaxValue);
        return session.TakeLayout();
    }
}
