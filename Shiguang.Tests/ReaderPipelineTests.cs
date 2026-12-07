using System.Text;
using Shiguang.Core.Reader;

namespace Shiguang.Tests;

/// <summary>
/// Unit-level pins for the B1 pipeline pieces: encoding detection,
/// heading rules (including the review's guard rails), the paragraph
/// strategy, and the anchor relocator — above all the ruling that an
/// old offset is NEVER applied to new text directly.
/// </summary>
public sealed class ReaderPipelineTests
{
    static ReaderPipelineTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    // ---- encoding detection ----

    private static TxtEncodingDetector.ResolvedEncoding Resolve(byte[] bytes, string? overrideName = null)
    {
        using var stream = new MemoryStream(bytes);
        return TxtEncodingDetector.Resolve(stream, overrideName);
    }

    private static byte[] WithPreamble(Encoding encoding, string text) =>
        [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];

    [Fact]
    public void Detector_BomWinsOverContent()
    {
        var resolved = Resolve(WithPreamble(new UTF8Encoding(true), "第一章 标题\r\n正文。"));
        Assert.Equal("utf-8", resolved.WebName);
        Assert.Equal(3, resolved.BomLength);
    }

    [Fact]
    public void Detector_StrictUtf8WithoutBom()
    {
        var resolved = Resolve(new UTF8Encoding(false).GetBytes("第一章 标题\n正文。"));
        Assert.Equal("utf-8", resolved.WebName);
        Assert.Equal(0, resolved.BomLength);
    }

    [Fact]
    public void Detector_GbkFallsBackWhenUtf8Invalid()
    {
        var resolved = Resolve(Encoding.GetEncoding("GBK").GetBytes("第一章 标题\n正文内容。"));
        Assert.Equal("gbk", resolved.WebName);
    }

    [Fact]
    public void Detector_Utf16LeBom()
    {
        var resolved = Resolve(WithPreamble(Encoding.Unicode, "第一章 标题\n正文。"));
        Assert.Equal("utf-16", resolved.WebName);
        Assert.Equal(2, resolved.BomLength);
    }

    [Fact]
    public void Detector_OverrideSkipsBomOfThatEncoding()
    {
        var bytes = WithPreamble(Encoding.Unicode, "第一章 标题\n正文。");
        using var stream = new MemoryStream(bytes);
        var resolved = TxtEncodingDetector.Resolve(stream, "utf-16");
        Assert.Equal(2, resolved.BomLength);
    }

    // ---- heading rules ----

    [Theory]
    [InlineData("第一章 开始")]
    [InlineData("第123章 数字")]
    [InlineData("第〇章 零")]
    [InlineData("第一〇二章 混排")]
    [InlineData("第二五章 全角")]
    [InlineData("第壹章 大写")]
    [InlineData("第三回 回目")]
    [InlineData("第一卷 风起")]
    [InlineData("楔子")]
    [InlineData("序章")]
    [InlineData("后记")]
    [InlineData("Chapter 12 The Door")]
    [InlineData("Chapter IV")]
    public void Headings_Recognized(string line)
    {
        Assert.True(ChapterHeadingRules.Default.IsChapterHeading(line, out var title), $"「{line}」 should be a heading");
        Assert.Equal(line, title);
    }

    [Theory]
    // The two sentences pinned verbatim by the 《黎明之剑》 trial.
    [InlineData("第一部魔影剧，是要面向大众的")]
    [InlineData("第七章第十七条是什么？")]
    [InlineData("他翻到第三章，看了很久。")]
    [InlineData("第一章的内容我们昨天讨论过，结论如下")]
    [InlineData("这是一个很长的句子，里面提到了第一章，但是它本身并不是章节标题，因为它实在太长太长太长太长太长了")]
    [InlineData("第二天，他出发了。")]
    [InlineData("第")]
    [InlineData("")]
    public void Headings_ProseNeverMatches(string line)
    {
        Assert.False(ChapterHeadingRules.Default.IsChapterHeading(line, out _), $"「{line}」 must not be treated as a heading");
    }

