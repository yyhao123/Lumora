using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using System.Collections.Concurrent;

namespace Shiguang.Tests;

/// <summary>
/// End-to-end multi-device alternating-use regression tests
/// (2026-12-24): cold-start freshness bypass, unlocked-later
/// deferred startup check, save-before-sync task coordination,
/// consecutive-edit batching, close-with-pending/offline
/// recovery, zero-request idle operations, shard write version
/// rollback protection, and ETag mismatch cache rejection.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncMultiDeviceHandoffTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        private WebDavCredentials? _credentials =
            new("https://dav.example.com/dav/shiguang/", "user@example.com", "app-pw");

        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default)
        {
            _credentials = credentials;
            return Task.FromResult(WebDavCredentialStoreResult.Stored);
        }

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_credentials is null
                ? WebDavCredentialRetrieveResult.Fail(WebDavCredentialRetrieveOutcome.NotStored)
                : new WebDavCredentialRetrieveResult(
                    WebDavCredentialRetrieveOutcome.Retrieved, _credentials));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            _credentials = null;
            return Task.FromResult(true);
        }
    }

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }
        public required SyncCoordinator Coordinator { get; init; }

        public async Task<DiaryEntry> WriteEntryAsync(string title, string content)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                DiaryDate = new DateOnly(2026, 12, 24),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            try { Directory.Delete(DirectoryPath, recursive: true); } catch { }
        }
    }

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient client,
        bool setupNewBook = true,
        bool unlockExisting = true,
        string? existingDir = null,
        TimeProvider? timeProvider = null,
        TimeSpan? appOpenDelay = null)
    {
        var directory = existingDir ?? Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var coordinator = new SyncCoordinator(
            store, session, new FakeCustody(), new WebDavRequestGate(),
            Path.Combine(directory, "no-backup"),
            (_, _) => client,
            timeProvider: timeProvider,
            appOpenDelay: appOpenDelay ?? TimeSpan.Zero);

        if (existingDir is not null)
        {
            await session.InitializeAsync();
            if (unlockExisting)
            {
                Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
            }
        }
        else if (setupNewBook)
        {
            await session.SetupAsync(Password, FastParameters());
        }

        return new Device
        {
            DirectoryPath = directory,
            Diary = diary,
            Session = session,
            Store = store,
            Coordinator = coordinator,
        };
    }

    private static async Task<(Device Pc, Device Phone, DiaryEntry Seed)>
        SetupTwoDeviceAsync(FakeWebDavServer server, ManualTimeProvider clock)
    {
        var pcDir = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        var phoneDir = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));

        var pc = await CreateDeviceAsync(server, setupNewBook: true, existingDir: null, timeProvider: clock);
        var seed = await pc.WriteEntryAsync("初稿", "原始内容");
        var init = await pc.Coordinator.InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.Completed, init!.Outcome);
        await pc.Store.SetMetaAsync(SyncMetaKeys.LastSyncAtUtc, clock.GetUtcNow().ToString("O"));

        var phone = await CreateDeviceAsync(server, setupNewBook: false, existingDir: null, timeProvider: clock);
        var join = await phone.Coordinator.JoinEmptyBookAsync(Password);
        Assert.True(join!.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        await phone.Store.SetMetaAsync(SyncMetaKeys.LastSyncAtUtc, clock.GetUtcNow().ToString("O"));

        _ = pcDir;
        _ = phoneDir;
        return (pc, phone, seed);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(await predicate(), "Condition not met before timeout.");
    }

    [Fact]
    public async Task Scenario1_PcWrites_PhoneColdStartsWithinOneMinute_PullsNewEntry()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var (pc, phone, _) = await SetupTwoDeviceAsync(server, clock);
        var phoneDir = phone.DirectoryPath;
        phone.Dispose(); // Phone closed at 10:00 after syncing.

        // PC creates a new entry at 10:00:30 and uploads.
        clock.Advance(TimeSpan.FromSeconds(30));
        var added = await pc.WriteEntryAsync("早上电脑写的", "内容ABC");
        var push = await pc.Coordinator.SyncNowAsync(SyncTrigger.EditorExit);
        Assert.Equal(SyncOutcome.Completed, push!.Outcome);

        // Phone cold-starts at 10:01 (< 5 min freshness window!).
        clock.Advance(TimeSpan.FromSeconds(30));
        using var phoneReopened = await CreateDeviceAsync(
            server, setupNewBook: false, existingDir: phoneDir,
            timeProvider: clock, appOpenDelay: TimeSpan.Zero);
        await phoneReopened.Coordinator.InitializeAsync();

        await WaitUntilAsync(async () => await phoneReopened.Diary.GetByIdAsync(added.Id) is not null);
        var loaded = await phoneReopened.Diary.GetByIdAsync(added.Id);
        Assert.Equal("早上电脑写的", loaded!.Title);
        Assert.Equal("内容ABC", loaded.Content);
        pc.Dispose();
    }

    [Fact]
    public async Task Scenario2_PhoneEdits_PcColdStartsWithinOneMinute_PullsUpdate()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var (pc, phone, seed) = await SetupTwoDeviceAsync(server, clock);
        var pcDir = pc.DirectoryPath;
        pc.Dispose(); // PC closed at 10:00 after syncing.

        // Phone modifies the entry at 10:00:30 and uploads.
        clock.Advance(TimeSpan.FromSeconds(30));
        seed.Title = "手机修改后的标题";
        seed.Content = "手机修改后的正文";
        await phone.Diary.SaveAsync(seed);
        var push = await phone.Coordinator.SyncNowAsync(SyncTrigger.EditorExit);
        Assert.Equal(SyncOutcome.Completed, push!.Outcome);

        // PC cold-starts at 10:01 (< 5 min freshness window!).
        clock.Advance(TimeSpan.FromSeconds(30));
        using var pcReopened = await CreateDeviceAsync(
            server, setupNewBook: false, existingDir: pcDir,
            timeProvider: clock, appOpenDelay: TimeSpan.Zero);
        await pcReopened.Coordinator.InitializeAsync();

        await WaitUntilAsync(async () =>
            (await pcReopened.Diary.GetByIdAsync(seed.Id))?.Content == "手机修改后的正文");
        var loaded = await pcReopened.Diary.GetByIdAsync(seed.Id);
        Assert.Equal("手机修改后的标题", loaded!.Title);
        Assert.Equal("手机修改后的正文", loaded.Content);
        phone.Dispose();
    }

    [Fact]
    public async Task Scenario3_SwitchEntryWhileSaveInFlight_WaitsForRealCommit()
    {
        var dir = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var storage = new StorageOptions(Path.Combine(dir, "shiguang.db"));
            var realDiary = new SqliteDiaryRepository(storage);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayedRepo = new DelayedSaveDiaryRepository(realDiary, entered, gate);

            var categories = new SqliteDiaryCategoryRepository(storage);
            var settings = new SqliteSettingsService(storage);
            var attachments = new AttachmentStorageService(storage, new SqliteAttachmentRepository(storage));
            var editor = new DiaryEditorViewModel(
                delayedRepo, new EditorDocumentService(storage), attachments, settings, categories);

            var entryA = new DiaryEntry { Title = "A", Content = "A0", EditorMode = EntryEditorMode.Markdown, DiaryDate = new DateOnly(2026, 12, 24) };
            var entryB = new DiaryEntry { Title = "B", Content = "B0", EditorMode = EntryEditorMode.Markdown, DiaryDate = new DateOnly(2026, 12, 24) };
            await realDiary.SaveAsync(entryA);
            await realDiary.SaveAsync(entryB);

            editor.LoadEntry(entryA);
            editor.MarkdownSource = "A-updated-while-switching";
            var saveA = editor.SaveAsync(isAutoSave: true);
            await entered.Task;

            // User immediately switches to Entry B while A's save is STILL blocked.
            // LoadEntry resets IsSaving = false immediately!
            editor.LoadEntry(entryB);
            Assert.False(editor.IsSaving);

            // WaitForPendingSavesAsync MUST still wait for A's real save task.
            var waitTask = editor.WaitForPendingSavesAsync();
            Assert.False(waitTask.IsCompleted);

            gate.SetResult();
            await Task.WhenAll(saveA, waitTask);

            var savedA = await realDiary.GetByIdAsync(entryA.Id);
            Assert.NotNull(savedA);
            Assert.Equal("A-updated-while-switching", savedA!.Content);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Scenario5_OfflineEditAndClose_PreservesPending_SyncsAfterReconnect()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var switchable = new OfflineSwitchClient(server);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var (pc, phone, seed) = await SetupTwoDeviceAsync(server, clock);
        var pcDir = pc.DirectoryPath;
        pc.Dispose();

        // Simulate offline for PC.
        switchable.IsOffline = true;
        using var pcOffline = await CreateDeviceAsync(
            switchable, setupNewBook: false, existingDir: pcDir,
            timeProvider: clock, appOpenDelay: TimeSpan.FromHours(1));
        seed.Content = "离线修改未丢";
        await pcOffline.Diary.SaveAsync(seed);
        Assert.True(await pcOffline.Store.PendingCountAsync() > 0);

        // Close while offline.
        await pcOffline.Coordinator.FlushPendingOnDesktopCloseAsync();
        Assert.True(await pcOffline.Store.PendingCountAsync() > 0);
        pcOffline.Dispose();

        // Network returns, PC reopens.
        switchable.IsOffline = false;
        using var pcOnline = await CreateDeviceAsync(
            switchable, setupNewBook: false, existingDir: pcDir,
            timeProvider: clock, appOpenDelay: TimeSpan.Zero);
        await pcOnline.Coordinator.InitializeAsync();

        await WaitUntilAsync(async () => await pcOnline.Store.PendingCountAsync() == 0);

        var pull = await phone.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, pull!.Outcome);
        Assert.Equal("离线修改未丢", (await phone.Diary.GetByIdAsync(seed.Id))!.Content);
        phone.Dispose();
    }

    [Fact]
    public async Task Scenario6_IdleOperations_ZeroRequests()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var (pc, phone, _) = await SetupTwoDeviceAsync(server, clock);
        using var _pc = pc;
        using var _phone = phone;

        // Establish an in-session sync timestamp.
        await pc.Coordinator.SyncNowAsync(SyncTrigger.Manual);
        var baseline = server.RequestCount;

        // Short window activation (alt-tab / settings open & close).
        clock.Advance(TimeSpan.FromSeconds(5));
        await pc.Coordinator.NotifyForegroundAsync();

        // Opening editor, reverting (nothing pending), exiting editor.
        pc.Coordinator.SetEditingSession(true);
        await pc.Coordinator.NotifyEditorExitedAsync();

        // Closing app with nothing pending.
        await pc.Coordinator.FlushPendingOnDesktopCloseAsync();

        Assert.Equal(baseline, server.RequestCount);
    }

    [Fact]
    public async Task Scenario8_ShardWrite_VersionRollbackBlocked_DoesNotReportCompleted()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var dir = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var storage = new StorageOptions(Path.Combine(dir, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            diary.EncryptionSession = session;
            var store = new SqliteSyncStore(storage);
            await session.SetupAsync(Password, FastParameters());

            var entry = new DiaryEntry
            {
                Title = "并发版本回退测试",
                Content = "v1",
                DiaryDate = new DateOnly(2026, 12, 24),
            };
            await diary.SaveAsync(entry);

            var racingClient = new ConcurrentShardWriteInterceptor(server);
            var engine = new SyncEngine(
                store, session, racingClient,
                new SyncEngineOptions
                {
                    NoBackupDirectory = Path.Combine(dir, "no-backup"),
                    DelayAsync = (_, _) => Task.CompletedTask,
                    EngineOwnsGating = true,
                },
                new WebDavRequestGate());

            var init = await engine.InitializeLibraryAsync(SyncMode.Sharded);
            Assert.Equal(SyncOutcome.Completed, init.Outcome);
            var deviceId = await store.EnsureDeviceIdAsync(Path.Combine(dir, "no-backup"));
            var shardPath = SyncLayout.ShardPath(deviceId);
            var initialShardRaw = (await server.GetAsync(shardPath)).Content;
            var initialShard = SyncManifestCodec.Deserialize(initialShardRaw);
            Assert.Equal(1, initialShard.ManifestRevision);

            // Prepare local edit (would publish rev 2).
            entry.Content = "v2-local";
            await diary.SaveAsync(entry);

            // During object upload PUT, another writer advances the
            // remote shard to revision 11!
            racingClient.OnFirstObjectPut = async () =>
            {
                var rev11 = initialShard with { ManifestRevision = 11 };
                var rev11Bytes = SyncManifestCodec.Serialize(rev11);
                await server.PutAsync(shardPath, rev11Bytes, WebDavWriteCondition.None, "application/json");
            };

            var round = await engine.SyncAsync(SyncTrigger.EditorExit);
            var finalShard = SyncManifestCodec.Deserialize((await server.GetAsync(shardPath)).Content);

            Assert.Equal(11, finalShard.ManifestRevision);
            Assert.NotEqual(SyncOutcome.Completed, round.Outcome);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Scenario9_ColdStartLocked_NoRequestsUntilUnlock_ThenPullsOnce()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
        var (pc, phone, seed) = await SetupTwoDeviceAsync(server, clock);
        var pcDir = pc.DirectoryPath;
        pc.Dispose();

        // Phone updates an encrypted entry while PC is closed.
        seed.Content = "解锁后拉取";
        await phone.Diary.SaveAsync(seed);
        var push = await phone.Coordinator.SyncNowAsync(SyncTrigger.EditorExit);
        Assert.Equal(SyncOutcome.Completed, push!.Outcome);

        // PC cold-starts while LOCKED.
        var beforeLockedStart = server.RequestCount;
        using var pcLocked = await CreateDeviceAsync(
            server, setupNewBook: false, unlockExisting: false, existingDir: pcDir,
            timeProvider: clock, appOpenDelay: TimeSpan.Zero);
        await pcLocked.Coordinator.InitializeAsync();
        await Task.Delay(100);
        Assert.Equal(beforeLockedStart, server.RequestCount);

        // User unlocks -> deferred cold-start check runs once and pulls the edit.
        Assert.Equal(DiaryUnlockResult.Success, await pcLocked.Session.UnlockAsync(Password));
        await WaitUntilAsync(async () =>
            (await pcLocked.Diary.GetByIdAsync(seed.Id))?.Content == "解锁后拉取");
        Assert.Equal("解锁后拉取", (await pcLocked.Diary.GetByIdAsync(seed.Id))!.Content);
        phone.Dispose();
    }

    [Fact]
    public async Task ETagCache_DisagreeingPropFindAndGetETag_NotCached()
    {
        var server = new FakeWebDavServer();
        var dir = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var storage = new StorageOptions(Path.Combine(dir, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            diary.EncryptionSession = session;
            var store = new SqliteSyncStore(storage);
            await session.SetupAsync(Password, FastParameters());
            await diary.SaveAsync(new DiaryEntry
            {
                Title = "ETag",
                Content = "body",
                DiaryDate = new DateOnly(2026, 12, 24),
            });

            var engine = new SyncEngine(
                store, session, server,
                new SyncEngineOptions
                {
                    NoBackupDirectory = Path.Combine(dir, "no-backup"),
                    DelayAsync = (_, _) => Task.CompletedTask,
                    EngineOwnsGating = true,
                },
                new WebDavRequestGate());
            await engine.InitializeLibraryAsync(SyncMode.Sharded);
            var deviceId = await store.EnsureDeviceIdAsync(Path.Combine(dir, "no-backup"));

            var mismatchClient = new DisagreeingETagClient(server);
            var transport = new ShardedManifestTransport(mismatchClient);

            await transport.ReadAllAsync(deviceId);
            var firstGets = mismatchClient.ShardGetCount;
            Assert.Equal(1, firstGets);

            // Second read must NOT trust the stale PROPFIND ETag.
            await transport.ReadAllAsync(deviceId);
            Assert.Equal(2, mismatchClient.ShardGetCount);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private sealed class DelayedSaveDiaryRepository(
        IDiaryRepository inner,
        TaskCompletionSource entered,
        TaskCompletionSource gate) : IDiaryRepository
    {
        public async Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            await inner.SaveAsync(entry, cancellationToken).ConfigureAwait(false);
        }

        public Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default) => inner.GetDefaultBookAsync(cancellationToken);
        public Task RenameBookAsync(Guid bookId, string name, CancellationToken cancellationToken = default) => inner.RenameBookAsync(bookId, name, cancellationToken);
        public Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default) => inner.ListByDateAsync(date, cancellationToken);
        public Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default) => inner.ListFilteredAsync(filter, cancellationToken);
        public Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
        public Task UpdateMetadataAsync(DiaryEntry entry, CancellationToken cancellationToken = default) => inner.UpdateMetadataAsync(entry, cancellationToken);
        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) => inner.DeleteAsync(id, cancellationToken);
        public Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default) => inner.ListDeletedAsync(cancellationToken);
        public Task RestoreAsync(Guid id, CancellationToken cancellationToken = default) => inner.RestoreAsync(id, cancellationToken);
        public Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default) => inner.DeletePermanentlyAsync(id, cancellationToken);
    }

    private sealed class ConcurrentShardWriteInterceptor(IWebDavClient inner) : IWebDavClient
    {
        private int _triggered;
        public Func<Task>? OnFirstObjectPut { get; set; }
        public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

        public Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default) => inner.GetAsync(path, cancellationToken);
        public Task<WebDavGetResult> GetBoundedAsync(string path, int maxBytes, CancellationToken cancellationToken = default) => inner.GetBoundedAsync(path, maxBytes, cancellationToken);

        public async Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
            string? contentType = null, CancellationToken cancellationToken = default)
        {
            var result = await inner.PutAsync(path, content, condition, contentType, cancellationToken).ConfigureAwait(false);
            if (path.Contains("entries/", StringComparison.Ordinal)
                && OnFirstObjectPut is { } callback
                && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                await callback().ConfigureAwait(false);
            }

            return result;
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);
        public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default) => inner.CreateCollectionAsync(path, cancellationToken);
        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(string path, CancellationToken cancellationToken = default) => inner.ListAsync(path, cancellationToken);
        public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default) => inner.HeadAsync(path, cancellationToken);
    }

    private sealed class OfflineSwitchClient(IWebDavClient inner) : IWebDavClient
    {
        public bool IsOffline { get; set; }
        public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

        private void ThrowIfOffline(string method)
        {
            if (IsOffline)
            {
                throw new WebDavSyncException(WebDavErrorKind.NetworkError, method);
            }
        }

        public Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("GET");
            return inner.GetAsync(path, cancellationToken);
        }

        public Task<WebDavGetResult> GetBoundedAsync(string path, int maxBytes, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("GET");
            return inner.GetBoundedAsync(path, maxBytes, cancellationToken);
        }

        public Task<WebDavPutResult> PutAsync(string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition, string? contentType = null, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("PUT");
            return inner.PutAsync(path, content, condition, contentType, cancellationToken);
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("DELETE");
            return inner.DeleteAsync(path, cancellationToken);
        }

        public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("MKCOL");
            return inner.CreateCollectionAsync(path, cancellationToken);
        }

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("PROPFIND");
            return inner.ListAsync(path, cancellationToken);
        }

        public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("HEAD");
            return inner.HeadAsync(path, cancellationToken);
        }
    }

    private sealed class DisagreeingETagClient(IWebDavClient inner) : IWebDavClient
    {
        public int ShardGetCount { get; private set; }
        public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

        public async Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default)
        {
            if (path.Contains("manifests/", StringComparison.Ordinal))
            {
                ShardGetCount++;
                var res = await inner.GetAsync(path, cancellationToken).ConfigureAwait(false);
                return new WebDavGetResult(res.Content, "\"get-etag-different\"");
            }

            return await inner.GetAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public Task<WebDavGetResult> GetBoundedAsync(string path, int maxBytes, CancellationToken cancellationToken = default) => inner.GetBoundedAsync(path, maxBytes, cancellationToken);
        public Task<WebDavPutResult> PutAsync(string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition, string? contentType = null, CancellationToken cancellationToken = default) => inner.PutAsync(path, content, condition, contentType, cancellationToken);
        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);
        public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default) => inner.CreateCollectionAsync(path, cancellationToken);

        public async Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(string path, CancellationToken cancellationToken = default)
        {
            var entries = await inner.ListAsync(path, cancellationToken).ConfigureAwait(false);
            return entries.Select(e => e.Name.EndsWith(".json", StringComparison.Ordinal)
                ? e with { ETag = "\"propfind-etag-stale\"" }
                : e).ToList();
        }

        public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default) => inner.HeadAsync(path, cancellationToken);
    }
}
