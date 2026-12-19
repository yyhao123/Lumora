using System.Text;
using FuX.Core.Aot.Localization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shiguang.App.Bootstrap;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Phase 3 B4 (plan §八 B4, §六/§六.3/§六.4/§六.5, §五.3/L4, M10/M14):
/// the FTS downgrade rules — lock clears the encrypted rows' index,
/// unlock rebuilds it in the background (interruptible, resumable,
/// pausable on lock), the search double gate, the lock gates on
/// copy / share / export / reading / open, the 「已加密」/「无法解密」
/// marks, the statistics/reminder regression, and the two shells'
/// encryption entry points. Fast KDF (8 MiB / 1 / 1) throughout,
/// following <see cref="DiaryEncryptionB3Tests"/>.
/// </summary>
public sealed class DiaryEncryptionB4Tests
{
    private const string DiaryPassword = "correct horse battery staple";

    private static VaultKdfParameters FastParameters()
    {
        return new VaultKdfParameters(
            MemorySizeKiB: 8192,
            Iterations: 1,
            DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]);
    }

    private static string NewDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
    }

    private sealed record Fixture(
        string DatabasePath,
        SqliteDiaryRepository Repository,
        DiaryEncryptionSession Session,
        DiaryBulkEncryptionJob Job,
        DiarySearchIndexRebuildJob RebuildJob,
        DiaryEncryptionService Service,
        DiaryLockCoordinator Coordinator);

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var path = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(path));
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        var coordinator = new DiaryLockCoordinator();
        repository.LockCoordinator = coordinator;
        var job = new DiaryBulkEncryptionJob(session, repository);
        var rebuildJob = new DiarySearchIndexRebuildJob(session, repository);
        repository.SearchIndexRebuildJob = rebuildJob;
        var service = new DiaryEncryptionService(session, repository, repository, repository, job, rebuildJob);
        await session.InitializeAsync();
        return new Fixture(path, repository, session, job, rebuildJob, service, coordinator);
    }

    private static async Task<DiaryEntry> SeedEntryAsync(
        SqliteDiaryRepository repository, string content, string title = "标题", DateOnly? date = null)
    {
        var entry = new DiaryEntry
        {
            Title = title,
            Content = content,
            DiaryDate = date ?? DateOnly.FromDateTime(DateTime.Today),
        };
        await repository.SaveAsync(entry);
        return entry;
    }

    private static async Task SetupUnlockedAsync(Fixture fixture)
    {
        await fixture.Session.SetupAsync(DiaryPassword, FastParameters());
        Assert.True(fixture.Session.HasEncryption);
        Assert.True(fixture.Session.IsUnlocked);
    }

    private static async Task<long> CountRowsAsync(string databasePath, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountIndexRowsAsync(string databasePath, Guid entryId)
    {
        return await CountRowsAsync(
            databasePath,
            $"SELECT COUNT(*) FROM DiaryEntrySearch WHERE EntryId = '{entryId}';");
    }

    private static async Task<string> ReadRawContentAsync(string databasePath, Guid id)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return reader.GetString(0);
    }

    /// <summary>Tamper one base64 character of the stored envelope (keeps it valid base64, breaks GCM authentication).</summary>
    private static async Task TamperContentAsync(string databasePath, Guid id)
    {
        var raw = await ReadRawContentAsync(databasePath, id);
        var tampered = raw.ToCharArray();
        tampered[10] = tampered[10] == 'A' ? 'B' : 'A';
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryEntries SET Content = $content WHERE Id = $id;";
        command.Parameters.AddWithValue("$content", new string(tampered));
        command.Parameters.AddWithValue("$id", id.ToString());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static bool ContainsSequence(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
        {
            return false;
        }

        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static DiaryEditorViewModel CreateEditor(FakeDiaryRepository repository)
    {
        return new DiaryEditorViewModel(
            repository,
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }

    // --- FTS: lock clears, unlock rebuilds (§六.3) ---------------------

    [Fact]
    public async Task Fts_LockClearsEncryptedIndex_AndNoPlaintextResidueInFile()
    {
        // The canary only ever existed as plaintext content: saved
        // plain, bulk-encrypted, indexed by the rebuild, then cleared
        // on lock. After the two VACUUMs (bulk completion, lock
        // clear) no byte of it may remain in the database file.
        const string canary = "B4CanaryX9q2Z7";
        var fixture = await CreateFixtureAsync();
        var first = await SeedEntryAsync(fixture.Repository, $"第一篇正文 {canary} 秘密。", "第一篇");
        var second = await SeedEntryAsync(fixture.Repository, $"第二篇正文 {canary} 秘密。", "第二篇");
        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);
        var (_, rebuild) = await fixture.RebuildJob.RunAsync();
        Assert.Equal(DiaryBulkJobState.Completed, rebuild.FinalState);

        var search = new SqliteDiarySearchService(new StorageOptions(fixture.DatabasePath), fixture.Session);
        var beforeLock = await search.SearchAsync(canary);
        Assert.Contains(beforeLock, result => result.EntryId == first.Id);
        Assert.Contains(beforeLock, result => result.EntryId == second.Id);

        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;

        Assert.Equal(0L, await CountIndexRowsAsync(fixture.DatabasePath, first.Id));
        Assert.Equal(0L, await CountIndexRowsAsync(fixture.DatabasePath, second.Id));

        var needle = Encoding.UTF8.GetBytes(canary);
        Assert.False(
            ContainsSequence(await File.ReadAllBytesAsync(fixture.DatabasePath), needle),
            "the canary plaintext must not remain in the database file after lock + VACUUM");
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = fixture.DatabasePath + suffix;
            if (File.Exists(sidecar))
            {
                Assert.False(
                    ContainsSequence(await File.ReadAllBytesAsync(sidecar), needle),
                    $"the canary plaintext must not remain in the {suffix} sidecar");
            }
        }
    }

    [Fact]
    public async Task Rebuild_AfterUnlock_RestoresContentSearch()
    {
        var fixture = await CreateFixtureAsync();
        var entry = await SeedEntryAsync(fixture.Repository, "秘密内容词句是正文", "旅行记录");
        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));

        var search = new SqliteDiarySearchService(new StorageOptions(fixture.DatabasePath), fixture.Session);
        var beforeRebuild = await search.SearchAsync("秘密内容词句");
        Assert.DoesNotContain(beforeRebuild, result => result.EntryId == entry.Id);

        var (started, result) = await fixture.RebuildJob.RunAsync();
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);
        Assert.True(await fixture.RebuildJob.IsUpToDateAsync());

        var afterRebuild = await search.SearchAsync("秘密内容词句");
        var hit = Assert.Single(afterRebuild, item => item.EntryId == entry.Id);
        Assert.Contains("秘密内容词句", hit.Preview);
    }

    [Fact]
    public async Task Rebuild_Interrupted_ResumesWithoutDuplicates()
    {
        var fixture = await CreateFixtureAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 25; i++)
        {
            var entry = await SeedEntryAsync(fixture.Repository, $"重建内容词句{i}号", $"第{i}篇");
            ids.Add(entry.Id);
        }

        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        // Cancel from the row-read seam after 5 rows: the run must
        // pause (not fail) with work remaining.
        var cts = new CancellationTokenSource();
        var read = 0;
        fixture.RebuildJob.OnRowReadAsync = row =>
        {
            if (Interlocked.Increment(ref read) == 5)
            {
                cts.Cancel();
            }

            return Task.CompletedTask;
        };

        var (started, first) = await fixture.RebuildJob.RunAsync(cts.Token);
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Paused, first.FinalState);
        Assert.True(first.Remaining > 0);
        Assert.False(await fixture.RebuildJob.IsUpToDateAsync());

        fixture.RebuildJob.OnRowReadAsync = null;
        var (resumed, second) = await fixture.RebuildJob.RunAsync();
        Assert.True(resumed);
        Assert.Equal(DiaryBulkJobState.Completed, second.FinalState);
        Assert.Equal(25, second.Processed);
        Assert.True(await fixture.RebuildJob.IsUpToDateAsync());

        // One index row per live encrypted row — the resume must not
        // re-index the rows the interrupted run already finished.
        var total = await CountRowsAsync(
            fixture.DatabasePath,
            $"SELECT COUNT(*) FROM DiaryEntrySearch WHERE EntryId IN ({string.Join(",", ids.Select(id => $"'{id}'"))});");
        Assert.Equal(25L, total);
    }

    [Fact]
    public async Task Rebuild_StoreFault_PausesInsteadOfWedgingRunning()
    {
        var fixture = await CreateFixtureAsync();
        await SeedEntryAsync(fixture.Repository, "故障自愈词句", "故障篇");
        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        // A fault outside the per-row outcome handling must land in
        // Paused (retryable on next unlock), never stuck Running —
        // Running wedges the 「索引重建中」 notice for the session.
        fixture.RebuildJob.OnRowReadAsync =
            _ => throw new InvalidOperationException("simulated store fault");
        var (started, first) = await fixture.RebuildJob.RunAsync();
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Paused, first.FinalState);
        Assert.Equal(DiaryBulkJobState.Paused, fixture.RebuildJob.State);

        fixture.RebuildJob.OnRowReadAsync = null;
        var (resumed, second) = await fixture.RebuildJob.RunAsync();
        Assert.True(resumed);
        Assert.Equal(DiaryBulkJobState.Completed, second.FinalState);
        Assert.True(await fixture.RebuildJob.IsUpToDateAsync());
    }

    [Fact]
    public async Task Rebuild_LockPausesRun_UnlockResumes()
    {
        var fixture = await CreateFixtureAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 25; i++)
        {
            var entry = await SeedEntryAsync(fixture.Repository, $"锁时暂停内容词句{i}号", $"第{i}篇");
            ids.Add(entry.Id);
        }

        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        // Block the run inside the row-read seam so the lock lands
        // deterministically mid-run: the first row read signals the
        // test, then waits on the gate until the lock is in.
        var read = 0;
        var readFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.RebuildJob.OnRowReadAsync = row =>
        {
            if (Interlocked.Increment(ref read) == 1)
            {
                readFirst.TrySetResult();
            }

            return gate.Task;
        };

        var runTask = fixture.RebuildJob.RunAsync();
        await readFirst.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Session.Lock();
        gate.TrySetResult();

        var (started, paused) = await runTask;
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Paused, paused.FinalState);
        await fixture.Repository.PendingLockClearTask;

        fixture.RebuildJob.OnRowReadAsync = null;
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        var (resumed, second) = await fixture.RebuildJob.RunAsync();
        Assert.True(resumed);
        Assert.Equal(DiaryBulkJobState.Completed, second.FinalState);

        var total = await CountRowsAsync(
            fixture.DatabasePath,
            $"SELECT COUNT(*) FROM DiaryEntrySearch WHERE EntryId IN ({string.Join(",", ids.Select(id => $"'{id}'"))});");
        Assert.Equal(25L, total);
    }

    // --- Search double gate (§六.3) ------------------------------------

    [Fact]
    public async Task Search_DoubleGate_LockedMetadataOnly_UnlockedContent()
    {
        var fixture = await CreateFixtureAsync();
        var databasePath = fixture.DatabasePath;

        // The plaintext row is written through a session-less
        // repository (no encryption), the encrypted row through the
        // locked pair while unlocked — both live in the same database.
        var plainRepo = new SqliteDiaryRepository(new StorageOptions(databasePath));
        var plain = new DiaryEntry { Title = "普通日记", Content = "秘密内容词句" };
        await plainRepo.SaveAsync(plain);

        await SetupUnlockedAsync(fixture);
        var encrypted = new DiaryEntry { Title = "旅行记录", Mood = "开心", Content = "秘密内容词句" };
        await fixture.Repository.SaveAsync(encrypted);
        var tags = new SqliteDiaryTagRepository(new StorageOptions(databasePath));
        var tag = await tags.GetOrCreateAsync("海岛");
        await tags.AssignAsync(encrypted.Id, tag.Id);

        var search = new SqliteDiarySearchService(new StorageOptions(databasePath), fixture.Session);
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;

        // Locked: title / mood / tag hit; the content keyword hits
        // neither row — not even the plaintext row, whose content is
        // off limits while locked.
        Assert.Contains(await search.SearchAsync("旅行"), result => result.EntryId == encrypted.Id);
        Assert.Contains(await search.SearchAsync("开心"), result => result.EntryId == encrypted.Id);
        Assert.Contains(await search.SearchAsync("海岛"), result => result.EntryId == encrypted.Id);
        Assert.DoesNotContain(await search.SearchAsync("秘密"), result => result.EntryId == encrypted.Id);
        Assert.DoesNotContain(await search.SearchAsync("秘密"), result => result.EntryId == plain.Id);
        Assert.DoesNotContain(await search.SearchAsync("秘密内容词句"), result => result.EntryId == encrypted.Id);
        Assert.DoesNotContain(await search.SearchAsync("秘密内容词句"), result => result.EntryId == plain.Id);

        // Unlocked + rebuilt: the content keyword hits both rows.
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        var (_, rebuilt) = await fixture.RebuildJob.RunAsync();
        Assert.Equal(DiaryBulkJobState.Completed, rebuilt.FinalState);
        Assert.Contains(await search.SearchAsync("秘密内容词句"), result => result.EntryId == encrypted.Id);
        Assert.Contains(await search.SearchAsync("秘密内容词句"), result => result.EntryId == plain.Id);
    }

    [Fact]
    public async Task Search_Snippets_DecryptedWhenUnlocked_EmptyWhenLocked_FailedWhenTampered()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var entry = await SeedEntryAsync(fixture.Repository, "秘密内容词句是正文", "旅行记录");
        var search = new SqliteDiarySearchService(new StorageOptions(fixture.DatabasePath), fixture.Session);

        // Unlocked: the snippet comes from the decrypted plaintext,
        // never from the stored base64.
        var unlocked = await search.SearchAsync("旅行");
        var unlockedHit = Assert.Single(unlocked, result => result.EntryId == entry.Id);
        Assert.True(unlockedHit.IsEncrypted);
        Assert.False(unlockedHit.DecryptionFailed);
        Assert.Contains("秘密内容词句", unlockedHit.Preview);

        // Locked: no decryption is attempted; the preview stays empty
        // and IsEncrypted tells the UI to render 「已加密」.
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        var locked = await search.SearchAsync("旅行");
        var lockedHit = Assert.Single(locked, result => result.EntryId == entry.Id);
        Assert.True(lockedHit.IsEncrypted);
        Assert.False(lockedHit.DecryptionFailed);
        Assert.Equal(string.Empty, lockedHit.Preview);

        // Tampered ciphertext: the row is classified DecryptionFailed
        // (the UI renders 「无法解密」) instead of silently showing
        // 「已加密」.
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        await TamperContentAsync(fixture.DatabasePath, entry.Id);
        var tampered = await search.SearchAsync("旅行");
        var tamperedHit = Assert.Single(tampered, result => result.EntryId == entry.Id);
        Assert.True(tamperedHit.IsEncrypted);
        Assert.True(tamperedHit.DecryptionFailed);
        Assert.Equal(string.Empty, tamperedHit.Preview);
    }

    // --- 「索引重建中」 state (§六.3/L4) ------------------------------

    [Fact]
    public async Task Rebuild_State_AndSearchNotice()
    {
        var fixture = await CreateFixtureAsync();
        await SeedEntryAsync(fixture.Repository, "重建状态内容词句", "状态篇");
        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        Assert.Equal(DiaryBulkJobState.NotStarted, fixture.RebuildJob.State);
        Assert.False(await fixture.RebuildJob.IsUpToDateAsync());

        var searchViewModel = new MobileSearchViewModel(
            new FakeSearchService(), null, fixture.Session, fixture.RebuildJob);
        Assert.True(searchViewModel.IsIndexRebuilding);
        Assert.Equal("索引重建中，正文搜索暂不完整", searchViewModel.IndexRebuildingText);

        var (started, result) = await fixture.RebuildJob.RunAsync();
        Assert.True(started);
        Assert.Equal(DiaryBulkJobState.Completed, result.FinalState);
        Assert.True(await fixture.RebuildJob.IsUpToDateAsync());
        Assert.False(searchViewModel.IsIndexRebuilding);
        Assert.Equal(string.Empty, searchViewModel.IndexRebuildingText);
    }

    // --- Lock gates: copy / share / entry info / open (§六/§六.4) -----

    [Fact]
    public async Task CardActions_CopyShare_LockedGate_UnlockedWorks()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var seeded = await SeedEntryAsync(fixture.Repository, "锁住的正文内容", "锁住的日记");
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        var lockedEntry = await fixture.Repository.GetByIdAsync(seeded.Id);
        Assert.NotNull(lockedEntry);
        Assert.Equal(string.Empty, lockedEntry.Content);
        Assert.True(lockedEntry.IsEncrypted);

        var fakeRepository = new FakeDiaryRepository();
        fakeRepository.Entries.Add(lockedEntry);
        var share = new RecordingShareService();
        var clipboard = new RecordingClipboardService();
        var viewModel = new MobileCardActionsViewModel(
            fakeRepository, new FakeTagRepository(), share, clipboard, null, fixture.Session);
        var unlockRequested = false;
        BookUnlockIntent? intent = null;
        viewModel.BookUnlockRequested += submitted => { unlockRequested = true; intent = submitted; };

        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(lockedEntry));
        await viewModel.CopyCardContentCommand.ExecuteAsync(null);
        Assert.Empty(clipboard.PlainCopies);
        Assert.Empty(clipboard.SensitiveCopies);
        Assert.True(unlockRequested);
        Assert.Equal(BookUnlockIntentKind.CopyEntry, intent?.Kind);
        Assert.Equal(seeded.Id, intent?.EntryId);

        unlockRequested = false;
        await viewModel.ShareCardCommand.ExecuteAsync(null);
        Assert.Empty(share.Shared);
        Assert.True(unlockRequested);

        // Unlocked, the same card copies the real content.
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        var unlockedEntry = await fixture.Repository.GetByIdAsync(seeded.Id);
        Assert.NotNull(unlockedEntry);
        fakeRepository.Entries[0] = unlockedEntry;
        unlockRequested = false;
        viewModel.OpenCardActionsCommand.Execute(new MobileEntryCardViewModel(unlockedEntry));
        await viewModel.CopyCardContentCommand.ExecuteAsync(null);
        Assert.False(unlockRequested);
        var copied = Assert.Single(clipboard.PlainCopies);
        Assert.Contains("锁住的正文内容", copied);
    }

    [Fact]
    public async Task EntryInfo_ExportShare_LockedGate()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var seeded = await SeedEntryAsync(fixture.Repository, "详情页的正文内容", "详情页的日记");
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        var lockedEntry = await fixture.Repository.GetByIdAsync(seeded.Id);
        Assert.NotNull(lockedEntry);
        Assert.True(lockedEntry.IsEncrypted);

        var fakeRepository = new FakeDiaryRepository();
        fakeRepository.Entries.Add(lockedEntry);
        var share = new RecordingShareService();
        var export = new RecordingExportFileService();
        var viewModel = new MobileEntryInfoViewModel(
            fakeRepository,
            new FakeAttachmentRepository(),
            new FakeTagRepository(),
            new FakeDocumentService(),
            share,
            export,
            CreateEditor(fakeRepository),
            null, null, null,
            fixture.Session);
        var unlockRequested = false;
        BookUnlockIntent? intent = null;
        viewModel.BookUnlockRequested += submitted => { unlockRequested = true; intent = submitted; };

        await viewModel.LoadAsync(seeded.Id, routeViaEditor: false);
        Assert.True(viewModel.RequiresUnlock);

        await viewModel.ExportCommand.ExecuteAsync(null);
        Assert.Empty(export.Saved);
        Assert.True(unlockRequested);
        Assert.Equal(BookUnlockIntentKind.ExportEntry, intent?.Kind);

        unlockRequested = false;
        await viewModel.ShareCommand.ExecuteAsync(null);
        Assert.Empty(share.Shared);
        Assert.True(unlockRequested);
    }

    [Fact]
    public async Task Profile_ExportBackup_LockedGate_AndSkipsUndecryptable()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var seeded = await SeedEntryAsync(fixture.Repository, "备份的正文内容", "备份的日记");
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        var lockedEntry = await fixture.Repository.GetByIdAsync(seeded.Id);
        Assert.NotNull(lockedEntry);

        // Locked: the whole-book backup exports nothing and asks for
        // the unlock page first — before ListAsync, so no empty
        // bodies are ever written.
        var lockedRepository = new FakeDiaryRepository();
        lockedRepository.Entries.Add(lockedEntry);
        var lockedExport = new RecordingExportFileService();
        var lockedProfile = new MobileProfileViewModel(
            lockedRepository, new FakeTagRepository(), new FakeSettingsService(),
            lockedExport, null, fixture.Session);
        var unlockRequested = false;
        BookUnlockIntent? intent = null;
        lockedProfile.BookUnlockRequested += submitted => { unlockRequested = true; intent = submitted; };
        await lockedProfile.ExportBackupCommand.ExecuteAsync(null);
        Assert.True(unlockRequested);
        Assert.Equal(BookUnlockIntentKind.WholeBookBackup, intent?.Kind);
        Assert.Empty(lockedExport.Saved);

        // Unlocked: an undecryptable row is skipped and reported in
        // the backup status (the same rule as the encryption page's
        // plaintext backup).
        var unlockedRepository = new FakeDiaryRepository();
        unlockedRepository.Entries.Add(new DiaryEntry
        {
            Title = "好日记",
            Content = "好内容",
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
        });
        unlockedRepository.Entries.Add(new DiaryEntry
        {
            Title = "坏日记",
            Content = string.Empty,
            DiaryDate = DateOnly.FromDateTime(DateTime.Today),
            IsEncrypted = true,
            DecryptionFailed = true,
        });
        var unlockedExport = new RecordingExportFileService();
        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        var unlockedProfile = new MobileProfileViewModel(
            unlockedRepository, new FakeTagRepository(), new FakeSettingsService(),
            unlockedExport, null, fixture.Session);
        await unlockedProfile.ExportBackupCommand.ExecuteAsync(null);
        var saved = Assert.Single(unlockedExport.Saved);
        Assert.Contains("好日记", saved.Content);
        Assert.DoesNotContain("坏日记", saved.Content);
        Assert.Contains("跳过 1 篇", unlockedProfile.BackupStatusText);
    }

    [Fact]
    public async Task OpenGate_LockedEntry_RoutesToUnlock_UnlockedOpens()
    {
        var fixture = await CreateFixtureAsync();
        await SetupUnlockedAsync(fixture);
        var seeded = await SeedEntryAsync(fixture.Repository, "打开的正文内容", "打开的日记");
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        var lockedEntry = await fixture.Repository.GetByIdAsync(seeded.Id);
        Assert.NotNull(lockedEntry);

        // The shared gate itself: plaintext / unlocked / no session
        // never require unlock; locked ciphertext always does.
        Assert.False(DiaryEntryLockGate.RequiresUnlock(
            new DiaryEntry { Content = "plain" }, fixture.Session));
        Assert.False(DiaryEntryLockGate.RequiresUnlock(lockedEntry, null));
        Assert.True(DiaryEntryLockGate.RequiresUnlock(lockedEntry, fixture.Session));

        var fakeRepository = new FakeDiaryRepository();
        fakeRepository.Entries.Add(lockedEntry);
        var editor = CreateEditor(fakeRepository);
        var cardActions = new MobileCardActionsViewModel(
            fakeRepository, new FakeTagRepository(),
            new RecordingShareService(), new RecordingClipboardService(), null, fixture.Session);
        var sessionViewModel = new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(fakeRepository),
            fakeRepository,
            new FakeFilePickerService(),
            cardActions,
            null, null, null, null,
            fixture.Session);
        var unlockRequested = false;
        BookUnlockIntent? intent = null;
        sessionViewModel.BookUnlockRequested += submitted => { unlockRequested = true; intent = submitted; };

        await sessionViewModel.OpenEntryAsync(seeded.Id);
        Assert.True(unlockRequested);
        Assert.Equal(BookUnlockIntentKind.OpenEntry, intent?.Kind);
        Assert.Equal(seeded.Id, intent?.EntryId);
        Assert.False(sessionViewModel.IsEditorOpen);

        Assert.Equal(DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(DiaryPassword));
        Assert.False(DiaryEntryLockGate.RequiresUnlock(lockedEntry, fixture.Session));
        var unlockedEntry = await fixture.Repository.GetByIdAsync(seeded.Id);
        Assert.NotNull(unlockedEntry);
        fakeRepository.Entries[0] = unlockedEntry;
        unlockRequested = false;
        await sessionViewModel.OpenEntryAsync(seeded.Id);
        Assert.False(unlockRequested);
        Assert.True(sessionViewModel.IsEditorOpen);
    }

    // --- 「已加密」/「无法解密」 marks (§六.4) --------------------------

    [Fact]
    public void Markers_LockedEncrypted_AndUndecryptable_AgreeEverywhere()
    {
        var localizer = LocalizationService.Instance;
        var lockedEntry = new DiaryEntry
        {
            Title = "锁住的篇",
            Content = string.Empty,
            IsEncrypted = true,
            DiaryDate = new DateOnly(2026, 12, 10),
        };
        var tamperedEntry = new DiaryEntry
        {
            Title = "损坏的篇",
            Content = string.Empty,
            IsEncrypted = true,
            DecryptionFailed = true,
            DiaryDate = new DateOnly(2026, 12, 10),
        };
        var now = DateTimeOffset.UtcNow;

        // Desktop list item.
        Assert.Equal(
            "已加密",
            new DiaryEntryListItemViewModel(lockedEntry, localizer, _ => null).Snippet);
        Assert.Equal(
            "无法解密",
            new DiaryEntryListItemViewModel(tamperedEntry, localizer, _ => null).Snippet);

        // Search result segments.
        var lockedSegments = new SearchResultViewModel(
            new DiarySearchResult(lockedEntry.Id, lockedEntry.Title, string.Empty, lockedEntry.DiaryDate, null, now, IsEncrypted: true),
            "旅行").Segments;
        Assert.Equal(["已加密"], lockedSegments.Select(segment => segment.Text));
        var tamperedSegments = new SearchResultViewModel(
            new DiarySearchResult(tamperedEntry.Id, tamperedEntry.Title, string.Empty, tamperedEntry.DiaryDate, null, now, IsEncrypted: true, DecryptionFailed: true),
            "旅行").Segments;
        Assert.Equal(["无法解密"], tamperedSegments.Select(segment => segment.Text));

        // Recycle bin item.
        var lockedBin = new RecycleBinItemViewModel(lockedEntry, localizer);
        Assert.True(lockedBin.HasEncryptionStatus);
        Assert.Equal("已加密", lockedBin.EncryptionStatusText);
        var tamperedBin = new RecycleBinItemViewModel(tamperedEntry, localizer);
        Assert.True(tamperedBin.HasEncryptionStatus);
        Assert.Equal("无法解密", tamperedBin.EncryptionStatusText);
    }

    // --- Statistics / reminders regression (§六.4) ----------------------

    [Fact]
    public async Task StatisticsAndReminders_UnchangedByEncryption()
    {
        var fixture = await CreateFixtureAsync();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var yesterday = today.AddDays(-1);
        var lastYear = new DateOnly(today.Year - 1, today.Month, today.Day);
        await SeedEntryAsync(fixture.Repository, "一二三四五", "今天", today);
        await SeedEntryAsync(fixture.Repository, "hello world", "昨天", yesterday);
        await SeedEntryAsync(fixture.Repository, "去年今日内容", "去年今日", lastYear);

        var statisticsService = new DiaryStatisticsService(fixture.Repository);
        var before = await statisticsService.GetStatisticsAsync(today);
        var entriesBefore = await fixture.Repository.ListAsync();
        var digestBefore = ReminderPolicy.SummarizeOnThisDay(entriesBefore, today);
        Assert.NotNull(digestBefore);

        await SetupUnlockedAsync(fixture);
        var (_, bulk) = await fixture.Job.RunEncryptAsync();
        Assert.Equal(DiaryBulkJobState.Completed, bulk.FinalState);

        // Statistics read WordCount + dates only: encryption must not
        // move a single number.
        var after = await statisticsService.GetStatisticsAsync(today);
        Assert.Equal(before.TotalWords, after.TotalWords);
        Assert.Equal(before.CurrentStreak, after.CurrentStreak);
        Assert.Equal(before.TotalEntries, after.TotalEntries);
        Assert.Equal(before.TotalDays, after.TotalDays);
        var entriesUnlocked = await fixture.Repository.ListAsync();
        Assert.Equal(digestBefore, ReminderPolicy.SummarizeOnThisDay(entriesUnlocked, today));

        // Locked, the reminder path still sees the same dates (the
        // content reads back empty, the dates do not).
        fixture.Session.Lock();
        await fixture.Repository.PendingLockClearTask;
        var entriesLocked = await fixture.Repository.ListAsync();
        Assert.Equal(digestBefore, ReminderPolicy.SummarizeOnThisDay(entriesLocked, today));
    }

    // --- Two-shell entry points (view level) ----------------------------

    [Fact]
    public void ProductionShell_BookManagementEntryReachableOnBothShells()
    {
        // BuildServiceProvider reconfigures the shared localizer,
        // whose NotifyObserversLocked touches every live {localize:Loc}
        // binding — including views from earlier tests that are dead
        // but uncollected. Collect them first (the same hazard
        // LocalizationTestHost documents for language switches).
        LocalizationTestHost.ReleaseUiObservers();
        using var provider = AppBootstrapper.BuildServiceProvider();
        var desktop = provider.GetRequiredService<MainViewModel>();
        var mobile = provider.GetRequiredService<MobileMainViewModel>();

        // One shared page view-model behind both shells' entries.
        Assert.NotNull(desktop.DiaryEncryption);
        Assert.NotNull(mobile.DiaryEncryption);
        Assert.Same(desktop.DiaryEncryption, mobile.DiaryEncryption);

        // C1: the single entry on both shells is diary-book
        // management (the old diary-encryption row/page is gone).
        var settings = provider.GetRequiredService<SettingsViewModel>();
        var settingsRequested = false;
        settings.BookManagementRequested += (_, _) => settingsRequested = true;
        settings.OpenBookManagementCommand.Execute(null);
        Assert.True(settingsRequested);

        var profile = provider.GetRequiredService<MobileProfileViewModel>();
        profile.OpenBookCommand.Execute(null);
        Assert.Equal(MobileProfilePage.Book, profile.CurrentPage);
        Assert.True(profile.IsBookPage);

        // The first-use wizard is the same singleton behind both shells.
        Assert.NotNull(desktop.BookSetupWizard);
        Assert.NotNull(mobile.BookSetupWizard);
        Assert.Same(desktop.BookSetupWizard, mobile.BookSetupWizard);
    }
}
