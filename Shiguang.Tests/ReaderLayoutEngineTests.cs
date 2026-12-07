using Avalonia.Media;
using Shiguang.Core.Reader.Layout;

namespace Shiguang.Tests;

/// <summary>
/// The B2 layout engine's evidence base (rendering review rulings 1,
/// 5 and 6): the line table is the single layout fact, so these tests
/// pin its determinism across ink colors, its tiling, the page-fill
/// bound, the anchor lookups (including the zero-length placeholder
/// row), and the cache's dispose discipline.
/// </summary>
public sealed class ReaderLayoutEngineTests
{
    static ReaderLayoutEngineTests()
    {
        ReaderAvaloniaTestHost.EnsureInitialized();
    }

    private static readonly ReaderLayoutSettings DefaultSettings = new();

    private static LayoutFingerprint Fingerprint(
        ReaderLayoutSettings? settings = null, double width = 390, double height = 844) =>
        LayoutFingerprint.Capture(settings ?? DefaultSettings, width, height);

    /// <summary>A chapter text with the shapes real books throw at the engine.</summary>
    private static string ChapterText(int repeat = 30)
    {
        var paragraphs = new List<string>();
        for (var i = 0; i < repeat; i++)
        {
            paragraphs.Add($"第{i + 1}段：凡人畏惧火，所以产生了火的信仰，凡人向往光明与正义，所以产生了圣光的信仰，凡人需要贸易和公平，所以产生了商业的信仰。");
            if (i % 7 == 3)
            {
                paragraphs.Add(string.Empty); // blank line
            }

            if (i % 11 == 5)
            {
                paragraphs.Add("带尾随空格的段落需要被平铺校验覆盖。   ");
            }

            if (i % 13 == 6)
            {
                paragraphs.Add(new string('a', 400)); // unbroken run
            }
        }

        return string.Join("\n", paragraphs);
    }

    private static ChapterLayout Build(
        string text, LayoutFingerprint fingerprint, IBrush? ink = null, bool images = false) =>
        ReaderLayoutEngine.BuildChapter(0, text, fingerprint, ink ?? Brushes.Black, Brushes.Gray, images);

    [Fact]
    public void TwoInks_ProduceIdenticalLineTables()
    {
        // Review ruling 5's mandatory test: the brush is injected at
        // construction but must never participate in measurement.
        var fingerprint = Fingerprint();
        var text = ChapterText();
        using var black = Build(text, fingerprint, Brushes.Black);
        using var white = Build(text, fingerprint, Brushes.White);

        Assert.Equal(black.Lines.Count, white.Lines.Count);
        for (var i = 0; i < black.Lines.Count; i++)
        {
            var a = black.Lines[i];
            var b = white.Lines[i];
            Assert.Equal(a.CharStart, b.CharStart);
            Assert.Equal(a.CharLength, b.CharLength);
            Assert.Equal(a.Height, b.Height);
            Assert.Equal(a.AbsoluteY, b.AbsoluteY);
        }

        Assert.Equal(black.Pages.Count, white.Pages.Count);
        for (var i = 0; i < black.Pages.Count; i++)
        {
            Assert.Equal(black.Pages[i].StartOffset, white.Pages[i].StartOffset);
            Assert.Equal(black.Pages[i].EndOffset, white.Pages[i].EndOffset);
            Assert.Equal(black.Pages[i].ContentHeight, white.Pages[i].ContentHeight);
        }

        Assert.Equal(black.TotalContentHeight, white.TotalContentHeight);
    }

