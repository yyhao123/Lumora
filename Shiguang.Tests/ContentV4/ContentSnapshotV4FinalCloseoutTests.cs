using System.Collections.Concurrent;
using Shiguang.Core.Sync;
using Xunit;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// Final closeout regression tests for S4-B-final.md covering:
/// rollback protection, same-revision fork rejection, idempotent
/// same-rev/same-sha recovery, first-create race, final predecessor
/// re-check after chunk uploads, process-wide per-context serialization,
/// and lost-response reconciliation.
/// </summary>
public sealed class ContentSnapshotV4FinalCloseoutTests
{
    private const string LibId = "99999999-9999-4999-8999-999999999999";
    private const string DevA = "11111111-1111-4111-8111-111111111111";

    private static ContentSnapshotCandidate MakeCandidate(int index, int payloadSize = 128, string tag = "f")
    {
        var type = index % 10 == 0 ? SyncObjectType.Template : SyncObjectType.Entry;
        var id = FakeV4EncryptionSession.DeterministicId(index);
        var hash = FakeV4EncryptionSession.DeterministicHash($"{tag}-{index}");
        var payload = FakeV4EncryptionSession.DeterministicPayload(payloadSize, (byte)(index & 0xFF));
        return new ContentSnapshotCandidate(type, id, hash, payload);
    }

    private static ContentSnapshotWinnerKey WinnerOf(ContentSnapshotCandidate c) =>
        new(c.ObjectType, c.ObjectId, c.SemanticHash);

    /// <summary>
    /// Trusted local head revision 3 vs remote restored valid revision 2:
    /// reconcile, publish, and compact MUST all reject rollback and preserve
    /// revision 3 with zero head PUTs.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Final_RejectsRollbackFromRev3ToRev2()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-fin-rb");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };
        var headPath = ContentPackV4Paths.SnapHeadPath(DevA);

        var b1 = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var b2 = Enumerable.Range(3, 2).Select(i => MakeCandidate(i)).ToList();
        var b3 = Enumerable.Range(5, 2).Select(i => MakeCandidate(i)).ToList();
        var b4 = Enumerable.Range(7, 2).Select(i => MakeCandidate(i)).ToList();
        var winners = b1.Concat(b2).Concat(b3).Concat(b4).Select(WinnerOf).ToHashSet();

        var writer = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        await writer.PublishSnapshotAsync(b1, winners, winnersAreComplete: false);
        var r2 = await writer.PublishSnapshotAsync(b2, winners, winnersAreComplete: false);
        var rev2HeadBytes = dav.GetRawFile(headPath)!;
        var r3 = await writer.PublishSnapshotAsync(b3, winners, winnersAreComplete: false);
        var rev3Sha = r3.HeadSha256!;
        Assert.Equal(2, r2.Head!.HeadRevision);
        Assert.Equal(3, r3.Head!.HeadRevision);

        // Simulate remote rollback to valid revision 2.
        dav.SeedFile(headPath, rev2HeadBytes);
        dav.ResetCounters();

        var restarted = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        Assert.False(await restarted.ReconcileOwnHeadAsync());
        Assert.Equal(SnapshotHeadState.CorruptOrIncomplete, restarted.HeadState);
        var pub = await restarted.PublishSnapshotAsync(b4, winners, winnersAreComplete: false);
        Assert.False(pub.Published);
        var comp = await restarted.RunCompactionRoundAsync(winners);
        Assert.False(comp.Executed);

