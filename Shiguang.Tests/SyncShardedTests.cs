using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Sharded-tier transport (plan §四/S4; 坚果云真机定档
/// 2026-12-15: If-Match not executed, GET without ETag).
/// Two device ids against one fake server that ignores
/// conditional writes: single-writer shards, merged-read
/// adjudication, join four-way, tombstone propagation and
/// conflict resolution must all work without a central
/// manifest ever existing.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncShardedTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required StorageOptions Storage { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }
        public required SyncEngine Engine { get; init; }

        public async Task<DiaryEntry> WriteEntryAsync(string title, string content)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                DiaryDate = new DateOnly(2026, 12, 15),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public async Task<SyncResult> SyncAsync() =>
            await Engine.SyncAsync(SyncTrigger.Manual);

        public async Task<string> DeviceIdAsync() =>
            (await Store.GetMetaAsync(SyncMetaKeys.DeviceId))!;

        public void Dispose()
        {
            try
            {
                System.IO.Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    private static FakeWebDavServer NutstoreLikeServer() => new()
    {
        // 坚果云 device-proven behaviour: conditional writes
        // ignored, GET answers without an ETag header.
        IgnoreIfMatch = true,
        IgnoreIfNoneMatch = true,
        OmitGetETag = true,
    };

    private static async Task<Device> CreateDeviceAsync(
        FakeWebDavServer server, Device? copyKeyFrom = null, string? password = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var device = new Device
        {
            DirectoryPath = directory,
            Storage = storage,
            Diary = diary,
            Session = session,
            Store = store,
            Engine = new SyncEngine(store, session, server, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
            }),
        };

        if (copyKeyFrom is null)
        {
            await session.SetupAsync(password ?? Password, FastParameters());
        }
        else
        {
            var meta = await copyKeyFrom.Diary.GetMetaAsync();
            await diary.SaveMetaAsync(meta!);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        }

        return device;
    }

    private static async Task<(Device A, Device B)> CreateShardedPairAsync(
        FakeWebDavServer server)
    {
        var a = await CreateDeviceAsync(server);
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        var b = await CreateDeviceAsync(server, copyKeyFrom: a);
        var assessment = await b.Engine.AssessJoinAsync();
        Assert.Equal(SyncJoinCase.SameKeyMerge, assessment.Case);
        Assert.Equal(SyncMode.Sharded, assessment.Mode);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"merge: {merge.Outcome} {merge.Detail}");
        return (a, b);
    }

    private static SyncManifest ReadShard(FakeWebDavServer server, string deviceId)
    {
        var raw = server.ReadRaw(SyncLayout.ShardPath(deviceId));
        Assert.NotNull(raw);
        return SyncManifestCodec.Deserialize(raw!);
    }

    [Fact]
    public async Task Initialize_UploadsOwnShardOnly_NoCentralManifest_SecondDevicePulls()
    {
        var server = NutstoreLikeServer();
        using var a = await CreateDeviceAsync(server);
        await a.WriteEntryAsync("第一篇", "<p>正文一</p>");
        await a.WriteEntryAsync("第二篇", "<p>正文二</p>");

        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.Equal(SyncOutcome.Completed, init.Outcome);
        Assert.False(server.Exists(SyncLayout.ManifestPath));
        var aId = await a.DeviceIdAsync();
        var shard = ReadShard(server, aId);
        Assert.Equal(SyncMode.Sharded, shard.Mode);
        Assert.Equal(aId, shard.ShardDeviceId);
        Assert.Equal(2, shard.Descriptors.Count(
            d => d.ObjectType == SyncObjectType.Entry));
        Assert.All(shard.Descriptors, d => Assert.Equal(aId, d.DeviceId));

        using var b = await CreateDeviceAsync(server, copyKeyFrom: a);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"merge: {merge.Outcome} {merge.Detail}");
        var pulled = await b.Diary.ListAsync();
        Assert.Equal(2, pulled.Count);
        Assert.Contains(pulled, e => e.Content == "<p>正文一</p>");

        // Joining created B's own shard (S4) and did not touch A's.
        var bId = await b.DeviceIdAsync();
        Assert.NotEqual(aId, bId);
        Assert.True(server.Exists(SyncLayout.ShardPath(bId)));
        Assert.Equal(shard.ManifestRevision, ReadShard(server, aId).ManifestRevision);
    }

    [Fact]
    public async Task ConcurrentEdits_ConvergeWithConflict_LoserRetained_ResolutionPropagates()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("原题", "<p>原文</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());

        var aEntry = (await a.Diary.ListAsync())[0];
        aEntry.Content = "<p>A 版</p>";
        await a.Diary.SaveAsync(aEntry);
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 版</p>";
        await b.Diary.SaveAsync(bEntry);

        // Both write their own shard; neither overwrites the other.
        await a.SyncAsync();
        var bResult = await b.SyncAsync();
        await a.SyncAsync();
        await b.SyncAsync();

        var aFinal = (await a.Diary.ListAsync())[0].Content;
        var bFinal = (await b.Diary.ListAsync())[0].Content;
        Assert.Equal(aFinal, bFinal);
        Assert.True(aFinal is "<p>A 版</p>" or "<p>B 版</p>");

        var aConflicts = await a.Store.LoadConflictsAsync();
        var bConflicts = await b.Store.LoadConflictsAsync();
        Assert.Single(aConflicts);
        Assert.Single(bConflicts);
        var conflict = aConflicts[0];
        Assert.True(server.Exists(
            SyncLayout.EntryVersionPath(entry.Id, conflict.LoserHash)),
            "loser version file retained");

        // Each shard still carries only its author's descriptors.
        var aId = await a.DeviceIdAsync();
        var bId = await b.DeviceIdAsync();
        Assert.All(ReadShard(server, aId).Descriptors,
            d => Assert.Equal(aId, d.DeviceId));
        Assert.All(ReadShard(server, bId).Descriptors,
            d => Assert.Equal(bId, d.DeviceId));

        // Resolution on A propagates; B stops re-reporting.
        var resolved = await a.Engine.ResolveConflictAsync(
            conflict, SyncConflictResolution.KeepCurrent);
        Assert.Equal(SyncOutcome.Completed, resolved.Outcome);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Empty(await a.Store.LoadConflictsAsync());
        Assert.Empty(await b.Store.LoadConflictsAsync());
        Assert.Equal(aFinal, (await b.Diary.ListAsync())[0].Content);
        _ = bResult;
    }

    [Fact]
    public async Task Tombstone_Propagates_NeverResurrects_GcKeepsConflictLoser()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("彻底删", "<p>gone</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());

        await a.Diary.DeleteAsync(entry.Id);
        await a.Diary.DeletePermanentlyAsync(entry.Id);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Empty(await b.Diary.ListDeletedAsync());

        // Grace rounds GC the version file; never resurrects.
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Empty(await a.Diary.ListAsync());
        Assert.Empty(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task EmptyBookJoin_Sharded_PullsLibrary()
    {
        var server = NutstoreLikeServer();
        using var a = await CreateDeviceAsync(server);
        await a.WriteEntryAsync("库中篇", "<p>内容</p>");
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.Equal(SyncOutcome.Completed, init.Outcome);

        using var b = await CreateDeviceAsync(
            server, password: "a different empty book password");
        var assessment = await b.Engine.AssessJoinAsync();
        Assert.Equal(SyncJoinCase.EmptyBookJoin, assessment.Case);
        Assert.Equal(1, assessment.RemoteEntryCount);

        var wrong = await b.Engine.JoinEmptyBookAsync("wrong password entirely");
        Assert.Equal(SyncOutcome.WrongLibraryPassword, wrong.Outcome);
        Assert.Empty(await b.Diary.ListAsync());

        var joined = await b.Engine.JoinEmptyBookAsync(Password);
        Assert.True(joined.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"join: {joined.Outcome} {joined.Detail}");
        var pulled = Assert.Single(await b.Diary.ListAsync());
        Assert.Equal("<p>内容</p>", pulled.Content);
        Assert.True(server.Exists(SyncLayout.ShardPath(await b.DeviceIdAsync())));
    }

    [Fact]
    public async Task AncestorChain_SequentialEdits_NoFalseConflictForThirdDevice()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("原题", "<p>v1</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        // B edits twice with syncs between; A's shard still
        // publishes v1, B's only the latest. v1 is an ancestor,
        // not a conflict loser — for B and for a fresh third
        // device alike (M1 review).
        for (var version = 2; version <= 4; version++)
        {
            var entry = (await b.Diary.ListAsync())[0];
            entry.Content = $"<p>v{version}</p>";
            await b.Diary.SaveAsync(entry);
            var result = await b.SyncAsync();
            Assert.Equal(0, result.Conflicts);
        }

        Assert.Empty(await b.Store.LoadConflictsAsync());

        using var c = await CreateDeviceAsync(server, copyKeyFrom: a);
        var merge = await c.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"merge: {merge.Outcome} {merge.Detail}");
        Assert.Equal("<p>v4</p>", (await c.Diary.ListAsync())[0].Content);
        Assert.Empty(await c.Store.LoadConflictsAsync());
    }

    [Fact]
    public async Task MissingKnownShard_RoundDeferred_NothingOverwritten()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        var aId = await a.DeviceIdAsync();
        var shardBefore = server.ReadRaw(SyncLayout.ShardPath(aId))!;

        // Stale PROPFIND omits A's known shard: B must defer,
        // not adjudicate over the partial view.
        server.HiddenFromListing.Add(SyncLayout.ShardPath(aId));
        var deferred = await b.SyncAsync();
        Assert.Equal(SyncOutcome.Deferred, deferred.Outcome);
        Assert.Single(await b.Diary.ListAsync());

        // Omitting B's own shard must not let B rewrite it from
        // revision 1 over the existing file.
        var bId = await b.DeviceIdAsync();
        var bShardBefore = server.ReadRaw(SyncLayout.ShardPath(bId))!;
        server.HiddenFromListing.Clear();
        server.HiddenFromListing.Add(SyncLayout.ShardPath(bId));
        await b.WriteEntryAsync("B 新篇", "<p>b</p>");
        var deferredOwn = await b.SyncAsync();
        Assert.Equal(SyncOutcome.Deferred, deferredOwn.Outcome);
        Assert.Equal(bShardBefore, server.ReadRaw(SyncLayout.ShardPath(bId)));

        server.HiddenFromListing.Clear();
        var recovered = await b.SyncAsync();
        Assert.True(recovered.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"recovered: {recovered.Outcome} {recovered.Detail}");
        Assert.Equal(shardBefore, server.ReadRaw(SyncLayout.ShardPath(aId)));
        await a.SyncAsync();
        Assert.Equal(2, (await a.Diary.ListAsync()).Count);
    }

    [Fact]
    public async Task NonAuthoredShardContent_IgnoredOnMerge()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("原题", "<p>原文</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        // Hand-craft a rogue shard republishing A's descriptor
        // under a fake owner plus a tombstone authored by A:
        // both are non-authored copies and must be ignored.
        var aId = await a.DeviceIdAsync();
        var aShard = ReadShard(server, aId);
        var rogue = aShard with
        {
            ShardDeviceId = "rogue-device",
            ManifestRevision = 1,
            PrevManifestHash = null,
            Tombstones =
            [
                new SyncTombstoneRecord
                {
                    ObjectType = SyncObjectType.Entry,
                    ObjectId = entry.Id.ToString("D").ToLowerInvariant(),
                    LastHash = aShard.Descriptors
                        .Single(d => d.ObjectType == SyncObjectType.Entry).SemanticHash,
                    DeletedHlc = long.MaxValue / 2,
                    DeviceId = aId,
                },
            ],
        };
        // Seal with the real sync key via a manifest write from
        // B is not possible (single-writer); instead verify the
        // merge-level filter directly through the transport
        // with an unsigned rogue shard — HMAC is the engine's
        // gate, authored filtering is the transport's.
        server.SeedFile(
            SyncLayout.ShardPath("rogue-device"),
            SyncManifestCodec.Serialize(rogue));
        var transport = new ShardedManifestTransport(server);
        var shardSet = await transport.ReadAllAsync(await b.DeviceIdAsync());
        Assert.NotNull(shardSet.Merged);
        Assert.Empty(shardSet.Merged!.Tombstones);
        Assert.Single(shardSet.Merged.Descriptors,
            d => d.ObjectType == SyncObjectType.Entry);
        Assert.Empty(shardSet.LoserCandidates);
    }

    [Fact]
    public async Task MalformedShard_IntegrityStopped_LocalUntouched()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());

        server.SeedFile(
            SyncLayout.ShardPath("stray"), "{not json"u8.ToArray());
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task ShardRollback_ReplayedOldShardStopsSync()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        var aId = await a.DeviceIdAsync();
        var oldShardBytes = server.ReadRaw(SyncLayout.ShardPath(aId))!;

        await a.WriteEntryAsync("二篇", "<p>2</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);

        // Replay the older shard revision: B's per-shard
        // watermark must refuse the rollback.
        server.Corrupt(SyncLayout.ShardPath(aId), oldShardBytes);
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);
    }
}