    [Fact]
    public void Pages_NeverExceedUsableHeight()
    {
        // The automated half of the page-bottom-overflow acceptance:
        // every page's content sum — the fill criterion's own sum —
        // stays within the usable height (control height minus the
        // SAME margins the renderer draws from).
        var fingerprint = Fingerprint();
        using var layout = Build(ChapterText(60), fingerprint);
        Assert.True(layout.Pages.Count > 3);
        foreach (var page in layout.Pages)
        {
            Assert.True(
                page.ContentHeight <= fingerprint.UsableHeight + 0.01,
                $"page at {page.StartOffset}: content {page.ContentHeight} > usable {fingerprint.UsableHeight}");
            var last = page.Lines[^1];
            Assert.True(last.Y + last.Line.Height <= fingerprint.UsableHeight + 0.01);
        }
    }

    [Fact]
    public void Paragraphs_TileExactly_WithoutRepair()
    {
        var fingerprint = Fingerprint();
        using var layout = Build(ChapterText(), fingerprint);
        Assert.False(layout.TilingRepaired);
        foreach (var paragraph in layout.Paragraphs)
        {
            if (paragraph.Length == 0)
            {
                Assert.Single(paragraph.Lines);
                Assert.Equal(0, paragraph.Lines[0].CharLength);
                continue;
            }

            var cursor = paragraph.StartOffset;
            foreach (var line in paragraph.Lines)
            {
                Assert.Equal(cursor, line.CharStart);
                cursor += line.CharLength;
            }

            Assert.Equal(paragraph.StartOffset + paragraph.Length, cursor);
        }
    }

    [Fact]
    public void Placeholder_AppearsOnlyForSubstantiveImages_AndAtMostOnce()
    {
        var fingerprint = Fingerprint();
        var text = ChapterText(3);
        using var withImages = Build(text, fingerprint, images: true);
        var placeholders = withImages.Lines.Where(l => l.IsImagePlaceholder).ToList();
        var placeholder = Assert.Single(placeholders);
        Assert.Same(placeholder, withImages.Lines[0]);
        Assert.Equal(0, placeholder.CharLength);
        Assert.Null(placeholder.Paragraph);
        Assert.NotNull(placeholder.Line); // the label's draw handle

        using var without = Build(text, fingerprint, images: false);
        Assert.DoesNotContain(without.Lines, l => l.IsImagePlaceholder);
    }

    [Fact]
    public void FindLineIndex_PlaceholderNeverSwallowsTheAnchor()
    {
        // Review ruling 6, note 2: the zero-length placeholder row
        // shares offset 0 with the first body line; the lookup must
        // land on the body line.
        var fingerprint = Fingerprint();
        using var layout = Build(ChapterText(3), fingerprint, images: true);
        var firstBody = layout.Lines.First(l => !l.IsImagePlaceholder);
        Assert.Equal(layout.Lines.IndexOf(firstBody), layout.FindLineIndex(0));
    }

    [Fact]
    public void FindLineIndex_LandsOnTheContainingLine()
    {
        var fingerprint = Fingerprint();
        var text = ChapterText();
        using var layout = Build(text, fingerprint);
        foreach (var raw in new[] { 0, 1, text.Length / 3, text.Length / 2, text.Length - 1 })
        {
            // '\n' separators belong to no line; an anchor never
            // points at one in production (anchors are line starts or
            // stored reading positions inside text).
            var offset = text[raw] == '\n' ? raw + 1 : raw;
            var line = layout.Lines[layout.FindLineIndex(offset)];
            Assert.True(
                line.CharStart <= offset && offset < line.CharStart + Math.Max(1, line.CharLength),
                $"offset {offset} not in line [{line.CharStart}, +{line.CharLength})");
        }
    }

    [Fact]
    public void FindPageIndex_EveryPageStartLandsOnItsOwnPage()
    {
        var fingerprint = Fingerprint();
        var text = ChapterText();
        using var layout = Build(text, fingerprint);
        for (var i = 0; i < layout.Pages.Count; i++)
        {
            Assert.Equal(i, layout.FindPageIndex(layout.Pages[i].StartOffset));
        }

        // Any offset lands on a page that displays it.
        foreach (var offset in new[] { 0, text.Length / 4, text.Length / 2, text.Length - 1 })
        {
            var page = layout.Pages[layout.FindPageIndex(offset)];
            Assert.True(page.StartOffset <= offset && offset <= page.EndOffset,
                $"offset {offset} not on page [{page.StartOffset}, {page.EndOffset}]");
        }
    }

