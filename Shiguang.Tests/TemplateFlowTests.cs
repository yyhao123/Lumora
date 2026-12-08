using Shiguang.App.ViewModels;

namespace Shiguang.Tests;

/// <summary>
/// The template application flow (Phase 2 package B): creating an
/// entry with template content seeds the entry's stored-format
/// content, and the mobile new-entry sheet drives the same path.
/// </summary>
public sealed class TemplateFlowTests
{
    private const string TemplateContent = "<h2>今日最重要的一件事</h2><p></p>";

    [Fact]
    public async Task CreateNewEntryAsync_WithTemplateContent_SeedsContent()
    {
        var repository = new FakeDiaryRepository();
        var list = new DiaryListViewModel(repository);

        var entry = await list.CreateNewEntryAsync(TemplateContent);

        Assert.Equal(TemplateContent, entry.Content);
        Assert.Equal(TemplateContent, repository.Entries.Single().Content);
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
        Assert.Equal(TemplateContent, repository.Entries.Single().Content);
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
