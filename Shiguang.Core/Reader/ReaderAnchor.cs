namespace Shiguang.Core.Reader;

/// <summary>
/// A reading anchor in the redundant form the review fixed
/// (condition 1): position + the chapter title, an excerpt of up to
/// <see cref="ContextLength"/> chars of the text leading up to the
/// position, and the pipeline version it was written against.
/// Progress and bookmark records persist exactly this shape.
/// </summary>
public sealed record ReaderAnchor(
    int ChapterIndex,
    int CharOffset,
    string ChapterTitle,
    string AnchorContext,
    int PipelineVersion)
{
    /// <summary>
    /// Characters of context kept BEFORE the anchor point. The excerpt
    /// is the window of text leading up to the anchor, so relocation
    /// recovers the exact point as (excerpt hit + excerpt length) —
    /// a centered window could not do that at chapter edges, where
    /// clamping silently shifts the anchor's inset inside the excerpt.
    /// </summary>
    public const int ContextLength = 32;

    /// <summary>Builds an anchor for a position inside a chapter's normalized text.</summary>
    public static ReaderAnchor Capture(int chapterIndex, int charOffset, string chapterTitle, string chapterText, int pipelineVersion)
    {
        var offset = Math.Clamp(charOffset, 0, chapterText.Length);
        var start = Math.Max(0, offset - ContextLength);
        return new ReaderAnchor(
            chapterIndex,
            offset,
            chapterTitle,
            chapterText.Substring(start, offset - start),
            pipelineVersion);
    }
}

/// <summary>One chapter's title + normalized text, as the relocator sees the new edition of a book.</summary>
public sealed record ReaderChapterText(string Title, string Text);

/// <summary>
/// Relocates an anchor after its book was re-run through a newer text
/// pipeline (review condition 1). Three levels, in order:
/// 1. find the chapter by its stored title;
/// 2. search the stored context excerpt inside that chapter — the
///    hit closest to the old offset wins, and because the excerpt is
///    the text leading up to the anchor, the anchor lands at
///    (hit + excerpt length), an inset that holds by construction
///    even at chapter edges;
/// 3. fall back to the start of that chapter.
/// If the title is gone entirely, the search widens to the whole book
/// (same chapter preferred), and the final fallback is the old
/// chapter index clamped into range, offset 0. The one thing this
/// class never does is apply the old offset to new text directly —
/// that is the silent-corruption path the ruling forbids.
/// </summary>
public static class ReaderAnchorRelocator
{
    public static ReaderAnchor Relocate(ReaderAnchor anchor, IReadOnlyList<ReaderChapterText> newChapters, int newPipelineVersion)
    {
        if (newChapters.Count == 0)
        {
            return anchor with { ChapterIndex = 0, CharOffset = 0, PipelineVersion = newPipelineVersion };
        }

        // Level 1: the chapter, by title. Prefer the candidate nearest
        // the old index (a book can repeat a title — volume dividers do).
        var titleMatches = new List<int>();
        for (var i = 0; i < newChapters.Count; i++)
        {
            if (string.Equals(newChapters[i].Title, anchor.ChapterTitle, StringComparison.Ordinal))
            {
                titleMatches.Add(i);
            }
        }

        var chapterIndex = titleMatches.Count > 0
            ? titleMatches.MinBy(i => Math.Abs(i - anchor.ChapterIndex))
            : Math.Clamp(anchor.ChapterIndex, 0, newChapters.Count - 1);

        // Level 2: the excerpt, inside the located chapter first.
        if (anchor.AnchorContext.Length > 0)
        {
            if (TryLocateInChapter(anchor, newChapters[chapterIndex].Text, out var offset))
            {
                return anchor with
                {
                    ChapterIndex = chapterIndex,
                    CharOffset = offset,
                    ChapterTitle = newChapters[chapterIndex].Title,
                    PipelineVersion = newPipelineVersion,
                };
            }

            // Title moved or vanished: widen the excerpt search to the
            // whole book before giving up on precision.
            if (titleMatches.Count == 0)
            {
                for (var i = 0; i < newChapters.Count; i++)
                {
                    if (TryLocateInChapter(anchor, newChapters[i].Text, out offset))
                    {
                        return anchor with
                        {
                            ChapterIndex = i,
                            CharOffset = offset,
                            ChapterTitle = newChapters[i].Title,
                            PipelineVersion = newPipelineVersion,
                        };
                    }
                }
            }
        }

        // Level 3: chapter start. Safe, visible, never silently wrong.
        return anchor with
        {
            ChapterIndex = chapterIndex,
            CharOffset = 0,
            ChapterTitle = newChapters[chapterIndex].Title,
            PipelineVersion = newPipelineVersion,
        };
    }

    /// <summary>
    /// Finds the anchor point inside one chapter via its excerpt. The
    /// excerpt is the text leading up to the old point, so the new
    /// point is the hit position plus the excerpt's length. The hit
    /// nearest the old offset wins when the excerpt repeats.
    /// </summary>
    private static bool TryLocateInChapter(ReaderAnchor anchor, string chapterText, out int offset)
    {
        offset = 0;
        var excerpt = anchor.AnchorContext;

        int bestHit = -1;
        var searchFrom = 0;
        while (searchFrom <= chapterText.Length - excerpt.Length)
        {
            var hit = chapterText.IndexOf(excerpt, searchFrom, StringComparison.Ordinal);
            if (hit < 0)
            {
                break;
            }

            if (bestHit < 0 || Math.Abs(hit + excerpt.Length - anchor.CharOffset) < Math.Abs(bestHit + excerpt.Length - anchor.CharOffset))
            {
                bestHit = hit;
            }

            searchFrom = hit + 1;
        }

        if (bestHit < 0)
        {
            return false;
        }

        offset = Math.Clamp(bestHit + excerpt.Length, 0, chapterText.Length);
        return true;
    }
}