    [Fact]
    public void AnchorSurvivesSettingsChange_CharStaysOnTheLandingPage()
    {
        // The nailed-down anchor semantics (plan §1.3): after a
        // settings change the anchor CHARACTER is on the landing
        // page — not promised to head it.
        var text = ChapterText();
        using var before = Build(text, Fingerprint());
        var anchors = before.Pages.Select(p => p.StartOffset).ToList();

        var changed = Fingerprint(new ReaderLayoutSettings(FontSize: 23, LineHeightMultiplier: 2.0, ParagraphSpacing: 16));
        using var after = Build(text, changed);
        foreach (var anchor in anchors)
        {
            var page = after.Pages[after.FindPageIndex(anchor)];
            Assert.True(
                page.StartOffset <= anchor && anchor <= page.EndOffset,
                $"anchor {anchor} lost: landed on [{page.StartOffset}, {page.EndOffset}]");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("字")]
    [InlineData("\n\n\n")]
    [InlineData("只有一段，没有换行。")]
    public void DegenerateChapters_BuildWithoutCrashing(string text)
    {
        var fingerprint = Fingerprint();
        using var layout = Build(text, fingerprint, images: true);
        Assert.NotEmpty(layout.Pages);
        Assert.True(layout.TotalContentHeight >= 0);
        Assert.Equal(0, layout.FindPageIndex(0));
    }

    [Fact]
    public void IncrementalSession_SlicesProduceTheSameTableAsTheSyncBuild()
    {
        var fingerprint = Fingerprint();
        var text = ChapterText();
        using var sync = Build(text, fingerprint);

        using var session = new PaginationSession(0, text, fingerprint, Brushes.Black, Brushes.Gray, false);
        var slices = 0;
        while (!session.Advance(TimeSpan.Zero))
        {
            slices++;
            Assert.True(slices < 10_000, "session is not making progress");
        }

        Assert.True(session.HasFirstPage);
        var incremental = session.TakeLayout();
        Assert.Equal(sync.Pages.Count, incremental.Pages.Count);
        Assert.Equal(sync.Lines.Count, incremental.Lines.Count);
        Assert.Equal(sync.TotalContentHeight, incremental.TotalContentHeight);
        incremental.Dispose();
    }

    [Fact]
    public void Cache_WindowEvictionDisposes_AndMismatchIsAMiss()
    {
        var fingerprint = Fingerprint();
        var text = ChapterText(2);
        using var cache = new ChapterLayoutCache();
        var layouts = new List<ChapterLayout>();
        for (var chapter = 0; chapter < 5; chapter++)
        {
            var layout = ReaderLayoutEngine.BuildChapter(chapter, text, fingerprint, Brushes.Black, Brushes.Gray, false);
            layouts.Add(layout);
            cache.Put(chapter, layout, fingerprint, "day");
        }

        Assert.Equal(5, cache.Count);
        cache.RetainWindow(2);
        Assert.Equal(3, cache.Count);
        Assert.True(layouts[0].IsDisposed);
        Assert.True(layouts[4].IsDisposed);
        Assert.False(layouts[1].IsDisposed);
        Assert.False(layouts[2].IsDisposed);
        Assert.False(layouts[3].IsDisposed);

        // Same chapter, other theme or other fingerprint: a miss.
        Assert.Same(layouts[2], cache.TryGet(2, fingerprint, "day"));
        Assert.Null(cache.TryGet(2, fingerprint, "night"));
        Assert.Null(cache.TryGet(2, Fingerprint(new ReaderLayoutSettings(FontSize: 22)), "day"));

        cache.InvalidateAll();
        Assert.Equal(0, cache.Count);
        Assert.True(layouts[2].IsDisposed);
    }
}
