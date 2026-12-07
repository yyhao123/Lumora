namespace Shiguang.Core.Reader.Layout;

/// <summary>One line placed on a page: the line-table row plus its Y within the page.</summary>
public sealed class PageLine
{
    public required LineBox Line { get; init; }

    /// <summary>
    /// Distance from the page's content top (below MarginTop) to this
    /// line's top — a prefix sum of the same measured heights the fill
    /// criterion summed, so the last line's bottom equals the page's
    /// content height by construction (design §2.4).
    /// </summary>
    public required double Y { get; init; }
}

/// <summary>
/// One page: a grouping of line-table rows. The anchor of a page is
/// <see cref="StartOffset"/> — a character offset, never a page
/// number, so re-layout at other settings cannot lose the reader's
/// place (only re-find it).
/// </summary>
public sealed class ReaderPage
{
    public required int StartOffset { get; init; }

    public required int EndOffset { get; init; }

    public required IReadOnlyList<PageLine> Lines { get; init; }

    /// <summary>Σ (line heights + paragraph spacing charged on this page) — the fill criterion's sum.</summary>
    public required double ContentHeight { get; init; }
}

/// <summary>
/// A whole chapter's layout facts (design §2.1): the paragraph
/// layouts, the flat line table (including the chapter-level image
/// placeholder row when present), the paged projection and the scroll
/// projection's total height — one ledger, two views. Owns every
/// paragraph layout and the placeholder label layout; the layout
/// cache is the single release point (design §2.5).
/// </summary>
public sealed class ChapterLayout : IDisposable
{
    private readonly List<IDisposable> _ownedDisposables = [];

    internal ChapterLayout(int chapterIndex, string text, LayoutFingerprint fingerprint)
    {
        ChapterIndex = chapterIndex;
        Text = text;
        Fingerprint = fingerprint;
    }

    public int ChapterIndex { get; }

    /// <summary>The chapter's normalized text (B1's on-disk form).</summary>
    public string Text { get; }

    public LayoutFingerprint Fingerprint { get; }

    public List<ParagraphLayout> Paragraphs { get; } = [];

    /// <summary>Flat line table in reading order; the image placeholder row, when present, is row 0.</summary>
    public List<LineBox> Lines { get; } = [];

    public List<ReaderPage> Pages { get; } = [];

    /// <summary>Scroll-view total: Σ line heights + inter-paragraph spacing (design §2.1).</summary>
    public double TotalContentHeight { get; internal set; }

    /// <summary>
    /// True when a paragraph's authoritative line intervals did not
    /// tile the paragraph exactly and the engine repaired that
    /// paragraph by cumulative assignment (the spike's method). A
    /// diagnostic flag: the corpus tests assert it never fires on
    /// representative texts.
    /// </summary>
    public bool TilingRepaired { get; internal set; }

    public bool IsDisposed { get; private set; }

    internal void Own(IDisposable disposable) => _ownedDisposables.Add(disposable);

    /// <summary>
    /// Index of the page displaying <paramref name="charOffset"/>:
    /// the last page whose start offset is ≤ the offset (spike binary
    /// search semantics).
    /// </summary>
    public int FindPageIndex(int charOffset)
    {
        if (Pages.Count == 0)
        {
            return 0;
        }

        int lo = 0, hi = Pages.Count - 1, ans = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Pages[mid].StartOffset <= charOffset)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return ans;
    }

    /// <summary>
    /// Index into <see cref="Lines"/> of the line displaying
    /// <paramref name="charOffset"/>: the last line whose start is ≤
    /// the offset. The zero-length image placeholder row can never
    /// swallow an anchor (review ruling 6): when the raw search lands
    /// on it, the following body line is returned instead.
    /// </summary>
    public int FindLineIndex(int charOffset)
    {
        if (Lines.Count == 0)
        {
            return 0;
        }

        int lo = 0, hi = Lines.Count - 1, ans = 0;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Lines[mid].CharStart <= charOffset)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (Lines[ans].IsImagePlaceholder && ans + 1 < Lines.Count)
        {
            ans++;
        }

        return ans;
    }

    public void Dispose()
    {
        if (IsDisposed)
        {
            return;
        }

        IsDisposed = true;
        foreach (var paragraph in Paragraphs)
        {
            paragraph.Dispose();
        }

        foreach (var disposable in _ownedDisposables)
        {
            disposable.Dispose();
        }
    }
}
