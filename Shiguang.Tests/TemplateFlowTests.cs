using Shiguang.App.ViewModels;

namespace Shiguang.Tests;

/// <summary>
/// The template application flow: creating an entry with
/// template content seeds a Markdown entry (legacy HTML template
/// content converts on the way in), and the mobile new-entry
/// sheet drives the same path.
/// </summary>
public sealed class TemplateFlowTests
{
    // A legacy HTML template: applied content lands as Markdown.
    private const string TemplateContent = "<h2>今日最重要的一件事</h2><p></p>";
    private const string SeededMarkdown = "## 今日最重要的一件事";

    [Fact]
    public async Task CreateNewEntryAsync_WithTemplateContent_SeedsContent()
    {
        var repository = new FakeDiaryRepository();
        var list = new DiaryListViewModel(repository);

        var entry = await list.CreateNewEntryAsync(TemplateContent);

        Assert.Equal(SeededMarkdown, entry.Content);
        Assert.Equal(SeededMarkdown, repository.Entries.Single().Content);
    }

    [Fact]
    public async Task CreateNewEntryAsync_WithoutTemplate_StaysBlank()
    {
        var repository = new FakeDiaryRepository();
        var list = new DiaryListViewModel(repository);

        var entry = await list.CreateNewEntryAsync();

        Assert.Equal(string.Empty, entry.Content);
    }

    [Fact]
    public async Task MobileSession_FabOpensSheet_PickTemplateCreatesSeededEntry()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService();
        var template = await templateService.CreateAsync("晨间计划", TemplateContent);
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);
        Assert.True(session.IsTemplateSheetOpen);
        Assert.False(session.IsEditorOpen);

        var item = session.TemplateLibrary!.Templates.Single();
        await session.PickTemplateCommand.ExecuteAsync(item);

        Assert.False(session.IsTemplateSheetOpen);
        Assert.True(session.IsEditorOpen);
        Assert.Equal(SeededMarkdown, repository.Entries.Single().Content);
    }

    [Fact]
    public async Task MobileSession_PickBlankCreatesBlankEntry()
    {
        var repository = new FakeDiaryRepository();
        var session = CreateSession(repository, new FakeTemplateService());

        await session.NewEntryCommand.ExecuteAsync(null);
        await session.PickBlankTemplateCommand.ExecuteAsync(null);

        Assert.True(session.IsEditorOpen);
        Assert.Equal(string.Empty, repository.Entries.Single().Content);
    }

    private static MobileEditorSessionViewModel CreateSession(
        FakeDiaryRepository repository, FakeTemplateService templateService)
    {
        var editor = new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
        var cardActions = new MobileCardActionsViewModel(
            repository,
            new FakeTagRepository(),
            new RecordingShareService(),
            new RecordingClipboardService());
        return new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            new FakeFilePickerService(),
            cardActions,
            templateService);
    }
}
