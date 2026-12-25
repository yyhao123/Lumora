using System.Text;
using System.Text.Json;
using Shiguang.Core.Sync;
using Xunit;

namespace Shiguang.Tests.ContentV4;

public sealed class ContentSnapshotV4Tests
{
    private const string LibId = "99999999-9999-4999-8999-999999999999";
    private const string DevA = "11111111-1111-4111-8111-111111111111";
    private const string DevB = "22222222-2222-4222-8222-222222222222";

    private static ContentSnapshotCandidate MakeCandidate(int index, int payloadSize = 256, string tag = "v1")
    {
        var type = index % 10 == 0 ? SyncObjectType.Template : SyncObjectType.Entry;
        var id = FakeV4EncryptionSession.DeterministicId(index);
        var hash = FakeV4EncryptionSession.DeterministicHash($"{tag}-{index}");
        var payload = FakeV4EncryptionSession.DeterministicPayload(payloadSize, (byte)(index & 0xFF));
        return new ContentSnapshotCandidate(type, id, hash, payload);
    }

    private static ContentSnapshotWinnerKey WinnerOf(ContentSnapshotCandidate c) =>
        new(c.ObjectType, c.ObjectId, c.SemanticHash);

    [Fact]
    public void BucketRouting_IsDeterministicAndRejectsDuplicateJsonKeys()
    {
        var id = FakeV4EncryptionSession.DeterministicId(1);
        var b1 = ContentSnapshotV4.ComputeBucket(SyncObjectType.Entry, id, 16);
        var b2 = ContentSnapshotV4.ComputeBucket(SyncObjectType.Entry, id, 16);
        Assert.Equal(b1, b2);
        Assert.InRange(b1, 0, 15);
        Assert.False(ContentSnapshotV4.IsValidBucketCount(3));
        Assert.False(ContentSnapshotV4.IsValidBucketCount(0));
        Assert.True(ContentSnapshotV4.IsValidBucketCount(4096));

        var duplicateJson = Encoding.UTF8.GetBytes("""{"format":"a","format":"b"}""");
        Assert.True(ContentSnapshotV4.HasDuplicateJsonKeys(duplicateJson));
        Assert.Null(ContentSnapshotV4.TryDeserializeHeadStrict(duplicateJson));
    }

