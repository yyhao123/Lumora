using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Services;
using Shiguang.Core.Entities;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Unlock-performance fundamental fix: list/calendar/archive/
/// statistics/category surfaces read metadata only (zero body
/// decryption), one shared snapshot feeds a refresh, timeline
/// snippets hydrate first-screen-only, the FTS rebuild lands in
/// batch transactions, and a metadata-only instance can never be
/// full-saved over the stored ciphertext. Behavior equivalence
/// (counts/dates/snippets/index rows) is asserted against the
/// values the old eager full-decrypt path produced.
/// </summary>
public sealed class UnlockPerformanceTests
{
    private const string DiaryPassword = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed record Fixture(
        string DatabasePath,
        SqliteDiaryRepository Repository,
        DiaryEncryptionSession Session,
        DiarySearchIndexRebuildJob RebuildJob);

    private static async Task<Fixture> CreateUnlockedFixtureAsync(int entryCount)
    {
        var path = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var rebuildJob = new DiarySearchIndexRebuildJob(session, repository);
        repository.SearchIndexRebuildJob = rebuildJob;
        await session.InitializeAsync();
        await session.SetupAsync(DiaryPassword, FastParameters());

        var today = DateOnly.FromDateTime(DateTime.Today);
        for (var i = 0; i < entryCount; i++)
        {
            await repository.SaveAsync(new DiaryEntry
            {
                Title = $"第{i}篇",
                Content = $"正文内容第{i}号，包含可检索词句阿尔法{i}。" +
                          string.Join(" ", Enumerable.Repeat("填充文字用于摘要长度。", 12)),
                DiaryDate = today.AddDays(-i),
                EditorMode = EntryEditorMode.Markdown,
                IsFavorite = i % 10 == 0,
            });
        }

        return new Fixture(path, repository, session, rebuildJob);
    }

    [Fact]
    public async Task MetadataLists_NeverLoadBodies_AndMatchFullReadMetadata()
    {
        var fixture = await CreateUnlockedFixtureAsync(30);
        var full = await fixture.Repository.ListDiaryEntriesAsync();
        var (all, diary) = await fixture.Repository.ListMetadataSnapshotsAsync();

        Assert.Equal(30, all.Count);
        Assert.Equal(30, diary.Count);
        Assert.All(all, entry =>
        {
            Assert.False(entry.ContentLoaded);
            Assert.Equal(string.Empty, entry.Content);
            Assert.False(entry.DecryptionFailed);
        });

        // Same rows, same order, same metadata as the full read.
        Assert.Equal(full.Select(e => e.Id), diary.Select(e => e.Id));
        Assert.Equal(full.Select(e => e.Title), diary.Select(e => e.Title));
        Assert.Equal(full.Select(e => e.DiaryDate), diary.Select(e => e.DiaryDate));
        Assert.Equal(full.Select(e => e.WordCount), diary.Select(e => e.WordCount));
        Assert.Equal(full.Select(e => e.IsFavorite), diary.Select(e => e.IsFavorite));
        Assert.All(full, entry =>
        {
            Assert.True(entry.ContentLoaded);
            Assert.NotEmpty(entry.Content);
        });
    }

    [Fact]
    public async Task MetadataInstance_FullSaveRefused_CiphertextIntact_MetadataUpdateAllowed()
    {
        var fixture = await CreateUnlockedFixtureAsync(3);
        var metadata = (await fixture.Repository.ListDiaryEntryMetadataAsync())[0];
        var before = await fixture.Repository.GetByIdAsync(metadata.Id);
        Assert.NotNull(before);

        // The empty placeholder must never overwrite the stored body.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Repository.SaveAsync(metadata));
        var after = await fixture.Repository.GetByIdAsync(metadata.Id);
        Assert.Equal(before!.Content, after!.Content);

        // Metadata-only updates (pin) stay allowed on the same instance.
        metadata.IsPinned = true;
        await fixture.Repository.UpdateMetadataAsync(metadata);
        var pinned = await fixture.Repository.GetByIdAsync(metadata.Id);
        Assert.True(pinned!.IsPinned);
        Assert.Equal(before.Content, pinned.Content);
    }