    // ---- paragraph strategy ----

    [Fact]
    public void Normalizer_MergesHardBreaksUntilSentenceEnd()
    {
        var chapters = AssembleTxt(["第一章 题", "他推开门", "走进屋里", "把灯打开。", "天亮了。"], merge: true);
        var chapter = Assert.Single(chapters);
        Assert.Contains("他推开门走进屋里把灯打开。", chapter.Text);
    }

    [Fact]
    public void Normalizer_MergeOffKeepsLinesSeparate()
    {
        var chapters = AssembleTxt(["第一章 题", "他推开门", "走进屋里。"], merge: false);
        var chapter = Assert.Single(chapters);
        Assert.Contains("他推开门\n走进屋里。", chapter.Text);
    }

    [Fact]
    public void Normalizer_IndentedLineStartsNewParagraphEvenWhenMerging()
    {
        var chapters = AssembleTxt(["第一章 题", "他走了过去", "　　坐了下来。"], merge: true);
        var chapter = Assert.Single(chapters);
        Assert.Contains("他走了过去\n坐了下来。", chapter.Text);
    }

    private static List<ReaderChapterDraft> AssembleTxt(IEnumerable<string> lines, bool merge)
    {
        var drafts = new List<ReaderChapterDraft>();
        var assembler = new ChapterAssembler(
            new ReaderImportOptions { MergeHardLineBreaks = merge }, ChapterHeadingRules.Default, drafts.Add);
        foreach (var line in lines)
        {
            assembler.AddLine(line);
        }

        assembler.Finish();
        return drafts;
    }

    // ---- anchor relocation (review condition 1) ----

    [Fact]
    public void Relocator_FindsExcerptInSameChapter()
    {
        // The 32 chars leading up to the anchor survive the re-run;
        // text farther away changed completely.
        var oldText = new string('甲', 40) + "目标句子在这里出现，值得记住。" + new string('乙', 40);
        var anchor = ReaderAnchor.Capture(0, oldText.IndexOf("目标", StringComparison.Ordinal), "第一章", oldText, 1);
        var newText = new string('丙', 20) + new string('甲', 32) + "目标句子在这里出现，值得记住。" + new string('乙', 40);
        var relocated = ReaderAnchorRelocator.Relocate(anchor, [new ReaderChapterText("第一章", newText)], 2);
        Assert.Equal(0, relocated.ChapterIndex);
        Assert.Equal(newText.IndexOf("目标", StringComparison.Ordinal), relocated.CharOffset);
        Assert.Equal(2, relocated.PipelineVersion);
    }

    [Fact]
    public void Relocator_ExcerptGone_FallsBackToChapterStart_NeverTheOldOffset()
    {
        var oldText = new string('旧', 500) + "锚点上下文" + new string('旧', 500);
        var anchor = ReaderAnchor.Capture(0, 500, "第一章", oldText, 1);
        var newText = new string('新', 800);
        var relocated = ReaderAnchorRelocator.Relocate(anchor, [new ReaderChapterText("第一章", newText)], 2);
        Assert.Equal(0, relocated.CharOffset);
    }

    [Fact]
    public void Relocator_TitleGone_SearchesWholeBookByExcerpt()
    {
        var oldText = new string('甲', 40) + "关键的摘录片段在此处。" + new string('乙', 40);
        var anchor = ReaderAnchor.Capture(0, oldText.IndexOf("关键", StringComparison.Ordinal), "旧标题", oldText, 1);
        var chapters = new[]
        {
            new ReaderChapterText("别的章", "完全无关的内容。"),
            new ReaderChapterText("改名后的章", new string('丙', 10) + new string('甲', 32) + "关键的摘录片段在此处。" + new string('乙', 40)),
        };
        var relocated = ReaderAnchorRelocator.Relocate(anchor, chapters, 2);
        Assert.Equal(1, relocated.ChapterIndex);
        Assert.Equal(chapters[1].Text.IndexOf("关键", StringComparison.Ordinal), relocated.CharOffset);
    }

