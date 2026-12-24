using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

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

    // 2026-12-24 user: 写日记先弹模板页多一步。Now 写日记 goes
    // straight to a blank editor page; templates are picked from
    // the in-editor 「选择模板」 capsule while the body is still
    // untouched, and typing hides the capsule.
    [Fact]
    public async Task MobileSession_NewEntryDirectToBlankEditor_PickTemplateAppliesInPlace()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService();
        await templateService.CreateAsync("晨间计划", TemplateContent);
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);
        Assert.False(session.IsTemplateSheetOpen);
        Assert.True(session.IsEditorOpen);
        Assert.True(session.ShowTemplateEntry);
        var created = repository.Entries.Single();
        Assert.Equal(string.Empty, created.Content);

        await session.OpenTemplateSheetCommand.ExecuteAsync(null);
        Assert.True(session.IsTemplateSheetOpen);
        var item = session.TemplateLibrary!.Templates.Single();
        session.PickTemplateCommand.Execute(item);

        Assert.False(session.IsTemplateSheetOpen);
        Assert.True(session.IsEditorOpen);
        // Same entry, template applied in place.
        Assert.Equal(created.Id, session.DiaryEditor.CurrentEntryId);
        Assert.Equal(SeededMarkdown, session.DiaryEditor.MarkdownSource);
        // Still untouched seed: capsule stays for re-picking.
        Assert.True(session.ShowTemplateEntry);

        // First real keystroke hides the capsule.
        session.DiaryEditor.MarkdownSource = SeededMarkdown + "\n今天先做这一件。";
        Assert.False(session.ShowTemplateEntry);
    }

    [Fact]
    public async Task MobileSession_PickBlankClearsAppliedTemplate()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService();
        await templateService.CreateAsync("晨间计划", TemplateContent);
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);
        await session.OpenTemplateSheetCommand.ExecuteAsync(null);
        session.PickTemplateCommand.Execute(
            session.TemplateLibrary!.Templates.Single());
        Assert.Equal(SeededMarkdown, session.DiaryEditor.MarkdownSource);

        await session.OpenTemplateSheetCommand.ExecuteAsync(null);
        session.PickBlankTemplateCommand.Execute(null);
        Assert.Equal(string.Empty, session.DiaryEditor.MarkdownSource);
        Assert.True(session.ShowTemplateEntry);
    }

    [Fact]
    public async Task MobileSession_DefaultTemplateSeedsDirectly_NoSheet()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService();
        var template = await templateService.CreateAsync("晨间计划", TemplateContent);
        await templateService.SetDefaultAsync(template.Id);
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);

        Assert.False(session.IsTemplateSheetOpen);
        Assert.True(session.IsEditorOpen);
        Assert.Equal(SeededMarkdown, repository.Entries.Single().Content);
        Assert.Equal(SeededMarkdown, session.DiaryEditor.MarkdownSource);
    }

    [Fact]
    public async Task MobileSession_DefaultLookupFails_OpensBlankAnyway()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService
        {
            DefaultFailure = new InvalidOperationException("database is locked"),
        };
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);

        Assert.True(session.IsEditorOpen);
        Assert.Equal(string.Empty, repository.Entries.Single().Content);
        Assert.True(session.ShowTemplateEntry);
    }

    // 2026-12-24 device: 写日记 took ~2 s to open — the tap
    // awaited the default-template lookup (SQLite read queued
    // behind a sync write lock, up to its timeout). Now the
    // editor opens immediately on a cold cache and the default
    // applies in place when the lookup lands, untouched only.
    [Fact]
    public async Task MobileSession_SlowDefaultLookup_EditorOpensFirst_AppliesWhenLands()
    {
        var repository = new FakeDiaryRepository();
        var gate = new TaskCompletionSource();
        var templateService = new FakeTemplateService { DefaultGate = gate };
        var template = await templateService.CreateAsync("晨间计划", TemplateContent);
        await templateService.SetDefaultAsync(template.Id);
        var session = CreateSession(repository, templateService);
        var commands = new List<string>();
        session.DiaryEditor.EditorCommandRequested += (_, command) => commands.Add(command);

        // Completes while the lookup is still parked on the gate:
        // navigation never waits for it.
        await session.NewEntryCommand.ExecuteAsync(null);
        Assert.True(session.IsEditorOpen);
        Assert.Equal(string.Empty, session.DiaryEditor.MarkdownSource);
        // Just-created entry focuses the body (caret + keyboard).
        Assert.Contains("focus", commands);

        gate.SetResult();
        await WaitUntilAsync(
            () => session.DiaryEditor.MarkdownSource == SeededMarkdown,
            "default template to apply in place");
        Assert.True(session.ShowTemplateEntry);
    }

    [Fact]
    public async Task MobileSession_SlowDefaultLookup_TypingFirst_NotOverwritten()
    {
        var repository = new FakeDiaryRepository();
        var gate = new TaskCompletionSource();
        var templateService = new FakeTemplateService { DefaultGate = gate };
        var template = await templateService.CreateAsync("晨间计划", TemplateContent);
        await templateService.SetDefaultAsync(template.Id);
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);
        session.DiaryEditor.MarkdownSource = "先写了自己的。";
        gate.SetResult();

        // Give the landing lookup its chance, then prove the
        // typed body survived.
        await Task.Delay(200);
        Assert.Equal("先写了自己的。", session.DiaryEditor.MarkdownSource);
    }

    // 2026-12-24 device: side-swipe in the editor appeared dead
    // for ~8 s — Back awaited the blank-draft discard (pending
    // autosave + SQLite delete behind a write lock) with the
    // page still up. The page now closes first; the discard
    // lands behind the list and Closed fires after it.
    [Fact]
    public async Task MobileSession_Back_ClosesPageBeforeDiscardLands()
    {
        var repository = new FakeDiaryRepository();
        var session = CreateSession(repository, new FakeTemplateService());
        await session.NewEntryCommand.ExecuteAsync(null);
        Assert.True(session.IsEditorOpen);

        var gate = new TaskCompletionSource();
        repository.DiscardGate = gate;
        var closed = false;
        session.Closed += (_, _) => closed = true;

        var back = session.BackCommand.ExecuteAsync(null);
        // Page is gone while the discard is still parked.
        Assert.False(session.IsEditorOpen);
        Assert.True(session.IsClosing);
        Assert.False(closed);

        gate.SetResult();
        await back;
        Assert.False(session.IsClosing);
        Assert.True(closed);
        Assert.Empty(repository.Entries);
        Assert.Single(repository.DiscardedIds);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), $"timed out waiting for {what}");
    }

    // Blank exit leaves nothing: no entry row, no recycle-bin
    // row — the draft is discarded tracelessly.
    [Fact]
    public async Task MobileSession_BlankExitDiscardsDraft()
    {
        var repository = new FakeDiaryRepository();
        var session = CreateSession(repository, new FakeTemplateService());

        await session.NewEntryCommand.ExecuteAsync(null);
        var draftId = repository.Entries.Single().Id;
        await session.BackCommand.ExecuteAsync(null);

        Assert.False(session.IsEditorOpen);
        Assert.Empty(repository.Entries);
        Assert.Equal([draftId], repository.DiscardedIds);
    }

    // A default-template seed alone is not content: leaving it
    // untouched discards too. Typing anything keeps the entry.
    [Fact]
    public async Task MobileSession_UntouchedTemplateSeedExitDiscards_TypedExitKeeps()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService();
        var template = await templateService.CreateAsync("晨间计划", TemplateContent);
        await templateService.SetDefaultAsync(template.Id);
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);
        await session.BackCommand.ExecuteAsync(null);
        Assert.Empty(repository.Entries);
        Assert.Single(repository.DiscardedIds);

        await session.NewEntryCommand.ExecuteAsync(null);
        session.DiaryEditor.MarkdownSource = SeededMarkdown + "\n写了。";
        await session.BackCommand.ExecuteAsync(null);
        Assert.Single(repository.Entries);
        Assert.Single(repository.DiscardedIds);
    }

    // Opening an existing entry never shows the capsule and
    // leaving it (even empty) never discards it.
    [Fact]
    public async Task MobileSession_ExistingEntry_NoCapsuleNoDiscard()
    {
        var repository = new FakeDiaryRepository();
        var session = CreateSession(repository, new FakeTemplateService());
        var existing = new DiaryEntry
        {
            Title = Shiguang.App.Localization.UiFormat.UntitledSentinel,
            Content = string.Empty,
            DiaryDate = DateOnly.FromDateTime(DateTime.Now),
        };
        repository.Entries.Add(existing);

        await session.OpenEntryAsync(existing.Id);
        Assert.True(session.IsEditorOpen);
        Assert.False(session.ShowTemplateEntry);

        await session.BackCommand.ExecuteAsync(null);
        Assert.Single(repository.Entries);
        Assert.Empty(repository.DiscardedIds);
    }

    // The in-editor sheet still opens first and loads after: a
    // locked/throwing template store reports the failure and the
    // blank row stays usable.
    [Fact]
    public async Task MobileSession_TemplateLoadThrows_SheetStillOpensAndBlankWorks()
    {
        var repository = new FakeDiaryRepository();
        var templateService = new FakeTemplateService
        {
            ListFailure = new InvalidOperationException("database is locked"),
        };
        var session = CreateSession(repository, templateService);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        await session.NewEntryCommand.ExecuteAsync(null);
        Assert.True(session.IsEditorOpen);

        await session.OpenTemplateSheetCommand.ExecuteAsync(null);
        Assert.True(session.IsTemplateSheetOpen);
        Assert.NotNull(status);

        session.PickBlankTemplateCommand.Execute(null);
        Assert.False(session.IsTemplateSheetOpen);
        Assert.True(session.IsEditorOpen);
        Assert.Single(repository.Entries);
    }

    [Fact]
    public async Task MobileSession_TemplateLoadHangs_SheetOpensBeforeLoadFinishes()
    {
        var repository = new FakeDiaryRepository();
        var gate = new TaskCompletionSource();
        var templateService = new FakeTemplateService { ListGate = gate };
        var session = CreateSession(repository, templateService);

        await session.NewEntryCommand.ExecuteAsync(null);
        var open = session.OpenTemplateSheetCommand.ExecuteAsync(null);
        // Sheet is up while the load is still parked on the gate.
        Assert.True(session.IsTemplateSheetOpen);

        gate.SetResult();
        await open;
        Assert.True(session.IsTemplateSheetOpen);
    }

    // Real repository: discarding a never-synced draft erases
    // the row AND its dirty sync mark (no pending, no recycle
    // bin); an entry that already synced refuses traceless
    // discard so the caller propagates a tombstone instead.
    [Fact]
    public async Task Repository_DiscardEntry_ErasesDraftAndSyncMark_RefusesSynced()
    {
        var databasePath = Path.Combine(Path.GetTempPath(),
            $"shiguang-discard-{Guid.NewGuid():N}.db");
        try
        {
            var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
            var draft = new DiaryEntry
            {
                Title = "Untitled",
                Content = string.Empty,
                DiaryDate = DateOnly.FromDateTime(DateTime.Now),
            };
            await repository.SaveAsync(draft);
            Assert.Equal(1, await CountRowsAsync(databasePath,
                "SELECT COUNT(*) FROM SyncState WHERE ObjectId = $id", draft.Id));

            Assert.True(await repository.DiscardEntryAsync(draft.Id));
            Assert.Null(await repository.GetByIdAsync(draft.Id));
            Assert.Empty(await repository.ListDeletedAsync());
            Assert.Equal(0, await CountRowsAsync(databasePath,
                "SELECT COUNT(*) FROM SyncState WHERE ObjectId = $id", draft.Id));
            Assert.Equal(0, await CountRowsAsync(databasePath,
                "SELECT COUNT(*) FROM SyncTombstones WHERE ObjectId = $id", draft.Id));

            var synced = new DiaryEntry
            {
                Title = "Untitled",
                Content = string.Empty,
                DiaryDate = DateOnly.FromDateTime(DateTime.Now),
            };
            await repository.SaveAsync(synced);
            await ExecuteAsync(databasePath,
                "UPDATE SyncState SET LastSyncedHash = 'abc' WHERE ObjectId = $id",
                synced.Id);
            Assert.False(await repository.DiscardEntryAsync(synced.Id));
            Assert.NotNull(await repository.GetByIdAsync(synced.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(databasePath);
        }
    }

    private static async Task<long> CountRowsAsync(
        string databasePath, string sql, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString("D").ToLowerInvariant());
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string databasePath, string sql, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString("D").ToLowerInvariant());
        await command.ExecuteNonQueryAsync();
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
