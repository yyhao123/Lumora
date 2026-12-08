using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Text;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Pins the shared word-count rule (WordCounter): Han characters count
/// one by one, letter/digit runs count as one word, punctuation and
/// whitespace do not count. Regression target: a spaceless Chinese
/// sentence used to count as 1 "word" under the old \S+ rule.
/// </summary>
public sealed class WordCounterTests
{
    [Theory]
    // The user's reported case: 7 Han characters, no spaces.
    [InlineData("但大多数是得到", 7)]
    // Plain English: whitespace-delimited words.
    [InlineData("hello world", 2)]
    // Mixed: 今(1) 天(1) read(1) 了(1) 3(1) 本(1) 书(1).
    [InlineData("今天 read 了 3 本书", 7)]
    // Empty / whitespace-only / punctuation-only all count 0.
    [InlineData("", 0)]
    [InlineData("   \n\t  ", 0)]
    [InlineData("，。！？；：、…—", 0)]
    // Newlines separate but do not merge: 第(1) 一(1) 行(1) 第(1) 二(1) 行(1).
    [InlineData("第一行\n第二行", 6)]
    // A bare number is one word; letters+digits form one run.
    [InlineData("2026", 1)]
    [InlineData("abc123", 1)]
    // Punctuation between Han characters does not change the count.
    [InlineData("你好，世界！", 4)]
    public void Count_FollowsTheSharedRule(string text, int expected)
    {
        Assert.Equal(expected, WordCounter.Count(text));
    }

    [Fact]
    public void Count_NullIsZero()
    {
        Assert.Equal(0, WordCounter.Count(null));
    }

    [Theory]
    // Stored HTML goes through ToPlainText first, then the same rule.
    [InlineData("<p>但大多数是得到</p>", 7)]
    [InlineData("<p>hello world</p>", 2)]
    [InlineData("<p>今天 read 了 3 本书</p>", 7)]
    [InlineData("<p>第一行</p><p>第二行</p>", 6)]
    // Code block content counts as plain text: var(1) x(1) 42(1).
    [InlineData("<pre>var x = 42;</pre>", 3)]
    [InlineData("<p><br></p>", 0)]
    public void CountWords_StripsMarkupThenCounts(string content, int expected)
    {
        Assert.Equal(expected, TextStatistics.CountWords(content));
    }

    [Fact]
    public void EditorStatus_UsesTheSameRule()
    {
        var service = new EditorDocumentService(new StorageOptions(NewDatabasePath()));

        Assert.Equal(7, service.GetStatus("但大多数是得到", false).WordCount);
        Assert.Equal(7, service.GetStatus("<p>今天 read 了 3 本书</p>", false).WordCount);
        Assert.Equal(0, service.GetStatus("<p><br></p>", false).WordCount);
    }

    [Fact]
    public async Task SaveAsync_StoresTheCorrectedCount()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));

        var entry = new DiaryEntry
        {
            Title = "计数",
            Content = "但大多数是得到"
        };
        await repository.SaveAsync(entry);

        Assert.Equal(7, entry.WordCount);
    }

    [Fact]
    public async Task MigrationV9_RecomputesCountsStoredByTheOldRule()
    {
        var databasePath = NewDatabasePath();

        // Build a v8 database whose stored count came from the old rule
        // ("但大多数是得到" stored as 1), then let the repository open it
        // so migration v9 runs.
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var entry = new DiaryEntry
        {
            Title = "旧库",
            Content = "但大多数是得到"
        };
        await repository.SaveAsync(entry);
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE DiaryEntries SET WordCount = 1 WHERE Id = $id;
                PRAGMA user_version = 8;
                """;
            command.Parameters.AddWithValue("$id", entry.Id.ToString());
            await command.ExecuteNonQueryAsync();
        }

        var reopened = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var loaded = await reopened.GetByIdAsync(entry.Id);

        Assert.NotNull(loaded);
        Assert.Equal(7, loaded.WordCount);
    }

    private static string NewDatabasePath()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "diary.db");
    }
}
