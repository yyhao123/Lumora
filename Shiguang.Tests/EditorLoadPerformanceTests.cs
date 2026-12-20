using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// Editor open performance + stale-content guards (2026-12-20):
/// image-bearing entries were slow to open because the same
/// attachments were read/base64-inlined three times before the
/// editor showed (rich HTML form for a hidden surface, preview
/// fragment nobody sees, then the wysiwyg apply), the apply
/// read-back transferred the whole document back, and reopening
/// could flash the previous entry while the new document was
/// still being pushed into the page.
/// </summary>
public sealed class EditorLoadPerformanceTests
{
    [Fact]
    public void ApplyVerification_LengthReadBack_RetriesOnlyOnEmptyPage()
    {
        Assert.True(VditorApplyVerification.NeedsRetryByLength("你好。", 0));
        Assert.False(VditorApplyVerification.NeedsRetryByLength("你好。", 3));
        // Unreadable length (-1) is treated as landed, never as a
        // reason to re-push a multi-megabyte document.
        Assert.False(VditorApplyVerification.NeedsRetryByLength("你好。", -1));
        Assert.False(VditorApplyVerification.NeedsRetryByLength(string.Empty, 0));
        Assert.Contains("trim().length", VditorScript.GetValueTrimmedLength);
    }

    [Fact]
    public void LoadEntry_MarkdownEntry_SkipsRichHtmlConversionAndPreviewRender()
    {
        var editor = CreateEditor();
        var generation = editor.DocumentGeneration;

        editor.LoadEntry(new DiaryEntry
        {
            Id = Guid.NewGuid(),
            Title = "带图日记",
            Content = "正文\n\n![image](attachments/abc/photo.png)",
            EditorMode = EntryEditorMode.Markdown,
        });

        // No rich form is built for the hidden rich surface, and
        // the preview fragment is not rendered until asked.
        Assert.Equal(string.Empty, editor.EditorHtml);
        Assert.Equal(string.Empty, editor.MarkdownPreviewFragment);
        Assert.Equal(generation + 1, editor.DocumentGeneration);

        editor.EnsureMarkdownPreview();
        // No renderer wired in this fixture: still empty, but the
        // call is the lazy-build entry point and must not throw.
        Assert.Equal(string.Empty, editor.MarkdownPreviewFragment);
    }

    [Fact]
    public void LoadEntry_RichEntry_StillBuildsRichHtml()
    {
        var editor = CreateEditor();

        editor.LoadEntry(new DiaryEntry
        {
            Id = Guid.NewGuid(),
            Title = "旧富文本",
            Content = "<p>原文</p>",
            EditorMode = EntryEditorMode.RichText,
        });

        Assert.Equal("<p>原文</p>", editor.EditorHtml);
    }

    [Fact]
    public void LoadEntry_EachLoad_BumpsDocumentGeneration()
    {
        var editor = CreateEditor();
        var first = new DiaryEntry { Id = Guid.NewGuid(), Content = "一", EditorMode = EntryEditorMode.Markdown };
        var second = new DiaryEntry { Id = Guid.NewGuid(), Content = "二", EditorMode = EntryEditorMode.Markdown };

        editor.LoadEntry(first);
        var afterFirst = editor.DocumentGeneration;
        editor.LoadEntry(second);

        Assert.Equal(afterFirst + 1, editor.DocumentGeneration);
    }

    private static DiaryEditorViewModel CreateEditor()
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }
}
