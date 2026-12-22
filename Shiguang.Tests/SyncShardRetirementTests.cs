using Shiguang.Core;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Diary shard retirement (2026-12-22): adopt the retiring
/// shard's winners/tombstones under the current device,
/// verify the merged view is unchanged without it, publish a
/// retired record peers prune by, then delete the shard and
/// its bootstrap snapshot. Covers equivalence (winner /
/// tombstone / keyMaterial), the known-shard gate with and
/// without a retired record, own-shard and corrupt-shard
/// refusal, interruption retry on both sides of the delete,
/// revival continuing the revision chain, and GC unpinning.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncShardRetirementTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required SqliteDiaryCategoryRepository Categories { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }
        public required SyncEngine Engine { get; init; }

        public async Task<DiaryEntry> WriteEntryAsync(string title, string content)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                DiaryDate = new DateOnly(2026, 12, 22),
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

    /// <summary>Fails the first DELETE matching a predicate (interruption simulation).</summary>
    private sealed class FailOnceDeleteClient(
        IWebDavClient inner, Func<string, bool> shouldFail) : IWebDavClient
    {
        private bool _failed;

        public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

        public Task<WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.GetAsync(path, cancellationToken);

        public Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content,
            WebDavWriteCondition condition, string? contentType = null,
            CancellationToken cancellationToken = default) =>
            inner.PutAsync(path, content, condition, contentType, cancellationToken);

        public Task DeleteAsync(
            string path, CancellationToken cancellationToken = default)
        {
            if (!_failed && shouldFail(path))
            {
                _failed = true;
                throw new WebDavSyncException(WebDavErrorKind.ServerError, "DELETE", 500);
            }

            return inner.DeleteAsync(path, cancellationToken);
        }

        public Task CreateCollectionAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.CreateCollectionAsync(path, cancellationToken);

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.ListAsync(path, cancellationToken);

        public Task<WebDavHeadResult> HeadAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.HeadAsync(path, cancellationToken);
    }

    private static FakeWebDavServer NutstoreLikeServer() => new()
    {
        IgnoreIfMatch = true,
        IgnoreIfNoneMatch = true,
        OmitGetETag = true,
    };

    private sealed class OffsetTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UtcNow + offset;
    }

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient client, Device? copyKeyFrom = null,
        TimeProvider? timeProvider = null)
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
            Diary = diary,
            Categories = new SqliteDiaryCategoryRepository(storage),
            Session = session,
            Store = store,
            Engine = new SyncEngine(store, session, client, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                TimeProvider = timeProvider ?? TimeProvider.System,
            }),
        };

        if (copyKeyFrom is null)
        {
            await session.SetupAsync(Password, FastParameters());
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
        FakeWebDavServer server, IWebDavClient? bClient = null)
    {
        var a = await CreateDeviceAsync(server);
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        var b = await CreateDeviceAsync(bClient ?? server, copyKeyFrom: a);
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

    private static async Task<SyncManifest> MergedViewAsync(
        FakeWebDavServer server, string ownDeviceId)
    {
        var set = await new ShardedManifestTransport(server)
            .ReadAllAsync(ownDeviceId);
        Assert.NotNull(set.Merged);
        return set.Merged!;
    }

    [Fact]
    public async Task Retire_AdoptsWinnersTombstoneKeyMaterial_DeletesShardAndBootstrap()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();
        var bId = await b.DeviceIdAsync();

        var kept = await a.WriteEntryAsync("保留篇", "<p>A 的当前版</p>");
        var edited = await a.WriteEntryAsync("共编篇", "<p>初版</p>");
        var doomed = await a.WriteEntryAsync("删除篇", "<p>gone</p>");
        await a.Categories.CreateAsync("工作");
        await a.SyncAsync();
        await b.SyncAsync();

        // B's edit wins one entry; A permanently deletes
        // another (tombstone authored by A).
        var bEntry = (await b.Diary.ListAsync())
            .Single(e => e.Id == edited.Id);
        bEntry.Content = "<p>B 版</p>";
        await b.Diary.SaveAsync(bEntry);
        await b.SyncAsync();
        await a.Diary.DeleteAsync(doomed.Id);
        await a.Diary.DeletePermanentlyAsync(doomed.Id);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);

        // A's bootstrap snapshot directory goes with the shard.
        server.SeedCollection(SyncLayout.BootstrapDirectory);
        server.SeedCollection(SyncLayout.BootstrapDeviceDirectory(aId));
        server.SeedFile(SyncLayout.BootstrapHeadPath(aId), "{}"u8.ToArray());
        server.SeedFile(
            SyncLayout.BootstrapPackPath(aId, "pack-abc.bin"), [1, 2, 3]);

        var before = await MergedViewAsync(server, bId);
        var result = await b.Engine.RetireDiaryShardAsync(aId);

        Assert.True(result.Retired, result.Detail);
        Assert.True(result.AdoptedDescriptors >= 2,
            $"adopted {result.AdoptedDescriptors}");
        Assert.Equal(1, result.AdoptedTombstones);
        Assert.False(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.False(server.Exists(SyncLayout.BootstrapHeadPath(aId)));
        Assert.False(server.Exists(
            SyncLayout.BootstrapPackPath(aId, "pack-abc.bin")));
        Assert.False(server.Exists(SyncLayout.BootstrapDeviceDirectory(aId)));

        // Merged view after deletion equals the view before:
        // winner hashes, tombstones, horizon, key material.
        var after = await MergedViewAsync(server, bId);
        Assert.Equal(
            before.Descriptors
                .Select(d => (d.ObjectType, d.ObjectId, d.SemanticHash))
                .OrderBy(d => d.ObjectType).ThenBy(d => d.ObjectId),
            after.Descriptors
                .Select(d => (d.ObjectType, d.ObjectId, d.SemanticHash))
                .OrderBy(d => d.ObjectType).ThenBy(d => d.ObjectId));
        Assert.Equal(
            before.Tombstones
                .Select(t => (t.ObjectType, t.ObjectId, t.LastHash, t.DeletedHlc)),
            after.Tombstones
                .Select(t => (t.ObjectType, t.ObjectId, t.LastHash, t.DeletedHlc)));
        Assert.Equal(before.TombstoneHorizon, after.TombstoneHorizon);
        Assert.Equal(
            SyncMergeCore.MaterialHash(before.KeyMaterial!),
            SyncMergeCore.MaterialHash(after.KeyMaterial!));

        // Adoption lives in B's shard under B's authorship,
        // small-object payload included, retired record sealed.
        var bShard = ReadShard(server, bId);
        var adoptedEntry = bShard.Descriptors.Single(d =>
            d.ObjectType == SyncObjectType.Entry
            && d.ObjectId == kept.Id.ToString("D").ToLowerInvariant());
        Assert.Equal(bId, adoptedEntry.DeviceId);
        var adoptedCategory = bShard.Descriptors.Single(d =>
            d.ObjectType == SyncObjectType.Category);
        Assert.Equal(bId, adoptedCategory.DeviceId);
        Assert.NotNull(adoptedCategory.Payload);
        Assert.Contains(bShard.Tombstones, t =>
            t.ObjectId == doomed.Id.ToString("D").ToLowerInvariant()
            && t.DeviceId == bId);
        Assert.Contains(RetiredShards.Parse(bShard), e => e.DeviceId == aId);

        // A fresh device joining after retirement loses
        // nothing: both live entries and the category arrive,
        // the tombstoned entry stays deleted.
        using var c = await CreateDeviceAsync(server, copyKeyFrom: a);
        var merge = await c.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"merge: {merge.Outcome} {merge.Detail}");
        var pulled = await c.Diary.ListAsync();
        Assert.Equal(2, pulled.Count);
        Assert.Contains(pulled, e => e.Content == "<p>A 的当前版</p>");
        Assert.Contains(pulled, e => e.Content == "<p>B 版</p>");
        Assert.Contains(await c.Categories.ListAsync(), cat => cat.Name == "工作");

        // The retiring device keeps syncing normally.
        var again = await b.SyncAsync();
        Assert.True(again.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"again: {again.Outcome} {again.Detail}");
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);
    }

    [Fact]
    public async Task Retire_ExpiredTombstoneFoldedIntoHorizon_StillEquivalent()
    {
        var server = NutstoreLikeServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        var aId = await a.DeviceIdAsync();

        var kept = await a.WriteEntryAsync("保留篇", "<p>keep</p>");
        var doomed = await a.WriteEntryAsync("删除篇", "<p>gone</p>");
        await a.SyncAsync();

        // B's clock runs 100 days ahead: A's tombstone is past
        // the 90-day retention when B sees it, so B's round
        // folds it into the horizon instead of carrying it.
        using var b = await CreateDeviceAsync(
            server, copyKeyFrom: a,
            timeProvider: new OffsetTimeProvider(TimeSpan.FromDays(100)));
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"merge: {merge.Outcome} {merge.Detail}");
        await a.Diary.DeleteAsync(doomed.Id);
        await a.Diary.DeletePermanentlyAsync(doomed.Id);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());

        // The expired tombstone copy stranded in A's shard
        // must not block retirement: the horizon already
        // carries its information.
        var result = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(result.Retired, result.Detail);
        Assert.Equal(0, result.AdoptedTombstones);
        Assert.False(server.Exists(SyncLayout.ShardPath(aId)));
        var entries = await b.Diary.ListAsync();
        Assert.Single(entries);
        Assert.Equal(kept.Id, entries[0].Id);
    }

    [Fact]
    public async Task MissingShardWithoutRetiredRecord_RoundStillDeferred()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        var aId = await a.DeviceIdAsync();

        // Shard file deleted behind the protocol's back, no
        // retired record anywhere: the known-shard gate must
        // still defer rather than adjudicate over the gap.
        await server.DeleteAsync(SyncLayout.ShardPath(aId));
        var deferred = await b.SyncAsync();
        Assert.Equal(SyncOutcome.Deferred, deferred.Outcome);
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task RetiredRecord_PeerPrunesKnownSet_RevivalContinuesChain()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();
        var bId = await b.DeviceIdAsync();

        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        using var c = await CreateDeviceAsync(server, copyKeyFrom: a);
        var cMerge = await c.Engine.MergeSameKeyAsync();
        Assert.True(cMerge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        var cId = await c.DeviceIdAsync();
        var retiredRevision = ReadShard(server, aId).ManifestRevision;

        var result = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(result.Retired, result.Detail);
        Assert.False(server.Exists(SyncLayout.ShardPath(aId)));

        // C knew A's shard; the retired record lets it prune
        // and sync instead of deferring forever, and C carries
        // the record forward in its own shard.
        var cRound = await c.SyncAsync();
        Assert.True(cRound.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"c: {cRound.Outcome} {cRound.Detail}");
        Assert.Single(await c.Diary.ListAsync());
        var libraryId = await c.Store.GetMetaAsync(SyncMetaKeys.LibraryId);
        var known = await c.Store.GetMetaAsync(
            SyncMetaKeys.KnownShards(libraryId!));
        Assert.DoesNotContain(aId, known ?? "");
        Assert.Contains(RetiredShards.Parse(ReadShard(server, cId)),
            e => e.DeviceId == aId);

        // A revives: its shard is recreated continuing the
        // retired revision chain, peers accept it (no rollback
        // rejection), and new content flows again.
        var revive = await a.SyncAsync();
        Assert.True(revive.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"revive: {revive.Outcome} {revive.Detail}");
        Assert.Equal(retiredRevision + 1,
            ReadShard(server, aId).ManifestRevision);
        await a.WriteEntryAsync("复活篇", "<p>back</p>");
        await a.SyncAsync();
        var bRound = await b.SyncAsync();
        Assert.True(bRound.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"b: {bRound.Outcome} {bRound.Detail}");
        Assert.Contains(await b.Diary.ListAsync(),
            e => e.Content == "<p>back</p>");
        _ = bId;

        // And the revived shard can be retired again.
        var second = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(second.Retired, second.Detail);
        Assert.False(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Equal(2, (await b.Diary.ListAsync()).Count);
    }

    [Fact]
    public async Task RetireOwnShard_Refused()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var bId = await b.DeviceIdAsync();

        var result = await b.Engine.RetireDiaryShardAsync(bId);
        Assert.False(result.Retired);
        Assert.True(server.Exists(SyncLayout.ShardPath(bId)));
    }

    [Fact]
    public async Task CorruptShard_RefusesRetirement_NothingDeleted()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        var aId = await a.DeviceIdAsync();

        // Tamper with the shard bytes: HMAC no longer verifies.
        var raw = server.ReadRaw(SyncLayout.ShardPath(aId))!;
        var tampered = raw.ToArray();
        tampered[tampered.Length / 2] ^= 0x01;
        server.Corrupt(SyncLayout.ShardPath(aId), tampered);

        var result = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.False(result.Retired);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task InterruptBeforeDelete_RetryCompletes_IdempotentAdoption()
    {
        var server = NutstoreLikeServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        var aId = await a.DeviceIdAsync();
        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();

        var flaky = new FailOnceDeleteClient(server,
            path => path == SyncLayout.ShardPath(aId));
        using var b = await CreateDeviceAsync(flaky, copyKeyFrom: a);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        var bId = await b.DeviceIdAsync();

        // First attempt dies at the DELETE: adoption is already
        // published, the shard still exists, nothing is lost.
        var first = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.False(first.Retired);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Contains(ReadShard(server, bId).Descriptors,
            d => d.DeviceId == bId
                 && d.ObjectType == SyncObjectType.Entry);

        var retry = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(retry.Retired, retry.Detail);
        Assert.False(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Single(await b.Diary.ListAsync());
        var round = await b.SyncAsync();
        Assert.True(round.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task InterruptAfterDelete_RetryCleansUp()
    {
        var server = NutstoreLikeServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        var aId = await a.DeviceIdAsync();
        await a.WriteEntryAsync("一篇", "<p>1</p>");
        await a.SyncAsync();
        server.SeedCollection(SyncLayout.BootstrapDirectory);
        server.SeedCollection(SyncLayout.BootstrapDeviceDirectory(aId));
        server.SeedFile(SyncLayout.BootstrapHeadPath(aId), "{}"u8.ToArray());

        var flaky = new FailOnceDeleteClient(server,
            path => path.StartsWith(
                SyncLayout.BootstrapDeviceDirectory(aId), StringComparison.Ordinal));
        using var b = await CreateDeviceAsync(flaky, copyKeyFrom: a);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);

        // Shard deleted, bootstrap cleanup interrupted: the
        // retired record is already published, so B syncs
        // normally and a retry finishes the cleanup.
        var first = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.False(first.Retired);
        Assert.False(server.Exists(SyncLayout.ShardPath(aId)));
        var round = await b.SyncAsync();
        Assert.True(round.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"round: {round.Outcome} {round.Detail}");

        var retry = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(retry.Retired, retry.Detail);
        Assert.False(server.Exists(SyncLayout.BootstrapHeadPath(aId)));
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task Retire_UnpinsGcLoserFile()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();

        var entry = await a.WriteEntryAsync("原题", "<p>原文</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        var aEntry = (await a.Diary.ListAsync())[0];
        aEntry.Content = "<p>A 版</p>";
        await a.Diary.SaveAsync(aEntry);
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 版</p>";
        await b.Diary.SaveAsync(bEntry);
        await a.SyncAsync();
        var loserHash = ReadShard(server, aId).Descriptors
            .Single(d => d.ObjectId
                         == entry.Id.ToString("D").ToLowerInvariant())
            .SemanticHash;
        var loserPath = SyncLayout.EntryVersionPath(entry.Id, loserHash);

        // B wins by publish order, but A's shard still
        // references the loser version file: GC stays pinned.
        await b.SyncAsync();
        await b.SyncAsync();
        Assert.True(server.Exists(loserPath),
            "loser file pinned by the old shard");

        var result = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(result.Retired, result.Detail);

        // With the pinning shard gone, the next round's GC
        // collects the loser file.
        await b.SyncAsync();
        Assert.False(server.Exists(loserPath),
            "loser file collected after retirement");
        Assert.Equal("<p>B 版</p>", (await b.Diary.ListAsync())[0].Content);
    }

    [Fact]
    public async Task Inventory_DiaryRowRetirableNotDeletable_CurrentNeither()
    {
        var server = NutstoreLikeServer();
        var (a, b) = await CreateShardedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();
        var bId = await b.DeviceIdAsync();

        var devices = await SyncDeviceInventory.ListAsync(
            server, bId, null, null);
        var oldRow = devices.Single(d =>
            d.Line == SyncDeviceLine.Diary && d.DeviceId == aId);
        Assert.False(oldRow.CanDelete);
        Assert.True(oldRow.CanRetire);
        var ownRow = devices.Single(d =>
            d.Line == SyncDeviceLine.Diary && d.DeviceId == bId);
        Assert.False(ownRow.CanDelete);
        Assert.False(ownRow.CanRetire);

        // Plain deletion of a diary shard stays refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncDeviceInventory.DeleteAsync(
                server, SyncDeviceLine.Diary, aId, bId));
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
    }
}