    [Fact]
    public void Relocator_EmptyBook_ResetsToOrigin()
    {
        var anchor = new ReaderAnchor(3, 120, "第一章", "摘录", 1);
        var relocated = ReaderAnchorRelocator.Relocate(anchor, [], 2);
        Assert.Equal(0, relocated.ChapterIndex);
        Assert.Equal(0, relocated.CharOffset);
    }

    [Fact]
    public void Relocator_ShortExcerptWithinFirst32Chars_RecoversExactlyAfterShift()
    {
        // Review M3, edge verified by hand in the B1 review: an anchor
        // inside the first ContextLength chars has a SHORT excerpt
        // (only the text before it exists). The backward window's
        // inset is the excerpt length by construction, so after the
        // text shifts the anchor must land on the exact same char —
        // the failure mode of the old centered window, pinned here.
        var oldText = "开篇七字锚点" + new string('甲', 60) + "后文继续展开。";
        var anchor = ReaderAnchor.Capture(0, 7, "第一章", oldText, 1);
        Assert.Equal(7, anchor.AnchorContext.Length);

        var newText = new string('新', 13) + oldText;
        var relocated = ReaderAnchorRelocator.Relocate(anchor, [new ReaderChapterText("第一章", newText)], 2);
        Assert.Equal(0, relocated.ChapterIndex);
        Assert.Equal(20, relocated.CharOffset);
        Assert.Equal(oldText[7], newText[relocated.CharOffset]);
    }

    [Fact]
    public void Relocator_ZeroOffsetAnchor_DegradesToChapterStart()
    {
        // Review M3: an offset-0 anchor carries an EMPTY excerpt —
        // there is nothing to search — so relocation must degrade to
        // the start of the chapter located by title, never keep an
        // offset into text it cannot verify.
        var anchor = ReaderAnchor.Capture(1, 0, "第二章", "第二章正文从这里开始。", 1);
        Assert.Equal(string.Empty, anchor.AnchorContext);

        var chapters = new[]
        {
            new ReaderChapterText("第一章", "完全改写过的第一章。"),
            new ReaderChapterText("第二章", "被重排过的第二章，内容已经全变了。"),
        };
        var relocated = ReaderAnchorRelocator.Relocate(anchor, chapters, 2);
        Assert.Equal(1, relocated.ChapterIndex);
        Assert.Equal(0, relocated.CharOffset);
    }

    // ---- pipeline version model ----

    [Fact]
    public void Pipeline_VersionIsComposedOfItsStages()
    {
        // Review M2: the stored version is COMPUTED from the three
        // stage versions, never an independent constant — assert the
        // composition relationship itself, not just the current value,
        // so a stage bump that forgets the fold cannot slip through.
        Assert.Equal(
            TextPipeline.ComposeVersion(
                TextPipeline.NormalizationVersion,
                TextPipeline.ParagraphStrategyVersion,
                TextPipeline.PurificationVersion),
            TextPipeline.CurrentVersion);
        // The all-v1 composition stays 1, the value books imported
        // before the mechanical fold already carry.
        Assert.Equal(1, TextPipeline.CurrentVersion);
    }

    [Fact]
    public void Pipeline_CompositionChangesWhenAnyStageVersionBumps()
    {
        var baseline = TextPipeline.ComposeVersion(1, 1, 1);
        Assert.NotEqual(baseline, TextPipeline.ComposeVersion(2, 1, 1));
        Assert.NotEqual(baseline, TextPipeline.ComposeVersion(1, 2, 1));
        Assert.NotEqual(baseline, TextPipeline.ComposeVersion(1, 1, 2));
    }

    [Fact]
    public void Purifier_V1OnlyTrimsOuterWhitespace()
    {
        // B1 ships the hook with a minimal rule set only (plan scope):
        // outer trim, nothing semantic — any future rule change is
        // what bumps the version, never a silent behavior drift.
        Assert.Equal("正文。", ReaderTextPurifier.Purify("  正文。 "));
        Assert.Equal("第一段。\n第二段。", ReaderTextPurifier.Purify("第一段。\n第二段。"));
    }
}
