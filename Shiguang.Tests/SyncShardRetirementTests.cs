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
/// Diary shard retirement (2026-12-22; physical deletion
/// deferred in the sync-reliability fix): adopt the retiring
/// shard's winners/tombstones under the current device,
/// verify the merged view is unchanged without it, publish a
/// retired record — and leave the shard and its bootstrap
/// snapshot in place, still read normally, because DELETE is
/// unconditional and would race the old device's next
/// upload. Covers equivalence (winner / tombstone /
/// keyMaterial), the known-shard gate with and without a
/// retired record, own-shard and corrupt-shard refusal,
/// repeatable adoption verification with no delete attempted,
/// revival writing past the record, a shard already
/// physically deleted by other means, and GC staying pinned
/// while the retained shard still references a loser file.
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
    public async Task Retire_AdoptsWinnersTombstoneKeyMaterial_DefersPhysicalDeletion()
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

        // A's bootstrap snapshot directory: a device directory
        // a reviving A rewrites — never recursively deleted.
        server.SeedCollection(SyncLayout.BootstrapDirectory);
        server.SeedCollection(SyncLayout.BootstrapDeviceDirectory(aId));
        server.SeedFile(SyncLayout.BootstrapHeadPath(aId), "{}"u8.ToArray());
        server.SeedFile(
            SyncLayout.BootstrapPackPath(aId, "pack-abc.bin"), [1, 2, 3]);

        var before = await MergedViewAsync(server, bId);
        var result = await b.Engine.RetireDiaryShardAsync(aId);

        Assert.True(result.Retired, result.Detail);
        Assert.Equal(RetirementState.Adopted, result.State);
        Assert.True(result.PhysicalDeletionDeferred);
        Assert.True(result.AdoptedDescriptors >= 2,
            $"adopted {result.AdoptedDescriptors}");
        Assert.Equal(1, result.AdoptedTombstones);
        // Physical deletion deferred: shard and bootstrap
        // snapshot stay, and keep being read normally.
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.True(server.Exists(SyncLayout.BootstrapHeadPath(aId)));
        Assert.True(server.Exists(
            SyncLayout.BootstrapPackPath(aId, "pack-abc.bin")));
        Assert.True(server.Exists(SyncLayout.BootstrapDeviceDirectory(aId)));

        // Merged view after adoption equals the view before:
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

        // A fresh device joining after adoption loses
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
        Assert.Equal(RetirementState.Adopted, result.State);
        Assert.Equal(0, result.AdoptedTombstones);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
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
    public async Task RetiredRecord_ShardRetained_PeerKeepsReading_RevivalWritesPastRecord()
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
        Assert.Equal(RetirementState.Adopted, result.State);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));

        // Logical retirement does not shrink the read scope:
        // C keeps reading A's retained shard, keeps it in the
        // known set, and carries the retired record forward.
        var cRound = await c.SyncAsync();
        Assert.True(cRound.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"c: {cRound.Outcome} {cRound.Detail}");
        Assert.Single(await c.Diary.ListAsync());
        var libraryId = await c.Store.GetMetaAsync(SyncMetaKeys.LibraryId);
        var known = await c.Store.GetMetaAsync(
            SyncMetaKeys.KnownShards(libraryId!));
        Assert.Contains(aId, known ?? "");
        Assert.Contains(RetiredShards.Parse(ReadShard(server, cId)),
            e => e.DeviceId == aId);

        // A revives: its shard was never deleted, so it simply
        // writes its next revision past the recorded
        // retirement; peers accept it (no rollback rejection)
        // and new content flows again.
        var revive = await a.SyncAsync();
        Assert.True(revive.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"revive: {revive.Outcome} {revive.Detail}");
        Assert.True(
            ReadShard(server, aId).ManifestRevision >= retiredRevision);
        await a.WriteEntryAsync("复活篇", "<p>back</p>");
        await a.SyncAsync();
        var bRound = await b.SyncAsync();
        Assert.True(bRound.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"b: {bRound.Outcome} {bRound.Detail}");
        Assert.Contains(await b.Diary.ListAsync(),
            e => e.Content == "<p>back</p>");
        _ = bId;

        // And the revived shard's new state can be adopted
        // again (repeatable adoption), still without deleting it.
        var second = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(second.Retired, second.Detail);
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.False(second.AlreadyAdopted);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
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
    public async Task Retire_RepeatAdoptionVerification_Idempotent_NoDeleteAttempted()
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

        // Any DELETE of A's shard or bootstrap directory fails
        // the attempt: retirement must not even try, because an
        // unconditional delete would race A's next upload.
        var guarded = new FailOnceDeleteClient(server,
            path => path == SyncLayout.ShardPath(aId)
                    || path.StartsWith(
                        SyncLayout.BootstrapDeviceDirectory(aId),
                        StringComparison.Ordinal));
        using var b = await CreateDeviceAsync(guarded, copyKeyFrom: a);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        var bId = await b.DeviceIdAsync();

        var first = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(first.Retired, first.Detail);
        Assert.Equal(RetirementState.Adopted, first.State);
        Assert.True(first.PhysicalDeletionDeferred);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.True(server.Exists(SyncLayout.BootstrapHeadPath(aId)));
        Assert.Contains(ReadShard(server, bId).Descriptors,
            d => d.DeviceId == bId
                 && d.ObjectType == SyncObjectType.Entry);
        var adoptedSeqAfterFirst = ReadShard(server, bId).Descriptors
            .Where(d => d.DeviceId == bId)
            .Select(d => d.PublishSeq).ToList();

        // Repeat verification: record matches, view without the
        // shard is still equivalent, nothing is republished.
        var second = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(second.Retired, second.Detail);
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.True(second.AlreadyAdopted);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Equal(adoptedSeqAfterFirst,
            ReadShard(server, bId).Descriptors
                .Where(d => d.DeviceId == bId)
                .Select(d => d.PublishSeq).ToList());

        var round = await b.SyncAsync();
        Assert.True(round.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task Retire_TargetAlreadyPhysicallyDeleted_RecordPrunes_RevivalWorks()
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

        using var b = await CreateDeviceAsync(server, copyKeyFrom: a);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);

        var adopted = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(adopted.Retired, adopted.Detail);
        Assert.Equal(RetirementState.Adopted, adopted.State);

        // The file then disappears by other means (an older
        // version's delete, manual removal): the published
        // retired record is still read, so B prunes via the
        // gate and syncs instead of deferring, and a repeat
        // retirement reports the physical deletion as such —
        // without recursively deleting the bootstrap directory.
        await server.DeleteAsync(SyncLayout.ShardPath(aId));
        var again = await b.Engine.RetireDiaryShardAsync(aId);
        Assert.True(again.Retired, again.Detail);
        Assert.Equal(RetirementState.PhysicallyDeleted, again.State);
        Assert.True(server.Exists(SyncLayout.BootstrapHeadPath(aId)));

        var round = await b.SyncAsync();
        Assert.True(round.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"round: {round.Outcome} {round.Detail}");
        Assert.Single(await b.Diary.ListAsync());

        // A revives after a real deletion: it continues its
        // revision chain from the retired record and new
        // content flows again.
        await a.WriteEntryAsync("复活篇", "<p>back</p>");
        var revive = await a.SyncAsync();
        Assert.True(revive.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"revive: {revive.Outcome} {revive.Detail}");
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        var bRound = await b.SyncAsync();
        Assert.True(bRound.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"b: {bRound.Outcome} {bRound.Detail}");
        Assert.Contains(await b.Diary.ListAsync(),
            e => e.Content == "<p>back</p>");
    }

    [Fact]
    public async Task Retire_RetainedShardKeepsGcReference_LoserKept()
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
        Assert.Equal(RetirementState.Adopted, result.State);

        // Physical deletion is deferred, so the retained shard
        // still references the loser version: reference-checked
        // GC must keep it. (Historical-version cleanup itself
        // is unchanged; it collects only once no shard
        // references the file.)
        await b.SyncAsync();
        Assert.True(server.Exists(loserPath),
            "loser file kept while retained shard references it");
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
