using FuX.Core.Aot.Localization;
using Microsoft.Data.Sqlite;
using Shiguang.App.Localization;
using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Recycle bin coverage: the repository's deleted-list / restore / purge
/// operations against a real SQLite database, and the mobile recycle-bin
/// view-model (two-step purge guards included) against the in-memory fake.
/// </summary>
public sealed class RecycleBinTests
{
    // ---- Repository (real SQLite) ----

    [Fact]
    public async Task ListDeletedAsync_ReturnsOnlyDeleted_MostRecentlyDeletedFirst()
    {
        var repository = NewRepository();
        var live = Entry("live", new DateOnly(2026, 6, 1));
        var older = Entry("older deleted", new DateOnly(2026, 6, 2));
        var newer = Entry("newer deleted", new DateOnly(2026, 6, 3));
        await repository.SaveAsync(live);
        await repository.SaveAsync(older);
        await repository.SaveAsync(newer);

        await repository.DeleteAsync(older.Id);
        // Make the deletion timestamps deterministically ordered.
        await Task.Delay(20);
        await repository.DeleteAsync(newer.Id);

        var deleted = await repository.ListDeletedAsync();

        Assert.Equal(2, deleted.Count);
        Assert.Equal(newer.Id, deleted[0].Id);
        Assert.Equal(older.Id, deleted[1].Id);
        Assert.All(deleted, entry => Assert.NotNull(entry.DeletedAt));
    }

    [Fact]
    public async Task RestoreAsync_ClearsDeletedAt_EntryReturnsToLiveLists()
    {
        var repository = NewRepository();
        var entry = Entry("restore me", new DateOnly(2026, 6, 10));
        await repository.SaveAsync(entry);
        await repository.DeleteAsync(entry.Id);
        Assert.Empty(await repository.ListAsync());

        await repository.RestoreAsync(entry.Id);

        var restored = Assert.Single(await repository.ListAsync());
        Assert.Equal(entry.Id, restored.Id);
        Assert.Null(restored.DeletedAt);
        Assert.NotNull(await repository.GetByIdAsync(entry.Id));
        Assert.Empty(await repository.ListDeletedAsync());
    }

    [Fact]
    public async Task DeletePermanentlyAsync_RemovesRowTagLinksAndAttachments()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var entry = Entry("purge me", new DateOnly(2026, 6, 11));
        await repository.SaveAsync(entry);
        await repository.DeleteAsync(entry.Id);

