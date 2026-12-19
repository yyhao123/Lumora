using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Phase 1 (eDiary parity): categories, mood/pin filtering, FTS5 search,
/// statistics / on-this-day, and the soft-delete tag count fix.
/// </summary>
public sealed class Phase1FeatureTests
{
    [Fact]
    public async Task CategoryRepository_Crud_Counts_AndDeleteKeepsEntriesUncategorized()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var categoryRepository = new SqliteDiaryCategoryRepository(options);

        var work = await categoryRepository.CreateAsync("Work");
        var life = await categoryRepository.CreateAsync("Life");

        var categorized = new DiaryEntry
        {
            Title = "Report",
            Content = "quarterly numbers",
            DiaryDate = new DateOnly(2026, 6, 1),
            CategoryId = work.Id
        };
        var uncategorized = new DiaryEntry
        {
            Title = "Loose thought",
            Content = "no category here",
            DiaryDate = new DateOnly(2026, 6, 1)
        };
        await diaryRepository.SaveAsync(categorized);
        await diaryRepository.SaveAsync(uncategorized);

        var categories = await categoryRepository.ListAsync();
        Assert.Equal(2, categories.Count);
        Assert.Equal(1, categories.Single(category => category.Id == work.Id).EntryCount);
        Assert.Equal(0, categories.Single(category => category.Id == life.Id).EntryCount);

        await categoryRepository.RenameAsync(life.Id, "Personal");
        categories = await categoryRepository.ListAsync();
        Assert.Contains(categories, category => category.Id == life.Id && category.Name == "Personal");

        // Deleting a category must not delete its entries: they become uncategorized.
        await categoryRepository.DeleteAsync(work.Id);
        categories = await categoryRepository.ListAsync();
        Assert.DoesNotContain(categories, category => category.Id == work.Id);