    [Fact]
    public async Task Services_FromSharedSnapshot_MatchEagerValues()
    {
        var fixture = await CreateUnlockedFixtureAsync(70);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var (_, snapshot) = await fixture.Repository.ListMetadataSnapshotsAsync();

        var statistics = new DiaryStatisticsService(fixture.Repository);
        var stats = await statistics.GetStatisticsAsync(today, snapshot);
        Assert.Equal(70, stats.TotalEntries);
        Assert.Equal(70, stats.TotalDays);
        Assert.Equal(70, stats.CurrentStreak);
        Assert.True(stats.HasEntryToday);
        Assert.True(stats.TotalWords > 0);

        var calendar = new DiaryCalendarService(fixture.Repository);
        var dates = await calendar.GetDatesWithEntriesAsync(today.Year, today.Month, snapshot);
        Assert.Equal(
            snapshot.Where(e => e.DiaryDate.Year == today.Year && e.DiaryDate.Month == today.Month)
                .Select(e => e.DiaryDate).ToHashSet(),
            dates);

        var archive = new SqliteDiaryArchiveService(fixture.Repository);
        var nodes = await archive.GetArchiveAsync(snapshot);
        Assert.Equal(70, nodes.Sum(node => node.Count));

        var onThisDay = await statistics.GetOnThisDayAsync(today, snapshot);
        Assert.All(onThisDay, entry =>
        {
            Assert.Equal(today.Month, entry.DiaryDate.Month);
            Assert.Equal(today.Day, entry.DiaryDate.Day);
            Assert.True(entry.DiaryDate.Year < today.Year);
            Assert.False(entry.ContentLoaded);
        });
    }

    [Fact]
    public async Task Timeline_HydratesFirstScreenSnippetsOnly_RestLazyIdentical()
    {
        var fixture = await CreateUnlockedFixtureAsync(70);
        var tags = new SqliteDiaryTagRepository(new StorageOptions(fixture.DatabasePath));
        var timeline = new DiaryTimelineService(fixture.Repository, tags);
        var (_, snapshot) = await fixture.Repository.ListMetadataSnapshotsAsync();

        var days = await timeline.GetTimelineAsync(snapshot);
        var entries = days.SelectMany(day => day.Entries).ToList();
        Assert.Equal(70, entries.Count);

        // Exactly the first screen carries snippets; the rest are
        // marked for lazy hydration instead of decrypting every body.
        var hydrated = entries.Where(e => !e.NeedsSnippet).ToList();
        var pending = entries.Where(e => e.NeedsSnippet).ToList();
        Assert.Equal(DiaryTimelineService.FirstScreenSnippets, hydrated.Count);
        Assert.Equal(70 - DiaryTimelineService.FirstScreenSnippets, pending.Count);
        Assert.All(hydrated, e => Assert.NotEmpty(e.Snippet));
        Assert.All(pending, e => Assert.Equal(string.Empty, e.Snippet));

        // Lazy hydration produces the identical snippet text.
        var snippets = await timeline.HydrateSnippetsAsync(
            pending.Select(e => e.EntryId).ToArray());
        Assert.Equal(pending.Count, snippets.Count);
        foreach (var entry in pending)
        {
            var full = await fixture.Repository.GetByIdAsync(entry.EntryId);
            Assert.Equal(
                DiaryTimelineService.BuildSnippet(full!),
                snippets[entry.EntryId]);
        }
    }

