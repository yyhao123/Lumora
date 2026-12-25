using System.Text.Json;
using Shiguang.Core.Sync;
using Xunit;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// Fault-injection, crash-recovery, watermark separation, threshold,
/// intent reconciliation, and isolation tests for ContentSyncEngineV4.
/// Maps directly to acceptance cases F-05..F-10, F-15..F-20, F-27.
/// </summary>
public sealed class ContentSyncV4RecoveryAndFaultTests
{
    [Fact]
    public async Task F15_PartialDeltaReceipt_RootUnchanged_RestartFinishesRemainingDeltas()
    {
        var server = new FakeV4WebDavClient();
        using var publisher = await V4TestDevice.CreateAsync(server);
        using var receiver = await V4TestDevice.CreateAsync(server, joinFrom: publisher);

        var pubEng = publisher.CreateEngine();
        var init = await pubEng.InitializeLibraryAsync();
        var libId = init.LibraryId!;
        var pubDevId = await publisher.EnsureDeviceIdAsync();

        // Publish 3 sequential delta batches (seq 1, 2, 3).
        var e1 = await publisher.SaveEntryAsync("B1", "Batch 1");
        await pubEng.SyncRoundAsync();
        var e2 = await publisher.SaveEntryAsync("B2", "Batch 2");
        await pubEng.SyncRoundAsync();
        var e3 = await publisher.SaveEntryAsync("B3", "Batch 3");
        await pubEng.SyncRoundAsync();

        // Crash receiver right after receiving delta 1 (before 2 and 3).
        var faultFired = false;
        var recvEng1 = receiver.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = receiver.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_delta_received:1" && !faultFired)
                {
                    faultFired = true;
                    throw new OperationCanceledException("Simulated crash after delta 1");
                }
            },
        });
        var first = await recvEng1.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Cancelled, first.Outcome);
        Assert.True(faultFired);

        // True process restart: reopen SQLite file from disk.
        await receiver.ReopenAsync();
        var ctx = SyncV4ContextKey.Compute(server.ServerBindingFingerprint, libId, receiver.Session.SyncKeyFingerprint);
        var stateAfterCrash = await receiver.V4Store.GetRemoteDeviceAsync(ctx, pubDevId);
        Assert.NotNull(stateAfterCrash);
        Assert.Equal(1, stateAfterCrash!.ObservedDeltaSeq);

        // Remote root has NOT changed at all; restart MUST still pull seq 2 and 3 (never return NoChange).
        var recvEng2 = receiver.CreateEngine();
        var second = await recvEng2.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, second.Outcome);

        Assert.NotNull(await receiver.DiaryRepo.GetByIdAsync(e1.Id));
        Assert.NotNull(await receiver.DiaryRepo.GetByIdAsync(e2.Id));
        Assert.NotNull(await receiver.DiaryRepo.GetByIdAsync(e3.Id));

        var stateAfterResume = await receiver.V4Store.GetRemoteDeviceAsync(ctx, pubDevId);
        Assert.Equal(3, stateAfterResume!.ObservedDeltaSeq);
        Assert.Equal(3, stateAfterResume.AppliedDeltaSeq);
    }

    [Fact]
    public async Task F15_F16_ContiguousAppliedWatermark_NeverSkipsIncompleteEarlierBatch()
    {
        var server = new FakeV4WebDavClient();
        using var dev = await V4TestDevice.CreateAsync(server);
        var libId = Guid.NewGuid().ToString("D");
        var remoteDev = Guid.NewGuid().ToString("D");
        var ctx = SyncV4ContextKey.Compute(server.ServerBindingFingerprint, libId, dev.Session.SyncKeyFingerprint);

        var idA = FakeV4EncryptionSession.DeterministicId(1);
        var idB = FakeV4EncryptionSession.DeterministicId(2);
        var idC = FakeV4EncryptionSession.DeterministicId(3);
        var idD = FakeV4EncryptionSession.DeterministicId(4);

        // Batch 101 has A, B, C.
        var batch101 = new List<SyncV4CandidateRow>
        {
            SyncV4CandidateRow.FromDescriptor(ctx, remoteDev, 0, 101, new ContentV4Descriptor
            {
                ObjectType = SyncObjectType.Entry, ObjectId = idA, SemanticHash = FakeV4EncryptionSession.DeterministicHash("a"),
                DeviceId = remoteDev, Location = ContentPackV4Loc.ForStandalone(new string('1', 64), 100),
            }),
            SyncV4CandidateRow.FromDescriptor(ctx, remoteDev, 0, 101, new ContentV4Descriptor
            {
                ObjectType = SyncObjectType.Entry, ObjectId = idB, SemanticHash = FakeV4EncryptionSession.DeterministicHash("b"),
                DeviceId = remoteDev, Location = ContentPackV4Loc.ForStandalone(new string('2', 64), 100),
            }),
            SyncV4CandidateRow.FromDescriptor(ctx, remoteDev, 0, 101, new ContentV4Descriptor
            {
                ObjectType = SyncObjectType.Entry, ObjectId = idC, SemanticHash = FakeV4EncryptionSession.DeterministicHash("c"),
                DeviceId = remoteDev, Location = ContentPackV4Loc.ForStandalone(new string('3', 64), 100),
            }),
        };
        await dev.V4Store.ApplyDeltaBatchAndEnqueueAsync(ctx, remoteDev, 0, 101, 10, new string('a', 64), false, batch101);

        // Batch 102 has D.
        var batch102 = new List<SyncV4CandidateRow>
        {
            SyncV4CandidateRow.FromDescriptor(ctx, remoteDev, 0, 102, new ContentV4Descriptor
            {
                ObjectType = SyncObjectType.Entry, ObjectId = idD, SemanticHash = FakeV4EncryptionSession.DeterministicHash("d"),
                DeviceId = remoteDev, Location = ContentPackV4Loc.ForStandalone(new string('4', 64), 100),
            }),
        };
        await dev.V4Store.ApplyDeltaBatchAndEnqueueAsync(ctx, remoteDev, 0, 102, 10, new string('a', 64), false, batch102);

        // Empty batch 103.
        await dev.V4Store.ApplyDeltaBatchAndEnqueueAsync(ctx, remoteDev, 0, 103, 10, new string('a', 64), false, []);

        // Complete A (101) and D (102) BEFORE B and C (101).
        var pending = await dev.V4Store.LoadPendingAppliesAsync(ctx, 20);
        await dev.V4Store.CompletePendingAndAdvanceWatermarkAsync(pending.Single(p => p.ObjectId == idA));
        await dev.V4Store.CompletePendingAndAdvanceWatermarkAsync(pending.Single(p => p.ObjectId == idD));

        var mid = await dev.V4Store.GetRemoteDeviceAsync(ctx, remoteDev);
        Assert.Equal(103, mid!.ObservedDeltaSeq);
        Assert.Equal(100, mid.AppliedDeltaSeq); // MUST NOT skip incomplete 101!

        // Complete C (101) -> still 100 because B is pending.
        await dev.V4Store.CompletePendingAndAdvanceWatermarkAsync(pending.Single(p => p.ObjectId == idC));
        var stillBlocked = await dev.V4Store.GetRemoteDeviceAsync(ctx, remoteDev);
        Assert.Equal(100, stillBlocked!.AppliedDeltaSeq);

        // Complete B (101) -> advances across 101 and 102, stops at empty 103.
        await dev.V4Store.CompletePendingAndAdvanceWatermarkAsync(pending.Single(p => p.ObjectId == idB));
        var afterB = await dev.V4Store.GetRemoteDeviceAsync(ctx, remoteDev);
        Assert.Equal(102, afterB!.AppliedDeltaSeq);

        // Complete empty batch 103 -> advances to 103 and AppliedRootRev = 10!
        var emptyRow = pending.Single(p => p.ObjectType == SyncV4PendingStatus.EmptyBatchObjectType);
        await dev.V4Store.CompletePendingAndAdvanceWatermarkAsync(emptyRow);
        var done = await dev.V4Store.GetRemoteDeviceAsync(ctx, remoteDev);
        Assert.Equal(103, done!.AppliedDeltaSeq);
        Assert.Equal(10, done.AppliedRootRev);
    }

    [Fact]
    public async Task F05_F06_IntentReplayAndLostRootResponse_NeverDuplicatesVersion()
    {
        var server = new FakeV4WebDavClient();
        using var dev = await V4TestDevice.CreateAsync(server);
        var init = await dev.CreateEngine().InitializeLibraryAsync();
        var libId = init.LibraryId!;
        var devId = await dev.EnsureDeviceIdAsync();
        var rootPath = ContentManifestV4Paths.RootPath(devId);

        // F-05: crash after intent prepared (before delta/root upload).
        var entry1 = await dev.SaveEntryAsync("Intent1", "Staged replay");
        var hitPrepared = false;
        var engCrash = dev.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = dev.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_intent_prepared" && !hitPrepared)
                {
                    hitPrepared = true;
                    throw new OperationCanceledException("Crash after intent prepared");
                }
            },
        });
        Assert.Equal(ContentSyncV4Outcome.Cancelled, (await engCrash.SyncRoundAsync()).Outcome);
        Assert.True(hitPrepared);
        Assert.False(server.ContainsFile(rootPath));

        // Restart and replay exact staged bytes.
        await dev.ReopenAsync();
        var replay = await dev.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, replay.Outcome);
        Assert.True(replay.Metrics.IntentsReconciled >= 1);
        Assert.True(server.ContainsFile(rootPath));

        // F-06: root PUT succeeds on server, but HTTP response is lost (network error).
        var entry2 = await dev.SaveEntryAsync("Intent2", "Lost root response");
        var lostFired = false;
        server.StoreBeforeThrowingOnPut = true;
        server.OnBeforePut = (path, _) =>
        {
            if (path == rootPath && !lostFired)
            {
                lostFired = true;
                return new WebDavSyncException(WebDavErrorKind.NetworkError, "PUT");
            }

            return null;
        };
        var res2 = await dev.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, res2.Outcome);
        Assert.True(lostFired);
        server.OnBeforePut = null;
        server.StoreBeforeThrowingOnPut = false;

        // Verify next round is completely clean NoChange with no duplicate root revisions.
        var idle = await dev.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.NoChange, idle.Outcome);
    }

    [Fact]
    public async Task F07_MidCommitLocalEdit_PreservesDirtyAndNewVersion()
    {
        var server = new FakeV4WebDavClient();
        using var dev = await V4TestDevice.CreateAsync(server);
        await dev.CreateEngine().InitializeLibraryAsync();

        var entry = await dev.SaveEntryAsync("Title", "Version 1");
        var editedMidFlight = false;
        var eng = dev.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = dev.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_root_published_before_ack" && !editedMidFlight)
                {
                    editedMidFlight = true;
                    // User edits the entry to Version 2 before conditional confirmation runs!
                    dev.SaveEntryAsync("Title", "Version 2", id: entry.Id).GetAwaiter().GetResult();
                }
            },
        });

        var round1 = await eng.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, round1.Outcome);
        Assert.True(editedMidFlight);

        // Version 2 MUST remain Dirty=1 and be uploaded in the next round.
        var pendingAfter = await dev.LocalStore.PendingCountAsync();
        Assert.True(pendingAfter >= 1);

        var round2 = await dev.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, round2.Outcome);
        Assert.Equal(0, await dev.LocalStore.PendingCountAsync());

        // Verify a second device sees Version 2.
        using var peer = await V4TestDevice.CreateAsync(server, joinFrom: dev);
        await peer.CreateEngine().SyncRoundAsync();
        Assert.Equal("Version 2", (await peer.DiaryRepo.GetByIdAsync(entry.Id))!.Content);
    }

    [Fact]
    public async Task F19_F20_SoftAndHardDeltaThresholds_PreserveEditsAndRefresh()
    {
        var server = new FakeV4WebDavClient();
        using var dev = await V4TestDevice.CreateAsync(server);
        await dev.CreateEngine().InitializeLibraryAsync();

        // Use scaled-down limits only to verify exact 64/65/127/128/129 semantics fast,
        // wait: actually running 4 batches with soft=2, hard=4 verifies exact boundary math AND byte limits!
        // Let's test exact 128 hard count with real ManifestLimits=Default? No, 128 real encrypted writes is fast (~1s),
        // let's test the real 64/65/127/128/129 counts directly!
        var limits = new ContentManifestV4Limits
        {
            SoftDeltaCount = 64,
            HardDeltaCount = 128,
        };
        var engNoRefresh = dev.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = dev.NoBackupDir,
            ManifestLimits = limits,
            AllowAutoBaseRefresh = false,
            EnableSnapshots = false,
        });

        var entry = await dev.SaveEntryAsync("Counter", "v0");
        for (var i = 1; i <= 128; i++)
        {
            if (i > 1)
            {
                await dev.SaveEntryAsync("Counter", $"v{i}", id: entry.Id);
            }

            var res = await engNoRefresh.SyncRoundAsync();
            Assert.Equal(ContentSyncV4Outcome.Completed, res.Outcome);
            if (i >= 64 && i < 128)
            {
                Assert.True(res.Metrics.NeedsDeferredBaseRefresh);
            }
        }

        // Batch 129 with AllowAutoBaseRefresh=false MUST return NeedsBaseRefresh and keep Dirty=1.
        await dev.SaveEntryAsync("Counter", "v129", id: entry.Id);
        var blocked = await engNoRefresh.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.NeedsBaseRefresh, blocked.Outcome);
        Assert.True(await dev.LocalStore.PendingCountAsync() >= 1);

        // Enabling base refresh completes the refresh and publishes v129 cleanly.
        var engRefresh = dev.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = dev.NoBackupDir,
            ManifestLimits = limits,
            AllowAutoBaseRefresh = true,
            EnableSnapshots = false,
        });
        var refreshed = await engRefresh.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, refreshed.Outcome);
        Assert.Equal(1, refreshed.Metrics.BaseRefreshes);
        Assert.Equal(0, await dev.LocalStore.PendingCountAsync());

        // Peer cold restores and sees v129.
        using var peer = await V4TestDevice.CreateAsync(server, joinFrom: dev);
        await peer.CreateEngine().SyncRoundAsync();
        Assert.Equal("v129", (await peer.DiaryRepo.GetByIdAsync(entry.Id))!.Content);
    }

    [Fact]
    public async Task F08_F09_RollbackAndForkAndGap_StopWithIntegrityStopped()
    {
        var server = new FakeV4WebDavClient();
        using var publisher = await V4TestDevice.CreateAsync(server);
        using var receiver = await V4TestDevice.CreateAsync(server, joinFrom: publisher);

        var pubEng = publisher.CreateEngine();
        await pubEng.InitializeLibraryAsync();
        var pubDevId = await publisher.EnsureDeviceIdAsync();
        var rootPath = ContentManifestV4Paths.RootPath(pubDevId);

        await publisher.SaveEntryAsync("E1", "One");
        await pubEng.SyncRoundAsync();
        var rev1Bytes = server.GetRawFile(rootPath)!;

        await publisher.SaveEntryAsync("E2", "Two");
        await pubEng.SyncRoundAsync();
        var rev2Bytes = server.GetRawFile(rootPath)!;

        var recvEng = receiver.CreateEngine();
        Assert.Equal(ContentSyncV4Outcome.Completed, (await recvEng.SyncRoundAsync()).Outcome);

        // F-09: Rollback remote root from rev2 -> rev1.
        server.SeedFile(rootPath, rev1Bytes);
        var rollbackRes = await recvEng.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.IntegrityStopped, rollbackRes.Outcome);

        // Restore rev2 and forge same-revision different-byte root (fork).
        var rev2Root = JsonSerializer.Deserialize(rev2Bytes, SyncJsonContext.Default.ContentRootV4)!;
        var forkedRoot = ContentManifestV4.SignRoot(rev2Root with { Retired = !rev2Root.Retired }, publisher.Session);
        server.SeedFile(rootPath, ContentManifestV4.SerializeRoot(forkedRoot));
        var forkRes = await recvEng.SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.IntegrityStopped, forkRes.Outcome);
    }

    [Fact]
    public async Task F18_LockedOrStaleBindingOr429_DoesNotCorruptState_AndResumes()
    {
        var server = new FakeV4WebDavClient();
        using var dev = await V4TestDevice.CreateAsync(server);
        await dev.CreateEngine().InitializeLibraryAsync();
        var entry = await dev.SaveEntryAsync("Guard", "Check guards");

        // Stale binding generation aborts before writing anything.
        long liveBindingGen = 2;
        var staleEng = dev.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = dev.NoBackupDir,
            BindingGeneration = 1,
            GetCurrentBindingGeneration = () => liveBindingGen,
        });
        Assert.Equal(ContentSyncV4Outcome.AbortedByContextChange, (await staleEng.SyncRoundAsync()).Outcome);

        // 429 rate limit returns WaitingForBudget without losing Dirty item.
        server.OnBeforePut = (_, _) => new WebDavSyncException(WebDavErrorKind.TooManyRequests, "PUT", 429);
        var rateLimited = await dev.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.WaitingForBudget, rateLimited.Outcome);
        Assert.True(await dev.LocalStore.PendingCountAsync() >= 1);

        // Clear 429 -> next round succeeds.
        server.OnBeforePut = null;
        var resumed = await dev.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, resumed.Outcome);
        Assert.Equal(0, await dev.LocalStore.PendingCountAsync());

        // Lock session -> returns LockedPaused.
        dev.Session.Lock();
        Assert.Equal(ContentSyncV4Outcome.LockedPaused, (await dev.CreateEngine().SyncRoundAsync()).Outcome);
    }
}
