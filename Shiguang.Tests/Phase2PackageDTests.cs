using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Text;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Phase 2 package D (Markdown mode): mode persistence and restore,
/// the lossless Markdown write → save → reopen loop, the mode-switch
/// conversion rules (including the documented degradations), and the
/// Markdown render / plain-text services the mode is built on.
/// </summary>
public sealed class Phase2PackageDTests
{
    // ---- Mode persistence (migration v11 + repository round trip) ----

    [Fact]
    public async Task Repository_RoundTripsEditorMode()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), "shiguang-phase2d-" + Guid.NewGuid().ToString("N"), "diary.db");
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var markdownEntry = new DiaryEntry
        {
            Title = "MD",
            Content = "# 标题\n\n正文 **粗体**",
            EditorMode = EntryEditorMode.Markdown,
        };
        var richEntry = new DiaryEntry { Title = "RT", Content = "<p>正文</p>" };

        await repository.SaveAsync(markdownEntry);
        await repository.SaveAsync(richEntry);

        var loadedMarkdown = await repository.GetByIdAsync(markdownEntry.Id);
        var loadedRich = await repository.GetByIdAsync(richEntry.Id);
        Assert.NotNull(loadedMarkdown);
        Assert.Equal(EntryEditorMode.Markdown, loadedMarkdown.EditorMode);
        Assert.Equal("# 标题\n\n正文 **粗体**", loadedMarkdown.Content);
        Assert.NotNull(loadedRich);
        // Pre-existing / default entries are rich text (the v11 default).
        Assert.Equal(EntryEditorMode.RichText, loadedRich.EditorMode);
    }

    // ---- Editor view-model: restore, lossless loop, switching ----

    [Fact]
    public async Task Editor_LoadsMarkdownEntry_InMarkdownMode_AndSavesSourceVerbatim()
    {
        var editor = CreateEditor();
        var entry = new DiaryEntry
        {
            Title = "笔记",
            Content = "# 标题\n\n- 甲\n- 乙\n",
            EditorMode = EntryEditorMode.Markdown,
        };

        editor.LoadEntry(entry);
        Assert.True(editor.IsMarkdownMode);
        Assert.Equal(entry.Content, editor.MarkdownSource);

        editor.MarkdownSource = "# 标题\n\n改过的 **正文**。\n";
        await editor.SaveAsync();

        // The stored content is the source itself, byte for byte.
        Assert.Equal("# 标题\n\n改过的 **正文**。\n", entry.Content);
        Assert.Equal(EntryEditorMode.Markdown, entry.EditorMode);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task Editor_RichToMarkdown_RequiresConfirmation_ThenConverts()
    {
        var editor = CreateEditor();
        var entry = new DiaryEntry
        {
            Title = "富文本",
            Content = "<p>owner 是<strong>所属者</strong></p>",
        };
        editor.LoadEntry(entry);
        Assert.False(editor.IsMarkdownMode);

        editor.RequestModeSwitch(toMarkdown: true);
        Assert.True(editor.IsModeSwitchPromptOpen);
        Assert.Contains("Markdown", editor.ModeSwitchPromptText);
        Assert.False(editor.IsMarkdownMode); // nothing converted yet

        editor.ConfirmModeSwitchCommand.Execute(null);
        Assert.False(editor.IsModeSwitchPromptOpen);
        Assert.True(editor.IsMarkdownMode);
        Assert.Contains("owner 是**所属者**", editor.MarkdownSource);
        // The live preview is populated immediately after the switch.
        Assert.Contains("<strong>所属者</strong>", editor.MarkdownPreviewFragment);

        await editor.SaveAsync();
        Assert.Equal(EntryEditorMode.Markdown, entry.EditorMode);
        Assert.Equal(editor.MarkdownSource, entry.Content);
    }

    [Fact]
    public async Task Editor_ModeSwitch_CancelLeavesEverythingUntouched()
    {
        var editor = CreateEditor();
        var entry = new DiaryEntry { Title = "t", Content = "<p>正文</p>" };
        editor.LoadEntry(entry);

        editor.RequestModeSwitch(toMarkdown: true);
        editor.CancelModeSwitchCommand.Execute(null);

        Assert.False(editor.IsModeSwitchPromptOpen);
        Assert.False(editor.IsMarkdownMode);
        Assert.Equal("<p>正文</p>", entry.Content);
    }

    [Fact]
    public async Task Editor_MarkdownToRich_RendersHtml()
    {
        var editor = CreateEditor();
        var entry = new DiaryEntry
        {
            Title = "t",
            Content = "正文 **粗体** 与 `code`",
            EditorMode = EntryEditorMode.Markdown,
        };
        editor.LoadEntry(entry);

        editor.RequestModeSwitch(toMarkdown: false);
        editor.ConfirmModeSwitchCommand.Execute(null);

        Assert.False(editor.IsMarkdownMode);
        Assert.Contains("<strong>粗体</strong>", editor.Content);
        Assert.Contains("<code>code</code>", editor.Content);

        await editor.SaveAsync();
        Assert.Equal(EntryEditorMode.RichText, entry.EditorMode);
    }

    [Fact]
    public void Editor_SaveAsTemplate_FromMarkdownEntry_ProducesHtml()
    {
        var editor = CreateEditor();
        var entry = new DiaryEntry
        {
            Title = "t",
            Content = "正文 **粗体**",
            EditorMode = EntryEditorMode.Markdown,
        };
        editor.LoadEntry(entry);

        var templateContent = editor.GetTemplateContent();

        Assert.Contains("<strong>粗体</strong>", templateContent);
        Assert.DoesNotContain("**", templateContent);
    }

    // ---- Conversion rules (HTML → Markdown, incl. degradations) ----

    [Fact]
    public void ConvertBody_ConvertsStrikeLinksInlineCodeAndOrderedLists()
    {
        var html = "<p><s>删</s> <a href=\"https://example.com\">链接</a> <code>x = 1</code></p>"
            + "<ol><li>一</li><li>二</li><li>三</li></ol>";

        var markdown = EntryMarkdownExporter.ConvertBody(html);

        Assert.Contains("~~删~~", markdown);
        Assert.Contains("[链接](https://example.com)", markdown);
        Assert.Contains("`x = 1`", markdown);
        Assert.Contains("1. 一", markdown);
        Assert.Contains("2. 二", markdown);
        Assert.Contains("3. 三", markdown);
    }

    [Fact]
    public void ConvertBody_DegradesUnderlineAndColor_KeepingText()
    {
        var html = "<p><u>下划线</u> <span style=\"color:#f00\">红色</span></p>";

        var markdown = EntryMarkdownExporter.ConvertBody(html);

        Assert.Contains("下划线", markdown);
        Assert.Contains("红色", markdown);
        Assert.DoesNotContain("<u>", markdown);
        Assert.DoesNotContain("color", markdown);
    }

    [Fact]
    public void ConvertBody_DegradesTablesToPipeSeparatedLines()
    {
        var html = "<table><tr><td>甲</td><td>乙</td></tr><tr><td>丙</td><td>丁</td></tr></table>";

        var markdown = EntryMarkdownExporter.ConvertBody(html);

        Assert.Contains("甲 | 乙", markdown);
        Assert.Contains("丙 | 丁", markdown);
    }

    // ---- Render + plain-text services ----

    [Fact]
    public void MarkdownRenderService_RendersAdvancedMarkdown()
    {
        var service = new MarkdownRenderService();

        var html = service.RenderPreview("# 标题\n\n正文 **粗体** ~~删除~~\n\n| A | B |\n|---|---|\n| 1 | 2 |");

        Assert.Contains("<h1", html);
        Assert.Contains("<strong>粗体</strong>", html);
        Assert.Contains("<del>删除</del>", html);
        Assert.Contains("<table>", html);
        Assert.Equal(string.Empty, service.RenderPreview("  "));
    }

    [Fact]
    public void MarkdownPlainText_StripsSyntaxKeepingText()
    {
        var plain = MarkdownPlainText.Strip("# 标题\n\n正文 **粗体** [链接](https://x) ![图](a.png)\n\n- 项一\n1. 项二");

        Assert.Contains("标题", plain);
        Assert.Contains("正文 粗体 链接 图", plain);
        Assert.Contains("项一", plain);
        Assert.Contains("项二", plain);
        Assert.DoesNotContain("#", plain);
        Assert.DoesNotContain("**", plain);
        Assert.DoesNotContain("](", plain);
    }

    private static DiaryEditorViewModel CreateEditor()
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository(),
            markdownRenderer: new MarkdownRenderService());
    }
}
