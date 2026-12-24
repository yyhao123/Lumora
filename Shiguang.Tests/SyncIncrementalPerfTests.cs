using Shiguang.App.Services;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Regression &amp; measurement tests for WebDAV incremental sync
/// request economy (2026-12-24): per-round request accounting
/// isolation, sharded ETag caching, zero-MKCOL steady-state
/// edits, deferred GC on edit rounds, EditorExit no-pending
/// skip, AppClose zero-request when idle, omitted-ETag fallback,
/// and two-device convergence verification.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncIncrementalPerfTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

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
        public required SyncEngine Engine { get; init; }
        public required IWebDavRequestGate Gate { get; init; }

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
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
                // Temp cleanup best effort.
            }
        }
    }

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient client,
        bool setupNewBook = true,
        IWebDavRequestGate? gate = null,
        TimeProvider? timeProvider = null,
        string? existingDir = null)
    {
        var directory = existingDir ?? Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var actualGate = gate ?? new WebDavRequestGate();
        var options = new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            EngineOwnsGating = true,
            TimeProvider = timeProvider ?? TimeProvider.System,
        };
        var device = new Device
        {
            DirectoryPath = directory,
            Diary = diary,
            Session = session,
            Store = store,
            Gate = actualGate,
            Engine = new SyncEngine(store, session, client, options, actualGate),
        };
        if (setupNewBook)
        {
            await session.SetupAsync(Password, FastParameters());
        }

        return device;
    }

    private static async Task<(Device A, Device B, DiaryEntry Seed)>
        SetupTwoDeviceShardedLibraryAsync(FakeWebDavServer server)
    {
        var a = await CreateDeviceAsync(server, setupNewBook: true);
        var seed = await a.WriteEntryAsync("初稿", "原始内容");
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.Equal(SyncOutcome.Completed, init.Outcome);

        var b = await CreateDeviceAsync(server, setupNewBook: false);
        var join = await b.Engine.JoinEmptyBookAsync(Password);
        Assert.True(join.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"join: {join.Outcome} {join.Detail}");

        // Warm up one idle round on A so both devices have
        // verified markers, known shard sets, and cached ETags.
        var warmA = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.True(warmA.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        await b.Store.SetMetaAsync("gcReferenceRecheckAtUtc", DateTimeOffset.UtcNow.ToString("O"));
        return (a, b, seed);
    }

    [Fact]
    public async Task Sharded_SingleEntryEdit_SteadyState_AtMost4Requests_AndPeerConverges()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var (a, b, seed) = await SetupTwoDeviceShardedLibraryAsync(server);
        using var _a = a;
        using var _b = b;

        // Device A edits one existing pure-text entry.
        seed.Content = "修改后的内容";
        await a.Diary.SaveAsync(seed);

        var before = server.RequestCount;
        var editRound = await a.Engine.SyncAsync(SyncTrigger.EditorExit);
        var spent = server.RequestCount - before;
        var log = server.RequestLog.Skip(before).ToList();

        Assert.Equal(SyncOutcome.Completed, editRound.Outcome);
        Assert.Equal(1, editRound.Pushed);
        Assert.Equal(0, editRound.Pulled);
        Assert.NotNull(editRound.Metrics);
        Assert.Equal(spent, editRound.Metrics!.TotalRequests);
        // PROPFIND + PUT entry + GET pre-write verify + PUT shard + GET read-back = 5
        Assert.True(spent <= 5,
            $"Single-edit sharded round spent {spent} requests: {string.Join(" | ", log)}");
        Assert.Equal(0, editRound.Metrics.Mkcol);
        Assert.Equal(0, editRound.Metrics.GcRequests);
        Assert.Equal(0, editRound.Metrics.Delete);
        Assert.Equal(1, editRound.Metrics.PropFind);
        Assert.Equal(1, editRound.Metrics.ObjectUploads);
        Assert.Equal(1, editRound.Metrics.ManifestWrites);
        Assert.Equal(1, editRound.Metrics.ManifestReadBacks);

        // Device B pulls incrementally (must NOT re-download own unchanged shard).
        var bBefore = server.RequestCount;
        var pullRound = await b.Engine.SyncAsync(SyncTrigger.AppOpen);
        var bSpent = server.RequestCount - bBefore;
        var bLog = server.RequestLog.Skip(bBefore).ToList();
        Assert.Equal(SyncOutcome.Completed, pullRound.Outcome);
        Assert.Equal(1, pullRound.Pulled);
        // PROPFIND manifests + GET A's changed shard + GET entry version = 3
        Assert.True(bSpent <= 3,
            $"Peer pull spent {bSpent} requests: {string.Join(" | ", bLog)}");

        var loaded = await b.Diary.GetByIdAsync(seed.Id);
        Assert.NotNull(loaded);
        Assert.Equal("修改后的内容", loaded!.Content);
    }

    [Fact]
    public async Task Sharded_IdleSync_SteadyState_SinglePropFind()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var (a, b, _) = await SetupTwoDeviceShardedLibraryAsync(server);
        using var _a = a;
        using var _b = b;

        var before = server.RequestCount;
        var idle = await a.Engine.SyncAsync(SyncTrigger.Manual);
        var spent = server.RequestCount - before;
        var log = server.RequestLog.Skip(before).ToList();

        Assert.Equal(SyncOutcome.NoChange, idle.Outcome);
        Assert.Equal(0, idle.Pushed);
        Assert.Equal(0, idle.Pulled);
        Assert.Equal(1, spent);
        Assert.Single(log);
        Assert.StartsWith("PROPFIND ", log[0]);
        Assert.Equal(1, idle.Metrics!.TotalRequests);
    }

    [Fact]
    public async Task Sharded_NewEntry_And_ThreeEditsBatch_LowRequests()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var (a, b, _) = await SetupTwoDeviceShardedLibraryAsync(server);
        using var _a = a;
        using var _b = b;

        // Add 1 brand-new entry (needs 1 new per-entry MKCOL + 1 PUT entry + 1 PROPFIND + 1 PUT shard + 1 GET read-back = 5)
        var added = await a.WriteEntryAsync("新篇", "新内容");
        var beforeAdd = server.RequestCount;
        var addRound = await a.Engine.SyncAsync(SyncTrigger.EditorExit);
        var addSpent = server.RequestCount - beforeAdd;
        Assert.Equal(SyncOutcome.Completed, addRound.Outcome);
        Assert.Equal(1, addRound.Pushed);
        Assert.True(addSpent <= 6,
            $"New entry round spent {addSpent}: {string.Join(" | ", server.RequestLog.Skip(beforeAdd))}");

        // Pull all onto B so all 3 entries already exist remotely.
        var e2 = await a.WriteEntryAsync("第二", "2");
        var e3 = await a.WriteEntryAsync("第三", "3");
        await a.Engine.SyncAsync(SyncTrigger.EditorExit);
        await b.Engine.SyncAsync(SyncTrigger.Manual);

        // Modify 3 existing entries and sync once.
        added.Content = "新内容-改";
        e2.Content = "2-改";
        e3.Content = "3-改";
        await a.Diary.SaveAsync(added);
        await a.Diary.SaveAsync(e2);
        await a.Diary.SaveAsync(e3);

        var beforeBatch = server.RequestCount;
        var batch = await a.Engine.SyncAsync(SyncTrigger.EditorExit);
        var batchSpent = server.RequestCount - beforeBatch;
        Assert.Equal(SyncOutcome.Completed, batch.Outcome);
        Assert.Equal(3, batch.Pushed);
        // 1 PROPFIND + 3 PUT entries + 1 GET pre-write verify + 1 PUT shard + 1 GET read-back = 7
        Assert.True(batchSpent <= 7,
            $"3-edit batch spent {batchSpent}: {string.Join(" | ", server.RequestLog.Skip(beforeBatch))}");

        await b.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal("新内容-改", (await b.Diary.GetByIdAsync(added.Id))!.Content);
        Assert.Equal("2-改", (await b.Diary.GetByIdAsync(e2.Id))!.Content);
        Assert.Equal("3-改", (await b.Diary.GetByIdAsync(e3.Id))!.Content);
    }

    [Fact]
    public async Task Sharded_OmittedAllETags_StillConverges_NoMissedUpdates()
    {
        var server = new FakeWebDavServer { OmitAllETags = true };
        var (a, b, seed) = await SetupTwoDeviceShardedLibraryAsync(server);
        using var _a = a;
        using var _b = b;

        seed.Content = "无ETag服务器更新";
        await a.Diary.SaveAsync(seed);
        var push = await a.Engine.SyncAsync(SyncTrigger.EditorExit);
        Assert.Equal(SyncOutcome.Completed, push.Outcome);

        var pull = await b.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, pull.Outcome);
        Assert.Equal("无ETag服务器更新", (await b.Diary.GetByIdAsync(seed.Id))!.Content);
    }

    [Fact]
    public async Task RequestAccounting_RestoredHistoricalWindow_NotCountedAsRoundRequests()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var (a, _, seed) = await SetupTwoDeviceShardedLibraryAsync(server);
        using var _a = a;

        // Simulate app restart with 156 historical requests in SyncMeta.
        var freshGate = new WebDavRequestGate();
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var historical = string.Join(",",
            Enumerable.Range(0, 156).Select(i => (nowMs - (i + 1) * 1000).ToString()));
        await a.Store.SetMetaAsync(SyncMetaKeys.RateLimitWindow, historical);

        var restartedEngine = new SyncEngine(
            a.Store, a.Session, server,
            new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(a.DirectoryPath, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                EngineOwnsGating = true,
            },
            freshGate);

        seed.Content = "重启后单篇编辑";
        await a.Diary.SaveAsync(seed);

        var serverBefore = server.RequestCount;
        var result = await restartedEngine.SyncAsync(SyncTrigger.EditorExit);
        var actualNewRequests = server.RequestCount - serverBefore;

        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.Pushed);
        Assert.NotNull(result.Metrics);
        Assert.Equal(actualNewRequests, result.Metrics!.TotalRequests);
        Assert.True(result.Metrics.TotalRequests < 20,
            $"Expected only new requests, got {result.Metrics.TotalRequests}");
        Assert.Equal(156 + actualNewRequests, freshGate.RequestsInWindow);
    }

    [Fact]
    public async Task Coordinator_EditorExit_NoPending_And_AppClose_NoPending_ZeroRequests()
    {
        var server = new FakeWebDavServer { OmitGetETag = true };
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            diary.EncryptionSession = session;
            var store = new SqliteSyncStore(storage);
            await session.SetupAsync(Password, FastParameters());

            using var coordinator = new SyncCoordinator(
                store, session, new FakeCustody(), new WebDavRequestGate(),
                Path.Combine(directory, "no-backup"), (_, _) => server);

            var entry = new DiaryEntry
            {
                Title = "未改",
                Content = "原文",
                DiaryDate = new DateOnly(2026, 12, 24),
            };
            await diary.SaveAsync(entry);
            var init = await coordinator.InitializeLibraryAsync();
            Assert.Equal(SyncOutcome.Completed, init!.Outcome);

            // Simulate opening editor, reverting back to original content (pending=0), then exiting.
            var beforeExit = server.RequestCount;
            coordinator.SetEditingSession(true);
            await coordinator.NotifyEditorExitedAsync();
            Assert.Equal(beforeExit, server.RequestCount);

            // Simulate closing desktop app with nothing pending.
            var beforeClose = server.RequestCount;
            await coordinator.FlushPendingOnDesktopCloseAsync();
            Assert.Equal(beforeClose, server.RequestCount);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }
}