        // Zero head PUTs and trusted local coverage remains revision 3!
        Assert.False(dav.PutCountsByPath.ContainsKey(headPath));
        var saved = stateStore.LoadCoverage(LibId, DevA)!;
        Assert.Equal(3, saved.HeadRevision);
        Assert.Equal(rev3Sha, saved.HeadSha256);
    }

    /// <summary>
    /// Same headRevision (2) with different SHA-256 (forked branch):
    /// MUST reject fork, preserve original trusted coverage record, and allow
    /// normal recovery once remote returns to the trusted head.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Final_RejectsSameRevisionDifferentShaFork()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-fin-fk");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };
        var headPath = ContentPackV4Paths.SnapHeadPath(DevA);

        var b1 = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var b2a = Enumerable.Range(3, 2).Select(i => MakeCandidate(i, tag: "branchA")).ToList();
        var b2b = Enumerable.Range(3, 2).Select(i => MakeCandidate(i, tag: "branchB")).ToList();

        // Build branch A -> rev 2.
        var storeA = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        var winnersA = b1.Concat(b2a).Select(WinnerOf).ToHashSet();
        await storeA.PublishSnapshotAsync(b1, winnersA, winnersAreComplete: false);
        var rev1Bytes = dav.GetRawFile(headPath)!;
        var r2a = await storeA.PublishSnapshotAsync(b2a, winnersA, winnersAreComplete: false);
        var rev2aBytes = dav.GetRawFile(headPath)!;
        Assert.Equal(2, r2a.Head!.HeadRevision);

        // Build branch B from rev 1 in isolated server & state store -> different valid rev 2.
        var davB = new FakeV4WebDavClient();
        var stateB = new InMemoryContentSnapshotV4StateStore();
        var storeB = new ContentSnapshotV4Store(davB, session, LibId, DevA, stateB, policy);
        var winnersB = b1.Concat(b2b).Select(WinnerOf).ToHashSet();
        await storeB.PublishSnapshotAsync(b1, winnersB, winnersAreComplete: false);
        var r2b = await storeB.PublishSnapshotAsync(b2b, winnersB, winnersAreComplete: false);
        var rev2bBytes = davB.GetRawFile(headPath)!;
        Assert.Equal(2, r2b.Head!.HeadRevision);
        Assert.NotEqual(r2a.HeadSha256, r2b.HeadSha256);

        // Replace remote head with forked rev 2b.
        dav.SeedFile(headPath, rev2bBytes);
        dav.ResetCounters();

        var checker = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        Assert.False(await checker.ReconcileOwnHeadAsync());
        Assert.Equal(r2a.HeadSha256, stateStore.LoadCoverage(LibId, DevA)!.HeadSha256);
        Assert.False(dav.PutCountsByPath.ContainsKey(headPath));

        // Restore trusted rev 2a -> idempotent recovery succeeds!
        dav.SeedFile(headPath, rev2aBytes);
        Assert.True(await checker.ReconcileOwnHeadAsync());
        Assert.Equal(2, checker.VerifiedOwnHead!.HeadRevision);
        Assert.Equal(4, checker.CoveredItemCount);
    }

    /// <summary>
    /// Instance A confirms remote is empty (404). Instance B creates rev 1.
    /// Then A tries to publish -> MUST detect B's new head and refuse to overwrite!
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Final_FirstCreateRace_ADoesNotOverwriteB()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-fin-fc");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };
        var headPath = ContentPackV4Paths.SnapHeadPath(DevA);

        var bA = Enumerable.Range(1, 2).Select(i => MakeCandidate(i, tag: "A")).ToList();
        var bB = Enumerable.Range(3, 2).Select(i => MakeCandidate(i, tag: "B")).ToList();
        var winnersA = bA.Select(WinnerOf).ToHashSet();
        var winnersB = bB.Select(WinnerOf).ToHashSet();

        // A confirms empty (404) first.
        var storeA = new ContentSnapshotV4Store(dav, session, LibId, DevA, new InMemoryContentSnapshotV4StateStore(), policy);
        Assert.False(await storeA.ReconcileOwnHeadAsync());
        Assert.Equal(SnapshotHeadState.ConfirmedNotFound, storeA.HeadState);

        // B creates rev 1 externally (separate client wrapper simulating another process/device).
        var storeB = new ContentSnapshotV4Store(dav, session, LibId, DevA, new InMemoryContentSnapshotV4StateStore(), policy);
        var rB = await storeB.PublishSnapshotAsync(bB, winnersB, winnersAreComplete: false);
        Assert.True(rB.Published);
        var headBBytes = dav.GetRawFile(headPath)!;

        // A now tries to publish its first batch -> MUST detect B's head and refuse overwrite!
        await Assert.ThrowsAsync<ContentPackException>(
            () => storeA.PublishSnapshotAsync(bA, winnersA, winnersAreComplete: false));
        Assert.Equal(headBBytes, dav.GetRawFile(headPath));

        // After re-reconciling, A preserves both B and A!
        Assert.True(await storeA.ReconcileOwnHeadAsync());
        var rA2 = await storeA.PublishSnapshotAsync(bA, winnersA, winnersAreComplete: false);
        Assert.True(rA2.Published);
        Assert.Equal(2, rA2.Head!.HeadRevision);
        Assert.Equal(4, rA2.Head.CoveredCount);
    }

    /// <summary>
    /// External writer modifies remote head AFTER new index chunk upload completes
    /// but BEFORE head PUT -> final predecessor re-check MUST block the stale head PUT.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Final_HeadChangedDuringChunkUpload_AbortsStaleHeadPut()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-fin-mid");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };
        var headPath = ContentPackV4Paths.SnapHeadPath(DevA);

        var b1 = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var b2 = Enumerable.Range(3, 2).Select(i => MakeCandidate(i)).ToList();
        var winners = b1.Concat(b2).Select(WinnerOf).ToHashSet();

        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        var r1 = await store.PublishSnapshotAsync(b1, winners, winnersAreComplete: false);
        Assert.True(r1.Published);

        // Inject external head replacement RIGHT AFTER the new index chunk PUT succeeds.
        var injected = false;
        byte[] externalBytes = [0xDE, 0xAD, 0xBE, 0xEF];
        dav.ResetCounters();
        dav.OnBeforePut = (path, _) =>
        {
            if (!injected && path.Contains("/bootstrap/indexes/"))
            {
                injected = true;
                // Simulate external writer updating head.json right after chunk upload completes.
                dav.SeedFile(headPath, externalBytes);
            }

            return null;
        };

        await Assert.ThrowsAsync<ContentPackException>(
            () => store.PublishSnapshotAsync(b2, winners, winnersAreComplete: false));
        Assert.True(injected);
        // The stale head PUT must NOT have overwritten externalBytes!
        Assert.Equal(externalBytes, dav.GetRawFile(headPath));
        Assert.False(dav.PutCountsByPath.ContainsKey(headPath));
    }

    /// <summary>
    /// Two ContentSnapshotV4Store instances sharing the same (binding, library, device, key)
    /// MUST serialize maintenance operations in-process so neither silently overwrites the other.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Final_TwoInstancesSameContext_SerializeWithoutLostUpdates()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-fin-ser");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };

        var b1 = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var b2 = Enumerable.Range(3, 2).Select(i => MakeCandidate(i)).ToList();
        var allWinners = b1.Concat(b2).Select(WinnerOf).ToHashSet();

        var store1 = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        var store2 = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);

        var t1 = store1.PublishSnapshotAsync(b1, allWinners, winnersAreComplete: false);
        var t2 = store2.PublishSnapshotAsync(b2, allWinners, winnersAreComplete: false);
        var results = await Task.WhenAll(t1, t2);

        Assert.All(results, r => Assert.True(r.Published));

        var verifier = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        Assert.True(await verifier.ReconcileOwnHeadAsync());
        Assert.Equal(2, verifier.VerifiedOwnHead!.HeadRevision);
        Assert.Equal(4, verifier.CoveredItemCount);
    }

    /// <summary>
    /// Missing/empty context fields on persisted coverage records MUST NOT be
    /// accepted when the instance has a non-empty binding/key fingerprint.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Final_RejectsCoverageWithMissingContextFields()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-fin-ctx");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };

        // Save a record with empty BindingFingerprint and KeyFingerprint (foreign/legacy context).
        stateStore.SaveCoverage(new ContentSnapshotCoverageStateV4
        {
            BindingFingerprint = "",
            LibraryId = LibId,
            DeviceId = DevA,
            KeyFingerprint = "",
            SnapGeneration = 1,
            HeadRevision = 9,
            HeadSha256 = new string('c', 64),
            BucketCount = 1,
            CoveredCount = 10,
            PackCount = 1,
        });

        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        var items = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var res = await store.PublishSnapshotAsync(items, items.Select(WinnerOf).ToHashSet(), winnersAreComplete: false);
        // Foreign/empty-context history must not block a genuine new context's first publish.
        Assert.True(res.Published);
        Assert.Equal(1, res.Head!.HeadRevision);
    }
}
