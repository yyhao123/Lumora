using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;

namespace Shiguang.Tests;

/// <summary>
/// Markdown-unique model: wysiwyg ↔ source is a view switch over
/// the same stored Markdown (never a conversion, never dirty),
/// legacy rich-text entries have no source view, and blank
/// creation is always Markdown — no format choice anywhere.
/// </summary>
public sealed class MarkdownFallbackTests
{
    private static DiaryEditorViewModel CreateEditor(FakeDiaryRepository repository)
    {
        return new DiaryEditorViewModel(
            repository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository(),
            markdownRenderer: new MarkdownRenderService());
    }

    [Fact]
    public void SourceViewToggle_IsViewOnly_NeverDirties()
    {
        var editor = CreateEditor(new FakeDiaryRepository());
        editor.LoadEntry(new DiaryEntry
        {
            Title = "t",
            Content = "# 标题\n\n正文 **加粗**\n",
            EditorMode = EntryEditorMode.Markdown,
        });

        editor.ToggleSourceViewCommand.Execute(null);
        Assert.True(editor.IsSourceView);
        Assert.False(editor.IsDirty);
        Assert.Equal("# 标题\n\n正文 **加粗**\n", editor.MarkdownSource);

        editor.ToggleSourceViewCommand.Execute(null);
        Assert.False(editor.IsSourceView);
        Assert.False(editor.IsDirty);
        Assert.Equal("# 标题\n\n正文 **加粗**\n", editor.MarkdownSource);
    }

    [Fact]
    public void LegacyRichEntry_HasNoSourceView_AndStaysRichUntilEditedSave()
    {
        var editor = CreateEditor(new FakeDiaryRepository());
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "<p>有正文</p>" });

        Assert.True(editor.IsLegacyRichText);
        editor.ToggleSourceViewCommand.Execute(null);
        Assert.False(editor.IsSourceView);
        Assert.False(editor.IsMarkdownMode);
        Assert.False(editor.IsConversionBannerVisible);
    }

    [Fact]
    public async Task NativeSurfaceSource_SavesVerbatim()
    {
        var repository = new FakeDiaryRepository();
        var editor = CreateEditor(repository);
        var entry = new DiaryEntry
        {
            Title = "t",
            Content = "# 旧标题\n",
            EditorMode = EntryEditorMode.Markdown,
        };
        editor.LoadEntry(entry);

        // What the native TextBox binding delivers while typing.
        editor.MarkdownSource = "# 旧标题\n\n- [ ] 待办一\n- [x] 待办二\n\n行尾空格  \n";
        await editor.SaveAsync();

        var stored = Assert.Single(repository.Entries);
        Assert.Equal(EntryEditorMode.Markdown, stored.EditorMode);
        Assert.Equal("# 旧标题\n\n- [ ] 待办一\n- [x] 待办二\n\n行尾空格  \n", stored.Content);
    }

    [Fact]
    public async Task Session_BlankCreation_IsAlwaysMarkdown()
    {
        var repository = new FakeDiaryRepository();
        var editor = CreateEditor(repository);
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            new FakeFilePickerService(),
            new MobileCardActionsViewModel(
                repository, new FakeTagRepository(),
                new RecordingShareService(), new RecordingClipboardService()),
            settingsService: new FakeSettingsService());

        await session.CreateEntryForDateAsync(new DateOnly(2026, 12, 8));

        Assert.True(session.IsEditorOpen);
        Assert.True(editor.IsMarkdownMode);
        var created = Assert.Single(repository.Entries);
        Assert.Equal(EntryEditorMode.Markdown, created.EditorMode);
    }

    [Fact]
    public async Task Session_NewEntry_DirectToEditorWithoutFormatChoice()
    {
        var repository = new FakeDiaryRepository();
        var editor = CreateEditor(repository);
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            new FakeFilePickerService(),
            new MobileCardActionsViewModel(
                repository, new FakeTagRepository(),
                new RecordingShareService(), new RecordingClipboardService()),
            settingsService: new FakeSettingsService());

        await session.NewEntryCommand.ExecuteAsync(null);

        // 写日记直达编辑页 (2026-12-24): no template sheet and
        // no format choice before the blank Markdown page.
        Assert.False(session.IsTemplateSheetOpen);
        Assert.True(session.IsEditorOpen);
        Assert.True(editor.IsMarkdownMode);
    }
}
