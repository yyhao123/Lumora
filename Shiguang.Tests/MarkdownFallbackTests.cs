using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;

namespace Shiguang.Tests;

/// <summary>
/// The mode-model corrections of the MDLive fallback: empty entries
/// switch mode without the degradation prompt, blank creation can
/// pick Markdown and remembers the choice, and the native surface's
/// source (the MarkdownSource property the TextBox binds to) saves
/// byte-for-byte through the existing path.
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
    public void EmptyRichEntry_SwitchesToMarkdown_WithoutPrompt()
    {
        var editor = CreateEditor(new FakeDiaryRepository());
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "<p><br></p>" });

        editor.RequestModeSwitch(toMarkdown: true);

        Assert.False(editor.IsModeSwitchPromptOpen);
        Assert.True(editor.IsMarkdownMode);
        Assert.Equal(string.Empty, editor.MarkdownSource);
    }

    [Fact]
    public void EmptyMarkdownEntry_SwitchesToRich_WithoutPrompt()
    {
        var editor = CreateEditor(new FakeDiaryRepository());
        editor.LoadEntry(new DiaryEntry
        {
            Title = "t",
            Content = "  \n",
            EditorMode = EntryEditorMode.Markdown,
        });

        editor.RequestModeSwitch(toMarkdown: false);

        Assert.False(editor.IsModeSwitchPromptOpen);
        Assert.False(editor.IsMarkdownMode);
    }

    [Fact]
    public void NonEmptyRichEntry_StillRequiresConfirmation()
    {
        var editor = CreateEditor(new FakeDiaryRepository());
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "<p>有正文</p>" });

        editor.RequestModeSwitch(toMarkdown: true);

        Assert.True(editor.IsModeSwitchPromptOpen);
        Assert.False(editor.IsMarkdownMode);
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
    public async Task Session_BlankCreation_UsesChosenMode_AndPersistsChoice()
    {
        var repository = new FakeDiaryRepository();
        var settings = new FakeSettingsService();
        var editor = CreateEditor(repository);
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            new FakeFilePickerService(),
            new MobileCardActionsViewModel(
                repository, new FakeTagRepository(),
                new RecordingShareService(), new RecordingClipboardService()),
            settingsService: settings);

        session.SelectNewEntryMarkdownCommand.Execute(null);
        Assert.True(session.NewEntryUsesMarkdown);
        Assert.Equal(
            nameof(EntryEditorMode.Markdown),
            await settings.GetAsync(SettingKeys.NewEntryEditorMode, string.Empty));

        await session.CreateEntryForDateAsync(
            new DateOnly(2026, 12, 8), null,
            session.NewEntryUsesMarkdown ? EntryEditorMode.Markdown : EntryEditorMode.RichText);

        Assert.True(session.IsEditorOpen);
        Assert.True(editor.IsMarkdownMode);
        var created = Assert.Single(repository.Entries);
        Assert.Equal(EntryEditorMode.Markdown, created.EditorMode);
    }

    [Fact]
    public async Task Session_TemplateSheet_RemembersLastModeChoice()
    {
        var repository = new FakeDiaryRepository();
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.NewEntryEditorMode, nameof(EntryEditorMode.Markdown));
        var editor = CreateEditor(repository);
        var session = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            new FakeFilePickerService(),
            new MobileCardActionsViewModel(
                repository, new FakeTagRepository(),
                new RecordingShareService(), new RecordingClipboardService()),
            settingsService: settings);

        await session.NewEntryCommand.ExecuteAsync(null);

        Assert.True(session.IsTemplateSheetOpen);
        Assert.True(session.NewEntryUsesMarkdown);
    }
}