        // Attach dependent rows directly (tag link + attachment record).
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO DiaryTags (Id, Name) VALUES ('tag-1', 'purge-tag');
                INSERT INTO DiaryEntryTags (EntryId, TagId) VALUES ($id, 'tag-1');
                INSERT INTO DiaryAttachments (Id, DiaryEntryId, FileName, LocalPath, ContentType, CreatedAt)
                VALUES ('att-1', $id, 'a.png', 'attachments/a.png', 'image/png', '2026-06-11T00:00:00.0000000+00:00');
                """;
            command.Parameters.AddWithValue("$id", entry.Id.ToString());
            await command.ExecuteNonQueryAsync();
        }

        await repository.DeletePermanentlyAsync(entry.Id);

        Assert.Empty(await repository.ListDeletedAsync());
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            Assert.Equal(0L, await CountAsync(connection, "SELECT COUNT(*) FROM DiaryEntries WHERE Id = $id;", entry.Id));
            Assert.Equal(0L, await CountAsync(connection, "SELECT COUNT(*) FROM DiaryEntryTags WHERE EntryId = $id;", entry.Id));
            Assert.Equal(0L, await CountAsync(connection, "SELECT COUNT(*) FROM DiaryAttachments WHERE DiaryEntryId = $id;", entry.Id));
        }
    }

    [Fact]
    public async Task DeletePermanentlyAsync_OnLiveEntry_LeavesItUntouched()
    {
        var repository = NewRepository();
        var entry = Entry("still live", new DateOnly(2026, 6, 12));
        await repository.SaveAsync(entry);

        await repository.DeletePermanentlyAsync(entry.Id);

        var live = Assert.Single(await repository.ListAsync());
        Assert.Equal(entry.Id, live.Id);
    }

    // ---- View-model (in-memory fake) ----

    [Fact]
    public async Task ViewModel_Refresh_ListsDeletedEntriesOnly()
    {
        var repository = new FakeDiaryRepository();
        repository.Entries.Add(Entry("live", new DateOnly(2026, 6, 1)));
        var deleted = Entry("gone", new DateOnly(2026, 6, 2));
        deleted.DeletedAt = new DateTimeOffset(2026, 6, 5, 10, 30, 0, TimeSpan.Zero);
        repository.Entries.Add(deleted);
        var viewModel = new MobileRecycleBinViewModel(repository);

        await viewModel.RefreshAsync();

        var item = Assert.Single(viewModel.Items);
        Assert.Equal("gone", item.Title);
        Assert.Equal(UiFormat.Date(LocalizationService.Instance, new DateOnly(2026, 6, 2)), item.DiaryDateText);
        Assert.True(viewModel.HasItems);
        Assert.False(viewModel.IsEmpty);
    }

    [Fact]
    public async Task ViewModel_Restore_ReturnsEntryToLiveList_AndRaisesMutated()
    {
        var repository = new FakeDiaryRepository();
        var deleted = Entry("back again", new DateOnly(2026, 6, 3));
        deleted.DeletedAt = DateTimeOffset.UtcNow;
        repository.Entries.Add(deleted);
        var viewModel = new MobileRecycleBinViewModel(repository);
        var mutated = false;
        viewModel.Mutated += (_, _) => mutated = true;
        await viewModel.RefreshAsync();

        await viewModel.RestoreCommand.ExecuteAsync(viewModel.Items[0]);

        Assert.Empty(viewModel.Items);
        Assert.True(viewModel.IsEmpty);
        Assert.True(mutated);
        Assert.Null(repository.Entries[0].DeletedAt);
    }

    [Fact]
    public async Task ViewModel_PermanentDelete_RequiresTwoTaps()
    {
        var repository = new FakeDiaryRepository();
        var deleted = Entry("purge", new DateOnly(2026, 6, 4));
        deleted.DeletedAt = DateTimeOffset.UtcNow;
        repository.Entries.Add(deleted);
        var viewModel = new MobileRecycleBinViewModel(repository);
        await viewModel.RefreshAsync();
        var item = viewModel.Items[0];

        // First tap only arms the row.
        await viewModel.DeleteCommand.ExecuteAsync(item);
        Assert.True(item.ConfirmingDelete);
        Assert.Equal("确认彻底删除？", item.DeleteButtonText);
        Assert.Single(repository.Entries);
        Assert.Single(viewModel.Items);

        // Second tap purges.
        await viewModel.DeleteCommand.ExecuteAsync(item);
        Assert.Empty(repository.Entries);
        Assert.Empty(viewModel.Items);
    }

    [Fact]
    public async Task ViewModel_EmptyBin_RequiresTwoTaps_ThenPurgesEverything()
    {
        var repository = new FakeDiaryRepository();
        foreach (var title in new[] { "one", "two" })
        {
            var entry = Entry(title, new DateOnly(2026, 6, 5));
            entry.DeletedAt = DateTimeOffset.UtcNow;
            repository.Entries.Add(entry);
        }

        var viewModel = new MobileRecycleBinViewModel(repository);
        await viewModel.RefreshAsync();

        await viewModel.EmptyCommand.ExecuteAsync(null);
        Assert.True(viewModel.ConfirmingEmpty);
        Assert.Equal(2, repository.Entries.Count);

        await viewModel.EmptyCommand.ExecuteAsync(null);
        Assert.Empty(repository.Entries);
        Assert.Empty(viewModel.Items);
        Assert.False(viewModel.ConfirmingEmpty);
    }

    private static SqliteDiaryRepository NewRepository()
    {
        return new SqliteDiaryRepository(new StorageOptions(NewDatabasePath()));
    }

    private static string NewDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
    }

    private static DiaryEntry Entry(string title, DateOnly date)
    {
        return new DiaryEntry { Title = title, Content = "content", DiaryDate = date };
    }

    private static async Task<long> CountAsync(SqliteConnection connection, string sql, Guid id)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id.ToString());
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