        var kept = await diaryRepository.GetByIdAsync(categorized.Id);
        Assert.NotNull(kept);
        Assert.Null(kept.CategoryId);
    }

    [Fact]
    public async Task ListFilteredAsync_FiltersByCategoryAndUncategorized()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var categoryRepository = new SqliteDiaryCategoryRepository(options);
        var work = await categoryRepository.CreateAsync("Work");

        var inCategory = new DiaryEntry
        {
            Title = "In category",
            Content = "alpha",
            DiaryDate = new DateOnly(2026, 6, 2),
            CategoryId = work.Id
        };
        var noCategory = new DiaryEntry
        {
            Title = "No category",
            Content = "beta",
            DiaryDate = new DateOnly(2026, 6, 2)
        };
        await diaryRepository.SaveAsync(inCategory);
        await diaryRepository.SaveAsync(noCategory);

        var byCategory = await diaryRepository.ListFilteredAsync(new DiaryListFilter(CategoryId: work.Id));
        Assert.Equal([inCategory.Id], byCategory.Select(entry => entry.Id).ToArray());

        var uncategorizedOnly = await diaryRepository.ListFilteredAsync(new DiaryListFilter(UncategorizedOnly: true));
        Assert.Equal([noCategory.Id], uncategorizedOnly.Select(entry => entry.Id).ToArray());
    }

    [Fact]
    public async Task ListAsync_PinnedFirst_AndMoodFilter()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);

        var pinned = new DiaryEntry
        {
            Title = "Pinned happy",
            Content = "pinned one",
            DiaryDate = new DateOnly(2026, 6, 3),
            Mood = "开心",
            IsPinned = true,
            UpdatedAt = new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero)
        };
        var plain = new DiaryEntry
        {
            Title = "Plain happy",
            Content = "plain one",
            DiaryDate = new DateOnly(2026, 6, 3),
            Mood = "开心",
            UpdatedAt = new DateTimeOffset(2026, 6, 3, 22, 0, 0, TimeSpan.Zero)
        };
        var sad = new DiaryEntry
        {
            Title = "Sad",
            Content = "sad one",
            DiaryDate = new DateOnly(2026, 6, 3),
            Mood = "难过",
            UpdatedAt = new DateTimeOffset(2026, 6, 3, 23, 0, 0, TimeSpan.Zero)
        };

        // Save the pinned entry first so it is also the oldest by insertion;
        // pinned-first ordering must still win over recency.
        await diaryRepository.SaveAsync(pinned);
        await diaryRepository.SaveAsync(plain);
        await diaryRepository.SaveAsync(sad);

        var all = await diaryRepository.ListAsync();
        Assert.Equal(pinned.Id, all[0].Id);

        var happy = await diaryRepository.ListFilteredAsync(new DiaryListFilter(Mood: "开心"));
        Assert.Equal([pinned.Id, plain.Id], happy.Select(entry => entry.Id).ToArray());
    }

    [Fact]
    public async Task Search_FtsIndexExists_AndFindsByTitleBodyTagAndMood()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var tagRepository = new SqliteDiaryTagRepository(options);
        var searchService = new SqliteDiarySearchService(options);

        var entry = new DiaryEntry
        {
            Title = "A quixotic journey",
            Content = "We visited the old lighthouse at dawn and wrote about it.",
            DiaryDate = new DateOnly(2026, 6, 4),
            Mood = "cheerful"
        };
        await diaryRepository.SaveAsync(entry);

        var tagId = Guid.NewGuid();
        await InsertTagAsync(options, tagId, "travelogue");
        await tagRepository.AssignAsync(entry.Id, tagId);

        // Evidence that FTS5 is really available in this SQLite bundle: the
        // v3 migration created the virtual table.
        await using (var connection = new SqliteConnection($"Data Source={options.DatabasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'DiaryEntrySearch';";
            Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        }

        var byTitle = await searchService.SearchAsync(new DiarySearchQuery("quixotic"));
        Assert.Contains(byTitle, result => result.EntryId == entry.Id);

        var byBody = await searchService.SearchAsync(new DiarySearchQuery("lighthouse"));
        Assert.Contains(byBody, result => result.EntryId == entry.Id);
        var bodyHit = byBody.Single(result => result.EntryId == entry.Id);
        Assert.Contains("lighthouse", bodyHit.Preview);

        var byTag = await searchService.SearchAsync(new DiarySearchQuery("travelogue"));
        Assert.Contains(byTag, result => result.EntryId == entry.Id);

        var byMood = await searchService.SearchAsync(new DiarySearchQuery("cheerful"));
        Assert.Contains(byMood, result => result.EntryId == entry.Id);

        // Structured mood filter without a keyword (also exercises 2-char CJK moods).
        var cjk = new DiaryEntry
        {
            Title = "安静的一天",
            Content = "nothing special happened",
            DiaryDate = new DateOnly(2026, 6, 5),
            Mood = "平静"
        };
        await diaryRepository.SaveAsync(cjk);
        var moodFiltered = await searchService.SearchAsync(new DiarySearchQuery(string.Empty, Mood: "平静"));
        Assert.Equal([cjk.Id], moodFiltered.Select(result => result.EntryId).ToArray());

        // Multi-tag filter (desktop filter redesign): AND semantics —
        // both tags required, a missing tag excludes the entry.
        var secondTagId = Guid.NewGuid();
        await InsertTagAsync(options, secondTagId, "seaside");
        await tagRepository.AssignAsync(entry.Id, secondTagId);
        var bothTags = await searchService.SearchAsync(
            new DiarySearchQuery(string.Empty, TagIds: [tagId, secondTagId]));
        Assert.Equal([entry.Id], bothTags.Select(result => result.EntryId).ToArray());
        var missingTag = await searchService.SearchAsync(
            new DiarySearchQuery(string.Empty, TagIds: [tagId, Guid.NewGuid()]));
        Assert.Empty(missingTag);

        // Short CJK keyword goes through the LIKE fallback and still finds the mood.
        var shortKeyword = await searchService.SearchAsync(new DiarySearchQuery("平静"));
        Assert.Contains(shortKeyword, result => result.EntryId == cjk.Id);
    }

    [Fact]
    public async Task Statistics_StreaksTotalsAndGap()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var statistics = new DiaryStatisticsService(diaryRepository);
        var today = new DateOnly(2026, 6, 15);

        // Current streak of 3 ending today, a gap on the 12th, then 2 more days.
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 15), "one two three");
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 14), "four");
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 13), "five six");
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 11), "seven");
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 10), "eight nine ten eleven");
        // A second entry on an existing day must not inflate the day count.
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 15), "extra");

        var stats = await statistics.GetStatisticsAsync(today);
        Assert.Equal(6, stats.TotalEntries);
        Assert.Equal(5, stats.TotalDays);
        Assert.Equal(3, stats.CurrentStreak);
        Assert.Equal(3, stats.LongestStreak);
        Assert.Equal(3 + 1 + 2 + 1 + 4 + 1, stats.TotalWords);
    }

    [Fact]
    public async Task Statistics_StreakEndingYesterdayStillCountsAsCurrent()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var statistics = new DiaryStatisticsService(diaryRepository);
        var today = new DateOnly(2026, 6, 15);

        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 14), "yesterday");
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 13), "day before");

        var stats = await statistics.GetStatisticsAsync(today);
        Assert.Equal(2, stats.CurrentStreak);
        Assert.Equal(2, stats.LongestStreak);
        Assert.Equal(2, stats.TotalDays);
    }

    [Fact]
    public async Task OnThisDay_ReturnsOnlySameMonthDayFromEarlierYears()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var statistics = new DiaryStatisticsService(diaryRepository);
        var today = new DateOnly(2026, 6, 15);

        var lastYear = await SaveOnAsync(diaryRepository, new DateOnly(2025, 6, 15), "last year");
        var twoYearsAgo = await SaveOnAsync(diaryRepository, new DateOnly(2024, 6, 15), "two years ago");
        await SaveOnAsync(diaryRepository, new DateOnly(2026, 6, 15), "today itself");
        await SaveOnAsync(diaryRepository, new DateOnly(2025, 6, 16), "wrong day");
        await SaveOnAsync(diaryRepository, new DateOnly(2025, 7, 15), "wrong month");

        var onThisDay = await statistics.GetOnThisDayAsync(today);
        Assert.Equal([lastYear.Id, twoYearsAgo.Id], onThisDay.Select(entry => entry.Id).ToArray());
    }

    [Fact]
    public async Task TagCounts_ExcludeSoftDeletedEntries()
    {
        var options = NewOptions();
        var diaryRepository = new SqliteDiaryRepository(options);
        var tagRepository = new SqliteDiaryTagRepository(options);

        var kept = new DiaryEntry { Title = "Kept", Content = "kept", DiaryDate = new DateOnly(2026, 6, 6) };
        var deleted = new DiaryEntry { Title = "Deleted", Content = "deleted", DiaryDate = new DateOnly(2026, 6, 6) };
        await diaryRepository.SaveAsync(kept);
        await diaryRepository.SaveAsync(deleted);

        var tagId = Guid.NewGuid();
        await InsertTagAsync(options, tagId, "journal");
        await tagRepository.AssignAsync(kept.Id, tagId);
        await tagRepository.AssignAsync(deleted.Id, tagId);

        await diaryRepository.DeleteAsync(deleted.Id);

        var tags = await tagRepository.ListAsync();
        var tag = Assert.Single(tags, item => item.Id == tagId);
        Assert.Equal(1, tag.EntryCount);
    }

    private static StorageOptions NewOptions()
    {
        return new StorageOptions(Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db"));
    }

    private static async Task<DiaryEntry> SaveOnAsync(SqliteDiaryRepository repository, DateOnly date, string content)
    {
        var entry = new DiaryEntry
        {
            Title = $"Entry {date:yyyy-MM-dd} {Guid.NewGuid():N}",
            Content = content,
            DiaryDate = date
        };
        await repository.SaveAsync(entry);
        return entry;
    }

    private static async Task InsertTagAsync(StorageOptions options, Guid tagId, string name)
    {
        await using var connection = new SqliteConnection($"Data Source={options.DatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO DiaryTags (Id, Name) VALUES ($id, $name);";
        command.Parameters.AddWithValue("$id", tagId.ToString());
        command.Parameters.AddWithValue("$name", name);
        await command.ExecuteNonQueryAsync();
    }
}
