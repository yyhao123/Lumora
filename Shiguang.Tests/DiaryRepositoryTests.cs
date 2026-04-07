using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

public sealed class DiaryRepositoryTests
{
    [Fact]
    public async Task SaveAndListAsync_ReturnsPersistedEntry()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        var entry = new DiaryEntry
        {
            Title = "Test entry",
            Content = "Content"
        };

        await repository.SaveAsync(entry);

        var entries = await repository.ListAsync();

        Assert.Contains(entries, item => item.Id == entry.Id && item.Title == "Test entry");
    }
}