    [Fact]
    public async Task FtsRebuild_BatchTransactions_IndexesAllWithoutDuplicates()
    {
        var fixture = await CreateUnlockedFixtureAsync(250);

        // Encrypted saves kick the rebuild themselves; let it settle
        // so the manual clear below is not racing a kicked run.
        for (var i = 0;
             i < 200 && await fixture.Repository.CountUnindexedEncryptedRowsAsync() > 0;
             i++)
        {
            await Task.Delay(50);
        }

        await fixture.RebuildJob.WaitForCurrentRunAsync();
        await Task.Delay(200);

        // Simulate the lock-time clear, then rebuild (batch path).
        await fixture.Repository.ClearEncryptedIndexRowsAsync();
        Assert.Equal(250, await fixture.Repository.CountUnindexedEncryptedRowsAsync());

        var (started, result) = await fixture.RebuildJob.RunAsync();
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);
        Assert.Equal(250, result.Processed);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, await fixture.Repository.CountUnindexedEncryptedRowsAsync());

        await using var connection = new SqliteConnection(
            $"Data Source={fixture.DatabasePath}");
        await connection.OpenAsync();
        await using var count = connection.CreateCommand();
        count.CommandText =
            "SELECT COUNT(*), COUNT(DISTINCT EntryId) FROM DiaryEntrySearch;";
        await using var reader = await count.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(250, reader.GetInt64(0));
        Assert.Equal(250, reader.GetInt64(1));

        // Re-running is a no-op scan: still no duplicates.
        var (_, second) = await fixture.RebuildJob.RunAsync();
        Assert.Equal(0, second.Processed);
        await using var recount = connection.CreateCommand();
        recount.CommandText = "SELECT COUNT(*) FROM DiaryEntrySearch;";
        Assert.Equal(250L, (long)(await recount.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Search_TwoCharacterKeyword_MatchesEncryptedBodySubstring()
    {
        // Regression (2026-12-25 device report): an edited entry whose
        // body contains 「魂穿16」 was findable by 「魂穿16」 (4 chars,
        // trigram FTS) but not by 「魂穿」 (2 chars). Below trigram
        // length the search fell back to LIKE, whose content clause
        // excluded encrypted rows — so a two-character Chinese word
        // could never match an encrypted body. The fallback now also
        // LIKE-matches the index table's plaintext ContentText while
        // unlocked; locked state stays metadata-only.
        var fixture = await CreateUnlockedFixtureAsync(6);
        var search = new SqliteDiarySearchService(
            new StorageOptions(fixture.DatabasePath), fixture.Session);

        // Edit one entry: new body text lands in the index on save.
        var entries = await fixture.Repository.ListDiaryEntriesAsync();
        var edited = entries[0];
        edited.Content = "清晨醒来，发现自己魂穿到了十六岁那年，代号魂穿16，hello world。";
        await fixture.Repository.SaveAsync(edited);

        // The encrypted save drops the stale index row and kicks the
        // rebuild itself — no manual run, no unlock, no sync round
        // needed for the edited body to become searchable again.
        for (var i = 0;
             i < 100 && await fixture.Repository.CountUnindexedEncryptedRowsAsync() > 0;
             i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(0, await fixture.Repository.CountUnindexedEncryptedRowsAsync());

        // 2-char substring of an edited-in word, mid-sentence
        // substring, full word, and unedited entries' 2-char word.
        Assert.Contains(await search.SearchAsync("魂穿"),
            result => result.EntryId == edited.Id);
        Assert.Contains(await search.SearchAsync("穿到"),
            result => result.EntryId == edited.Id);
        Assert.Contains(await search.SearchAsync("魂穿16"),
            result => result.EntryId == edited.Id);
        Assert.Contains(await search.SearchAsync("到了十六"),
            result => result.EntryId == edited.Id);
        Assert.NotEmpty(await search.SearchAsync("阿尔"));

        // English: whole word (FTS) and 2-char prefix (index LIKE).
        Assert.Contains(await search.SearchAsync("hello"),
            result => result.EntryId == edited.Id);
        Assert.Contains(await search.SearchAsync("he"),
            result => result.EntryId == edited.Id);

        // Complete the rebuild, then lock: index rows are cleared
        // and the job reports Paused (rebuild owed), so the search
        // page notice shows after the next unlock instead of content
        // search looking silently broken.
        var (_, rebuild) = await fixture.RebuildJob.RunAsync();
        Assert.Equal(DiaryBulkJobState.Completed, rebuild.FinalState);
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        Assert.Equal(DiaryBulkJobState.Paused, fixture.RebuildJob.State);
        Assert.Equal(6, await fixture.Repository.CountUnindexedEncryptedRowsAsync());

        // Locked: body keywords find nothing (metadata only).
        Assert.DoesNotContain(await search.SearchAsync("魂穿"),
            result => result.EntryId == edited.Id);

        // Unlock before the deferred rebuild lands: still nothing;
        // after the rebuild, 2-char body search works again.
        Assert.Equal(
            DiaryUnlockResult.Success,
            await fixture.Session.UnlockAsync(DiaryPassword));
        Assert.DoesNotContain(await search.SearchAsync("魂穿"),
            result => result.EntryId == edited.Id);
        var (_, rebuilt) = await fixture.RebuildJob.RunAsync();
        Assert.Equal(DiaryBulkJobState.Completed, rebuilt.FinalState);
        Assert.Equal(6, rebuilt.Processed);
        Assert.Contains(await search.SearchAsync("魂穿"),
            result => result.EntryId == edited.Id);
        Assert.NotEmpty(await search.SearchAsync("阿尔"));
    }
}
