using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

public sealed class EntryMarkdownExporterTests
{
    [Fact]
    public void Build_IncludesTitleMetaHeaderAndConvertedBody()
    {
        var entry = new DiaryEntry
        {
            Title = "单词本",
            DiaryDate = new DateOnly(2026, 4, 13), // a Monday
            Mood = "平静",
            Weather = "晴",
            Content = "<p>owner 是<strong>所属者</strong></p>"
        };

        var markdown = EntryMarkdownExporter.Build(entry, ["英语", "单词"]);

        Assert.Contains("# 单词本", markdown);
        Assert.Contains("- 日期：2026年4月13日 周一", markdown);
        Assert.Contains("- 心情：平静", markdown);
        Assert.Contains("- 天气：晴", markdown);
        Assert.Contains("- 标签：英语、单词", markdown);
        Assert.Contains("owner 是**所属者**", markdown);
    }

    [Fact]
    public void Build_OmitsEmptyMetaLines()
    {
        var entry = new DiaryEntry
        {
            Title = string.Empty,
            DiaryDate = new DateOnly(2026, 4, 13),
            Content = "<p>正文</p>"
        };

        var markdown = EntryMarkdownExporter.Build(entry, []);

        Assert.Contains("# 无标题", markdown);
        Assert.DoesNotContain("心情", markdown);
        Assert.DoesNotContain("天气", markdown);
        Assert.DoesNotContain("标签", markdown);
    }

    [Fact]
    public void ConvertBody_ConvertsImagesHeadingsDividersAndLists()
    {
        var html = "<h2>小节</h2><p>第一行<br>第二行</p><hr><ul><li>甲</li><li>乙</li></ul>"
            + "<p><img src=\"attachments/2026/pic.png\" alt=\"x\" /></p>";

        var markdown = EntryMarkdownExporter.ConvertBody(html);

        Assert.Contains("## 小节", markdown);
        Assert.Contains("第一行\n第二行", markdown);
        Assert.Contains("---", markdown);
        Assert.Contains("- 甲", markdown);
        Assert.Contains("- 乙", markdown);
        // Image alt text survives conversion now.
        Assert.Contains("![x](attachments/2026/pic.png)", markdown);
    }

    [Fact]
    public void ConvertBody_PrefersStoredImageSourceAndKeepsCodeBlocksVerbatim()
    {
        var html = "<pre>if (a &lt; b) { go(); }</pre>"
            + "<p><img src=\"data:image/png;base64,AAAA\" data-shiguang-src=\"attachments/2026/a.png\" /></p>";

        var markdown = EntryMarkdownExporter.ConvertBody(html);

        Assert.Contains("```\nif (a < b) { go(); }\n```", markdown);
        Assert.Contains("![图片](attachments/2026/a.png)", markdown);
    }

    [Fact]
    public void ConvertBody_LegacyPlainTextPassesThrough()
    {
        var markdown = EntryMarkdownExporter.ConvertBody("  旧格式纯文本\n第二行  ");

        Assert.Equal("旧格式纯文本\n第二行", markdown);
    }
}
