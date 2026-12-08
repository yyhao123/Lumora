using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;

namespace Shiguang.Tests;

/// <summary>
/// Markdown live-render batch 1 — C# side: the per-block Markdig
/// entry point and its span map, the FNV render cache, the extended
/// bridge protocol surface, and the view-model's epoch/revision
/// acceptance rules for md-content-changed.
/// </summary>
public sealed class MarkdownLiveRenderTests
{
    [Fact]
    public void RenderBlock_ParagraphAnchorsPointAtSourceText()
    {
        var service = new MarkdownRenderService();
        var slice = "正文 **粗体** 与 [链接](https://a.b) 尾";
        var result = service.RenderBlock(slice);

        Assert.Contains("<strong>粗体</strong>", result.Html);
        Assert.NotEmpty(result.SpanMap);
        // Anchors are sorted by text offset, and each anchor's source
        // offset lands on the source character that produced the text
        // at that text offset.
        for (var i = 1; i < result.SpanMap.Count; i++)
        {
            Assert.True(result.SpanMap[i].TextOffset > result.SpanMap[i - 1].TextOffset);
        }

        var plain = "正文 粗体 与 链接 尾";
        foreach (var anchor in result.SpanMap)
        {
            Assert.True(anchor.TextOffset < plain.Length);
            Assert.Equal(plain[anchor.TextOffset], slice[anchor.SourceOffset]);
        }
    }

    [Fact]
    public void RenderBlock_HeadingAndCodeAndTaskList_HaveAnchors()
    {
        var service = new MarkdownRenderService();
        Assert.NotEmpty(service.RenderBlock("# 标题 abc").SpanMap);
        Assert.NotEmpty(service.RenderBlock("```\ncode line\n```").SpanMap);
        var task = service.RenderBlock("- [ ] 任务一");
        Assert.Contains("checkbox", task.Html);
        Assert.Contains(task.SpanMap, a => a.SourceOffset >= 5);
    }

    [Fact]
    public void RenderBlock_FootnoteDefinition_GetsNoAnchorsInsideDefinition()
    {
        var service = new MarkdownRenderService();
        var slice = "正文[^1]续\n\n[^1]: 脚注内容在这里";
        var result = service.RenderBlock(slice);
        var definitionStart = slice.IndexOf("[^1]:", StringComparison.Ordinal);
        // Day-1 Span verification: footnote structures have missing /
        // bogus spans, so anchors must never point into the footnote
        // definition — the block degrades to block-start entry.
        Assert.DoesNotContain(result.SpanMap, a => a.SourceOffset >= definitionStart);
    }

    [Fact]
    public void RenderBlock_CacheReturnsSameInstance_ForSameSlice()
    {
        var service = new MarkdownRenderService();
        var first = service.RenderBlock("缓存 **测试**");
        var second = service.RenderBlock("缓存 **测试**");
        Assert.Same(first, second);
        Assert.NotSame(first, service.RenderBlock("缓存 **不同**"));
    }

    [Fact]
    public void EditorScript_NewHostCalls_AreBuiltCorrectly()
    {
        Assert.Equal("window.shiguang.getMdSource();", EditorScript.GetMdSource);
        Assert.Equal("window.shiguang.setDocumentMode(\"markdown\");", EditorScript.SetDocumentMode("markdown"));
        Assert.Equal(
            "window.shiguang.setMarkdownDocument(\"QUJD\", 7);",
            EditorScript.SetMarkdownDocument("QUJD", 7));
        Assert.Equal(
            "window.shiguang.applyMdBlockHtml(3, 7, \"QUJD\", \"[]\");",
            EditorScript.ApplyMdBlockHtml(3, 7, "QUJD", "[]"));
        Assert.Equal("window.shiguang.execMd(\"md-bold\");", EditorScript.ExecMd("md-bold"));
    }

    [Fact]
    public void Shell_HostSurface_CoversNewInvocations_AndMdRootExists()
    {
        var shell = EditorShell.LoadShellHtml();
        foreach (var function in new[]
                 {
                     "setDocumentMode", "setMarkdownDocument", "getMdSource", "applyMdBlockHtml", "execMd",
                 })
        {
            Assert.Contains($"{function}(", shell);
        }

        Assert.Contains("id=\"md-editor\"", shell);
        Assert.Contains("sg-md-block", shell);
    }

    [Fact]
    public void ViewModel_MdContentChanged_EnforcesEpochAndRevision()
    {
        var editor = new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository(),
            markdownRenderer: new MarkdownRenderService());
        var entry = new DiaryEntry
        {
            Title = "MD",
            Content = "# 标题\n\n原文。\n",
            EditorMode = EntryEditorMode.Markdown,
        };
        editor.LoadEntry(entry);
        var epoch = editor.BeginMarkdownDocument();

        Assert.True(editor.ApplyMarkdownContentChanged(epoch, 1, "# 标题\n\n改一。\n"));
        Assert.Equal("# 标题\n\n改一。\n", editor.MarkdownSource);
        // Replay / out-of-order revisions are rejected.
        Assert.False(editor.ApplyMarkdownContentChanged(epoch, 1, "# 标题\n\n回退。\n"));
        Assert.False(editor.ApplyMarkdownContentChanged(epoch, 0, "# 标题\n\n回退。\n"));
        // A stale epoch (previous document) is rejected even with a
        // higher revision.
        Assert.False(editor.ApplyMarkdownContentChanged(epoch - 1, 99, "旧文档"));
        Assert.Equal("# 标题\n\n改一。\n", editor.MarkdownSource);
        // The next document gets a fresh epoch; the old one dies.
        var epoch2 = editor.BeginMarkdownDocument();
        Assert.False(editor.ApplyMarkdownContentChanged(epoch, 2, "旧文档"));
        Assert.True(editor.ApplyMarkdownContentChanged(epoch2, 1, "# 标题\n\n新篇。\n"));
    }
}