    [Fact]
    public async Task CumulativeThreeBatches_RestartRecovery_And_NoReupload()
    {
        var dav = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-1");
        using var _ = cleanup;
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 4, ProbeMinPulls = 2 };
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);

        var allWinners = new HashSet<ContentSnapshotWinnerKey>();
        var batch1 = Enumerable.Range(1, 4).Select(i => MakeCandidate(i)).ToList();
        var batch2 = Enumerable.Range(5, 4).Select(i => MakeCandidate(i)).ToList();
        var batch3 = Enumerable.Range(9, 4).Select(i => MakeCandidate(i)).ToList();

        foreach (var b in new[] { batch1, batch2, batch3 })
        {
            foreach (var c in b) allWinners.Add(WinnerOf(c));
            var res = await store.PublishSnapshotAsync(b, allWinners);
            Assert.True(res.Published);
            Assert.Equal(1, res.NewPacksUploaded);
        }

        Assert.Equal(3, store.VerifiedOwnHead!.PackCount);
        Assert.Equal(12, store.CoveredItemCount);
        Assert.Equal(3, store.VerifiedOwnHead.HeadRevision);

        // Brand-new instance with zero in-memory state restores coverage from remote head.
        var restarted = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        Assert.Equal(0, restarted.CoveredItemCount);
        Assert.True(await restarted.ReconcileOwnHeadAsync());
        Assert.Equal(12, restarted.CoveredItemCount);
        Assert.All(batch1.Concat(batch2).Concat(batch3),
            c => Assert.True(restarted.IsCovered(c.ObjectType, c.ObjectId, c.SemanticHash)));

        // Permanently deleted item removed from authoritativeWinners is NOT resurrected.
        allWinners.Remove(WinnerOf(batch1[0]));
        var loadRes = await restarted.TryLoadObjectsAsync(allWinners.ToList());
        Assert.True(loadRes.Probed);
        Assert.Equal(11, loadRes.Hits.Count);
        Assert.DoesNotContain(WinnerOf(batch1[0]), loadRes.Hits.Keys);
        Assert.Equal(3, loadRes.PacksDownloaded);
    }

    [Fact]
    public async Task DefaultThresholds_16Probe_And_128Publish()
    {
        var dav = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-2");
        using var _ = cleanup;
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA);

        var items127 = Enumerable.Range(1, 127).Select(i => MakeCandidate(i)).ToList();
        var winners = items127.Select(WinnerOf).ToHashSet();

        // 127 < 128 -> must not publish.
        var r127 = await store.PublishSnapshotAsync(items127, winners);
        Assert.False(r127.Published);
        Assert.Equal(0, dav.PutCount);

        // 128 == 128 -> publishes.
        var item128 = MakeCandidate(128);
        items127.Add(item128);
        winners.Add(WinnerOf(item128));
        var r128 = await store.PublishSnapshotAsync(items127, winners);
        Assert.True(r128.Published);
        Assert.Equal(128, r128.Head!.CoveredCount);

        // 15 pulls < 16 -> skips probing completely.
        dav.ResetCounters();
        var load15 = await store.TryLoadObjectsAsync(items127.Take(15).Select(WinnerOf).ToList());
        Assert.False(load15.Probed);
        Assert.Equal(0, dav.ListCount);

        // 16 pulls >= 16 -> probes and hits all 16.
        var load16 = await store.TryLoadObjectsAsync(items127.Take(16).Select(WinnerOf).ToList());
        Assert.True(load16.Probed);
        Assert.Equal(16, load16.Hits.Count);
    }

    [Fact]
    public async Task F10_SinglePackCorruption_OnlyFallsBackAffectedEntries()
    {
        var dav = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-3");
        using var _ = cleanup;
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 4, ProbeMinPulls = 2 };
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);

        var b1 = Enumerable.Range(1, 4).Select(i => MakeCandidate(i)).ToList();
        var b2 = Enumerable.Range(5, 4).Select(i => MakeCandidate(i)).ToList();
        var winners = b1.Concat(b2).Select(WinnerOf).ToHashSet();

        await store.PublishSnapshotAsync(b1, winners);
        var pack1Built = ContentPackV4Format.BuildSnapshotPack(
            b1.Select(c => new ContentPackInput(c.ObjectType, c.ObjectId, c.SemanticHash, c.Payload)).ToList());
        await store.PublishSnapshotAsync(b2, winners);

        // Corrupt pack 1 bytes on fake server; pack 2 remains intact.
        var pack1Path = ContentPackV4Paths.SnapPackPath(pack1Built.PackSha256);
        dav.TransformReadBack = (path, bytes) =>
        {
            if (path == pack1Path)
            {
                var copy = (byte[])bytes.Clone();
                copy[^1] ^= 0xFF;
                return copy;
            }

            return bytes;
        };

        var result = await store.TryLoadObjectsAsync(winners.ToList());
        Assert.Equal(4, result.Hits.Count);
        Assert.Equal(4, result.FallbackItems);
        Assert.All(b2, c => Assert.True(result.Hits.ContainsKey(WinnerOf(c))));
    }

    [Fact]
    public async Task FaultInjection_WrongKey_429_Cancel_And_LostHeadResponse()
    {
        var dav = new FakeV4WebDavClient();
        var (sessionA, cleanupA) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-4");
        using var _a = cleanupA;
        var (sessionWrong, cleanupWrong) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-wrong");
        using var _w = cleanupWrong;
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 4, ProbeMinPulls = 2 };
        var store = new ContentSnapshotV4Store(dav, sessionA, LibId, DevA, policy: policy);
        var batch = Enumerable.Range(1, 4).Select(i => MakeCandidate(i)).ToList();
        var winners = batch.Select(WinnerOf).ToHashSet();

        await store.PublishSnapshotAsync(batch, winners);

        // Wrong encryption key rejects head cleanly.
        var wrongStore = new ContentSnapshotV4Store(dav, sessionWrong, LibId, DevA, policy: policy);
        Assert.False(await wrongStore.ReconcileOwnHeadAsync());

        // 429 MUST abort immediately without falling back to per-object storms.
        dav.OnBeforeGet = _ => new WebDavSyncException(WebDavErrorKind.TooManyRequests, "GET", 429);
        await Assert.ThrowsAsync<WebDavSyncException>(
            () => store.TryLoadObjectsAsync(winners.ToList()));
        dav.OnBeforeGet = null;

        // Cancellation propagates.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => store.TryLoadObjectsAsync(winners.ToList(), cancellationToken: cts.Token));

        // Lost PUT response on head reconciles when remote actually received the exact bytes.
        var davLost = new FakeV4WebDavClient
        {
            StoreBeforeThrowingOnPut = true,
            OnBeforePut = (path, _) =>
                path == ContentPackV4Paths.SnapHeadPath(DevA)
                    ? new WebDavSyncException(WebDavErrorKind.NetworkError, "PUT")
                    : null,
        };
        var lostStore = new ContentSnapshotV4Store(davLost, sessionA, LibId, DevA, policy: policy);
        var res = await lostStore.PublishSnapshotAsync(batch, winners);
        Assert.True(res.Published);
        Assert.Equal(4, lostStore.CoveredItemCount);
    }

    [Fact]
    public async Task MultiDevice_SnapshotDeduplication_DownloadsSharedPackOnce()
    {
        var dav = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-5");
        using var _ = cleanup;
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 4, ProbeMinPulls = 2 };
        var batch = Enumerable.Range(1, 4).Select(i => MakeCandidate(i)).ToList();
        var winners = batch.Select(WinnerOf).ToHashSet();

        var storeA = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);
        var storeB = new ContentSnapshotV4Store(dav, session, LibId, DevB, policy: policy);
        await storeA.PublishSnapshotAsync(batch, winners);
        await storeB.PublishSnapshotAsync(batch, winners); // Same content-addressed pack!

        dav.ResetCounters();
        var load = await storeA.TryLoadObjectsAsync(winners.ToList());
        Assert.Equal(4, load.Hits.Count);
        Assert.Equal(1, load.PacksDownloaded);
    }

    [Fact]
    public async Task F25_And_F26_Compaction_CrossRound_CrashRecovery_And_LargePacksZeroRewrite()
    {
        // Use a scaled ceiling (16 KiB) for the 100+64 matrix to stay lightweight in memory
        // while exercising 100% of the production compaction code.
        // Default 2 MiB ceiling is verified directly on ContentSnapshotPolicyV4.Default.
        Assert.Equal(2 * 1024 * 1024, ContentSnapshotPolicyV4.Default.SmallPackCeilingBytes);
        Assert.Equal(64, ContentSnapshotPolicyV4.Default.CompactionTriggerPacks);
        Assert.Equal(16, ContentSnapshotPolicyV4.Default.CompactionMaxInputPacksPerRound);

        var dav = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-pw-6");
        using var _ = cleanup;
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        const int smallCeiling = 16 * 1024;
        var policy = new ContentSnapshotPolicyV4
        {
            DeltaThreshold = 1,
            TargetPackBytes = 64 * 1024,
            SmallPackCeilingBytes = smallCeiling,
            CompactionTriggerPacks = 64,
            CompactionMaxInputPacksPerRound = 16,
        };
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        var winners = new HashSet<ContentSnapshotWinnerKey>();
        var largePackPaths = new HashSet<string>(StringComparer.Ordinal);

        // Publish 100 "large" packs (>= smallCeiling: 18 KiB payload).
        for (var i = 1; i <= 100; i++)
        {
            var c = MakeCandidate(i, payloadSize: 18 * 1024, tag: "large");
            winners.Add(WinnerOf(c));
            var r = await store.PublishSnapshotAsync([c], winners);
            Assert.True(r.Published);
            var built = ContentPackV4Format.BuildSnapshotPack(
                [new ContentPackInput(c.ObjectType, c.ObjectId, c.SemanticHash, c.Payload)]);
            largePackPaths.Add(ContentPackV4Paths.SnapPackPath(built.PackSha256));
        }

        // F-25: 100 large + 1 small -> MUST NOT trigger compaction.
        var small1 = MakeCandidate(201, payloadSize: 2 * 1024, tag: "small");
        winners.Add(WinnerOf(small1));
        await store.PublishSnapshotAsync([small1], winners);
        var noTrigger = await store.RunCompactionRoundAsync(winners);
        Assert.False(noTrigger.Executed);

        // Add 63 more small packs -> total 64 eligible small packs.
        for (var i = 202; i <= 264; i++)
        {
            var c = MakeCandidate(i, payloadSize: 2 * 1024, tag: "small");
            winners.Add(WinnerOf(c));
            await store.PublishSnapshotAsync([c], winners);
        }

        dav.ResetCounters();

        // F-26 Round 1: processes at most 16 input packs, freezes 64 source packs.
        var round1 = await store.RunCompactionRoundAsync(winners);
        Assert.True(round1.Executed);
        Assert.False(round1.TaskCompleted);
        Assert.Equal(16, round1.InputPacksProcessed);
        Assert.Equal(48, round1.RemainingSourcePacks);
        Assert.Equal(64, round1.State!.FrozenSourcePacks.Count);

        // Simulate crash/restart: serialize progress record and construct a brand-new instance!
        var serializedProgress = round1.State.ToUtf8Json();
        var deserializedProgress = ContentSnapshotCompactionStateV4.TryFromUtf8Json(serializedProgress);
        Assert.NotNull(deserializedProgress);

        var restartedStateStore = new InMemoryContentSnapshotV4StateStore();
        restartedStateStore.SaveCompaction(deserializedProgress!);
        var restarted = new ContentSnapshotV4Store(dav, session, LibId, DevA, restartedStateStore, policy);
        Assert.True(await restarted.ReconcileOwnHeadAsync());

        // Add a brand-new small pack mid-compaction: it must NOT enter the frozen task.
        var newMidTask = MakeCandidate(999, payloadSize: 2 * 1024, tag: "mid");
        winners.Add(WinnerOf(newMidTask));
        await restarted.PublishSnapshotAsync([newMidTask], winners);

        // Continue rounds 2, 3, 4 even though remaining drops below 64 (48 -> 32 -> 16 -> 0)!
        var rounds = 1;
        var last = round1;
        while (!last.TaskCompleted)
        {
            last = await restarted.RunCompactionRoundAsync(winners);
            Assert.True(last.Executed);
            Assert.InRange(last.InputPacksProcessed, 1, 16);
            rounds++;
        }

        Assert.Equal(4, rounds);
        Assert.Equal(0, last.RemainingSourcePacks);

        // Zero large packs were ever re-downloaded or rewritten during compaction!
        foreach (var lp in largePackPaths)
        {
            Assert.False(dav.GetCountsByPath.ContainsKey(lp), $"Large pack {lp} should not be read during compaction.");
            Assert.False(dav.PutCountsByPath.ContainsKey(lp), $"Large pack {lp} should not be rewritten during compaction.");
        }

        // All 165 items (100 large + 64 small + 1 mid) remain covered.
        Assert.Equal(165, restarted.CoveredItemCount);
    }
}
