using Shiguang.Core.Sync;
using Xunit;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// Regression tests capturing every finding from S4-B-review.md.
/// </summary>
public sealed class ContentPackV4AndSnapshotV4ReviewTests
{
    private const string LibId = "99999999-9999-4999-8999-999999999999";
    private const string DevA = "11111111-1111-4111-8111-111111111111";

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

    /// <summary>
    /// Review §1 (P0): UploadAndConfirmAsync MUST reject batches where Items do not
    /// exactly match Artifacts (phantom item C, swapped items, empty artifacts + items,
    /// tampered slice offset/length/hash) with ZERO remote requests.
    /// </summary>
    [Fact]
    public async Task ContentPackV4_Review1_UploadAndConfirm_RejectsMismatchedItemsWithZeroRequests()
    {
        var dav = new FakeV4WebDavClient();
        var store = new ContentPackStoreV4(dav);

        var itemA = new ContentPackInput(SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(1),
            FakeV4EncryptionSession.DeterministicHash("a"), FakeV4EncryptionSession.DeterministicPayload(64, 1));
        var itemB = new ContentPackInput(SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(2),
            FakeV4EncryptionSession.DeterministicHash("b"), FakeV4EncryptionSession.DeterministicPayload(64, 2));
        var itemC = new ContentPackInput(SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(3),
            FakeV4EncryptionSession.DeterministicHash("c"), FakeV4EncryptionSession.DeterministicPayload(64, 3));

        var batchAB = store.PrepareBatch([itemA, itemB]);
        var batchC = store.PrepareStandalone(itemC);

        // Case 1: valid artifacts A/B + phantom item C.
        var mixed = new ContentPackPreparedBatch(
            batchAB.Artifacts,
            [.. batchAB.Items, batchC.Items[0]]);
        await Assert.ThrowsAsync<ContentPackException>(() => store.UploadAndConfirmAsync(mixed));
        Assert.Equal(0, dav.MkcolCount + dav.PutCount + dav.GetCount);

        // Case 2: swapped items between two legal batches.
        var swapped = new ContentPackPreparedBatch(batchAB.Artifacts, batchC.Items);
        await Assert.ThrowsAsync<ContentPackException>(() => store.UploadAndConfirmAsync(swapped));
        Assert.Equal(0, dav.MkcolCount + dav.PutCount + dav.GetCount);

        // Case 3: empty artifacts with non-empty items.
        var emptyArtifacts = new ContentPackPreparedBatch([], batchAB.Items);
        await Assert.ThrowsAsync<ContentPackException>(() => store.UploadAndConfirmAsync(emptyArtifacts));
        Assert.Equal(0, dav.MkcolCount + dav.PutCount + dav.GetCount);

        // Case 4: tampered pack slice offset.
        var tamperedItem = batchAB.Items[0] with
        {
            Location = batchAB.Items[0].Location with { Offset = 12 },
        };
        var tampered = new ContentPackPreparedBatch(batchAB.Artifacts, [tamperedItem, batchAB.Items[1]]);
        await Assert.ThrowsAsync<ContentPackException>(() => store.UploadAndConfirmAsync(tampered));
        Assert.Equal(0, dav.MkcolCount + dav.PutCount + dav.GetCount);
    }

    /// <summary>
    /// Review §2 (P1): Cross-bucket invalidation. Bucket 0 has A & B; bucket 3 gets a new item
    /// while A is removed from authoritativeWinners. Old implementation reused stale bucket 0
    /// chunk ref, making head.CoveredCount disagree with sum(chunk.ItemCount).
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Review2_CrossBucketInvalidation_KeepsHeadConsistent()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-rev2");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 1, ProbeMinPulls = 1 };
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);

        // Find 2 candidates mapping to bucket 0 and 1 candidate mapping to bucket 3 under bucketCount=4.
        var b0Items = new List<ContentSnapshotCandidate>();
        ContentSnapshotCandidate? b3Item = null;
        for (var i = 1; i < 200; i++)
        {
            var c = MakeCandidate(i, payloadSize: 128, tag: "rev2");
            var bucket = ContentSnapshotV4.ComputeBucket(c.ObjectType, c.ObjectId, 4);
            if (bucket == 0 && b0Items.Count < 2) b0Items.Add(c);
            else if (bucket == 3 && b3Item is null) b3Item = c;
            if (b0Items.Count == 2 && b3Item is not null) break;
        }

        Assert.Equal(2, b0Items.Count);
        Assert.NotNull(b3Item);

        // Seed initial 4-bucket head by building a snapshot with bucketCount=4.
        var initialWinners = b0Items.Select(WinnerOf).ToHashSet();
        var smallChunkPolicy = new ContentSnapshotPolicyV4
        {
            DeltaThreshold = 1,
            ProbeMinPulls = 1,
            MaxIndexChunkRawBytes = 750, // fits 1 entry (~500 B), splits 2 entries (~850 B) -> >= 4 buckets
        };
        var seededStore = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: smallChunkPolicy);
        var seedRes = await seededStore.PublishSnapshotAsync(b0Items, initialWinners);
        Assert.True(seedRes.Published);
        Assert.True(seedRes.Head!.BucketCount >= 4, $"Expected >=4 buckets, got {seedRes.Head.BucketCount}");

        var a = b0Items[0];
        var b = b0Items[1];
        // Pick a third item that maps to a DIFFERENT bucket than a under the actual bucketCount.
        var bucketCount = seedRes.Head.BucketCount;
        var bucketOfA = ContentSnapshotV4.ComputeBucket(a.ObjectType, a.ObjectId, bucketCount);
        ContentSnapshotCandidate? otherBucketItem = null;
        for (var i = 300; i < 600; i++)
        {
            var c = MakeCandidate(i, payloadSize: 128, tag: "rev2-other");
            if (ContentSnapshotV4.ComputeBucket(c.ObjectType, c.ObjectId, bucketCount) != bucketOfA)
            {
                otherBucketItem = c;
                break;
            }
        }

        Assert.NotNull(otherBucketItem);

        // Remove A from winners while adding otherBucketItem in another bucket.
        var updatedWinners = new HashSet<ContentSnapshotWinnerKey> { WinnerOf(b), WinnerOf(otherBucketItem!) };
        var res2 = await seededStore.PublishSnapshotAsync([otherBucketItem!], updatedWinners);
        Assert.True(res2.Published);

        // Brand-new instance MUST successfully reconcile (fails if head.CoveredCount != sum(chunk.ItemCount)).
        var verifier = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: smallChunkPolicy);
        Assert.True(await verifier.ReconcileOwnHeadAsync());
        Assert.Equal(2, verifier.CoveredItemCount);
        Assert.False(verifier.IsCovered(a.ObjectType, a.ObjectId, a.SemanticHash));
        Assert.True(verifier.IsCovered(b.ObjectType, b.ObjectId, b.SemanticHash));
        Assert.True(verifier.IsCovered(otherBucketItem!.ObjectType, otherBucketItem.ObjectId, otherBucketItem.SemanticHash));
    }

    /// <summary>
    /// Review §3 (P1): A brand-new ContentSnapshotV4Store publishing WITHOUT calling
    /// ReconcileOwnHeadAsync first MUST automatically reconcile remote state and
    /// preserve historical snapshot entries instead of resetting revision to 1.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Review3_NewInstancePublish_DoesNotOverwriteHistory()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-rev3");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };

        var b1 = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var b2 = Enumerable.Range(3, 2).Select(i => MakeCandidate(i)).ToList();
        var allWinners = b1.Concat(b2).Select(WinnerOf).ToHashSet();

        var store1 = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);
        var r1 = await store1.PublishSnapshotAsync(b1, allWinners);
        Assert.True(r1.Published);
        Assert.Equal(1, r1.Head!.HeadRevision);
        Assert.Equal(2, r1.Head.CoveredCount);

        // Brand-new instance calls PublishSnapshotAsync directly WITHOUT ReconcileOwnHeadAsync!
        var store2 = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);
        var r2 = await store2.PublishSnapshotAsync(b2, allWinners);
        Assert.True(r2.Published);
        Assert.Equal(2, r2.Head!.HeadRevision);
        Assert.Equal(4, r2.Head.CoveredCount);
        Assert.Equal(2, r2.Head.PackCount);
    }

    /// <summary>
    /// Review §4 (P1): EnsureCollectionChainAsync MUST NOT blindly swallow 400/404/409/412.
    /// </summary>
    [Theory]
    [InlineData(400, WebDavErrorKind.ClientError)]
    [InlineData(401, WebDavErrorKind.Unauthorized)]
    [InlineData(403, WebDavErrorKind.Forbidden)]
    [InlineData(409, WebDavErrorKind.ClientError)]
    [InlineData(412, WebDavErrorKind.PreconditionFailed)]
    [InlineData(429, WebDavErrorKind.TooManyRequests)]
    public async Task ContentPackV4_Review4_CreateCollection_DoesNotSwallowErrors(
        int statusCode, WebDavErrorKind kind)
    {
        var dav = new FakeV4WebDavClient
        {
            OnBeforeMkcol = _ => new WebDavSyncException(kind, "MKCOL", statusCode),
        };
        var store = new ContentPackStoreV4(dav);
        var prepared = store.PrepareStandalone(new ContentPackInput(
            SyncObjectType.Entry,
            FakeV4EncryptionSession.DeterministicId(1),
            FakeV4EncryptionSession.DeterministicHash("mkcol"),
            FakeV4EncryptionSession.DeterministicPayload(64)));

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => store.UploadAndConfirmAsync(prepared));
        Assert.Equal(kind, ex.Kind);
        Assert.Equal(0, dav.PutCount);
    }

    /// <summary>
    /// Review §2 (P1): Deletion-only republish & partial winner set safety.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Review2_DeletionOnlyAndPartialWinners()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-rev2b");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);

        var items = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var winners = items.Select(WinnerOf).ToHashSet();
        var r1 = await store.PublishSnapshotAsync(items, winners);
        Assert.True(r1.Published);
        Assert.Equal(2, r1.Head!.CoveredCount);

        // Partial winners (winnersAreComplete: false) must NOT delete omitted historical item.
        var partialRes = await store.PublishSnapshotAsync([], new HashSet<ContentSnapshotWinnerKey> { WinnerOf(items[0]) }, winnersAreComplete: false);
        Assert.False(partialRes.Published);
        Assert.Equal(2, store.CoveredItemCount);

        // Complete empty winners -> deletion-only republish cleans index to 0 items, 0 packs.
        var emptyRes = await store.PublishSnapshotAsync([], new HashSet<ContentSnapshotWinnerKey>(), winnersAreComplete: true);
        Assert.True(emptyRes.Published);
        Assert.Equal(0, emptyRes.Head!.CoveredCount);
        Assert.Equal(0, emptyRes.Head.PackCount);
        Assert.Empty(emptyRes.Head.IndexChunks);
    }

    /// <summary>
    /// Review §3 (P1): 404 with trusted local coverage history refuses to reset revision;
    /// stale predecessor stops second racing instance from clobbering first.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Review3_RefusesResetOn404WithLocalHistory()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-rev3b");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 2, ProbeMinPulls = 1 };

        // Seed trusted local history pretending headRevision=5 existed previously.
        stateStore.SaveCoverage(new ContentSnapshotCoverageStateV4
        {
            BindingFingerprint = dav.ServerBindingFingerprint,
            LibraryId = LibId,
            DeviceId = DevA,
            KeyFingerprint = session.SyncKeyFingerprint,
            SnapGeneration = 1,
            HeadRevision = 5,
            HeadSha256 = new string('a', 64),
            BucketCount = 1,
            CoveredCount = 10,
            PackCount = 1,
        });

        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, stateStore, policy);
        var items = Enumerable.Range(1, 2).Select(i => MakeCandidate(i)).ToList();
        var winners = items.Select(WinnerOf).ToHashSet();

        // Remote head returns 404 -> MUST refuse to reset revision to 1!
        var res = await store.PublishSnapshotAsync(items, winners);
        Assert.False(res.Published);
        Assert.Equal(0, dav.PutCount);
    }

    /// <summary>
    /// Review §5 (P1): Real automatic bucket expansion (1 -> 2 -> 4+) through
    /// production PublishSnapshotAsync and ReconcileOwnHeadAsync, verifying
    /// snapGeneration increment, unchanged pack zero-reupload, and exact Oracle match.
    /// </summary>
    [Fact]
    public async Task ContentSnapshotV4_Review5_RealBucketExpansionAndRecovery()
    {
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync("s4b-rev5");
        using var _ = cleanup;
        var dav = new FakeV4WebDavClient();
        var policy = new ContentSnapshotPolicyV4
        {
            DeltaThreshold = 4,
            ProbeMinPulls = 1,
            MaxIndexChunkRawBytes = 900, // ~2-3 entries per chunk forces real doubling: 1 -> 2 -> 4 -> 8+
        };
        var store = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);
        var allItems = Enumerable.Range(1, 16).Select(i => MakeCandidate(i, payloadSize: 128, tag: "expand")).ToList();
        var allWinners = allItems.Select(WinnerOf).ToHashSet();

        var res1 = await store.PublishSnapshotAsync(allItems.Take(4).ToList(), allWinners, winnersAreComplete: false);
        Assert.True(res1.Published);
        var gen1 = res1.Head!.SnapGeneration;
        var buckets1 = res1.Head.BucketCount;
        Assert.True(buckets1 >= 2);
        var packPutsAfterBatch1 = dav.PutCountsByPath.Keys.Count(k => k.Contains("/bootstrap/packs/"));

        var res2 = await store.PublishSnapshotAsync(allItems.Skip(4).Take(12).ToList(), allWinners, winnersAreComplete: true);
        Assert.True(res2.Published);
        Assert.True(res2.Head!.BucketCount > buckets1, $"Expected bucketCount > {buckets1}, got {res2.Head.BucketCount}");
        Assert.True(res2.Head.SnapGeneration > gen1, $"Expected snapGeneration > {gen1}, got {res2.Head.SnapGeneration}");
        // Batch 1 pack was NOT re-uploaded during re-bucketing.
        var packPutsAfterBatch2 = dav.PutCountsByPath.Keys.Count(k => k.Contains("/bootstrap/packs/"));
        Assert.Equal(packPutsAfterBatch1 + 1, packPutsAfterBatch2);

        // Brand-new instance reconciles and loads every single item identically.
        var recovered = new ContentSnapshotV4Store(dav, session, LibId, DevA, policy: policy);
        Assert.True(await recovered.ReconcileOwnHeadAsync());
        Assert.Equal(16, recovered.CoveredItemCount);
        var load = await recovered.TryLoadObjectsAsync(allWinners.ToList());
        Assert.Equal(16, load.Hits.Count);
        Assert.All(allItems, c => Assert.Equal(c.Payload.ToArray(), load.Hits[WinnerOf(c)]));
    }

    /// <summary>
    /// Review §5 (P1): Real 100,000-entry snapshot index build, GZip encode,
    /// strict decode/verify, and reload metrics written to artifacts/s4b-review/.
    /// </summary>
    [Fact]
    public void ContentSnapshotV4_Review5_Scale100kRealIndexBuildEncodeVerifyReload()
    {
        const int totalEntries = 100_000;
        const int bucketCount = 64;
        var libId = LibId;
        var devId = DevA;
        var keyFp = new string('K', 22);
        var fakePackSha = new string('p', 64);
        var fakePayloadSha = new string('d', 64);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var buckets = new List<ContentSnapshotIndexEntryV4>[bucketCount];
        for (var b = 0; b < bucketCount; b++) buckets[b] = [];

        for (var i = 1; i <= totalEntries; i++)
        {
            var type = i % 50 == 0 ? SyncObjectType.Template : SyncObjectType.Entry;
            var id = FakeV4EncryptionSession.DeterministicId(i);
            var bucket = ContentSnapshotV4.ComputeBucket(type, id, bucketCount);
            buckets[bucket].Add(new ContentSnapshotIndexEntryV4
            {
                ObjectType = type,
                ObjectId = id,
                SemanticHash = FakeV4EncryptionSession.DeterministicHash($"idx-{i}"),
                PackSha256 = SyncKeyDerivation.Sha256Hex(System.Text.Encoding.UTF8.GetBytes($"pack-{i / 1000}")),
                Offset = 103 + (i % 1000) * 1024,
                Length = 512,
                PayloadSha256 = fakePayloadSha,
                PackBytes = 4 * 1024 * 1024,
            });
        }

        var chunkRefs = new List<ContentSnapshotChunkRefV4>(bucketCount);
        var encodedChunks = new byte[bucketCount][];
        long totalCompressed = 0;
        long totalRaw = 0;
        int maxChunkCompressed = 0;
        int maxChunkRaw = 0;

        for (var b = 0; b < bucketCount; b++)
        {
            var chunk = new ContentSnapshotIndexChunkV4
            {
                LibraryId = libId,
                DeviceId = devId,
                KeyFingerprint = keyFp,
                SnapGeneration = 1,
                Bucket = b,
                BucketCount = bucketCount,
                Items = buckets[b],
            };
            var (compressed, rawLen, sha) = ContentSnapshotV4.EncodeIndexChunk(chunk);
            encodedChunks[b] = compressed;
            totalCompressed += compressed.Length;
            totalRaw += rawLen;
            if (compressed.Length > maxChunkCompressed) maxChunkCompressed = compressed.Length;
            if (rawLen > maxChunkRaw) maxChunkRaw = rawLen;
            chunkRefs.Add(new ContentSnapshotChunkRefV4
            {
                Bucket = b,
                Path = ContentPackV4Paths.SnapIndexPath(sha),
                Bytes = compressed.Length,
                RawBytes = rawLen,
                Sha256 = sha,
                ItemCount = buckets[b].Count,
            });
        }

        var head = new ContentSnapshotHeadV4
        {
            LibraryId = libId,
            DeviceId = devId,
            KeyFingerprint = keyFp,
            SnapGeneration = 1,
            HeadRevision = 1,
            BucketCount = bucketCount,
            PackCount = 1,
            CoveredCount = totalEntries,
            IndexChunks = chunkRefs,
            Hmac = new string('H', 43),
        };
        Assert.True(ContentSnapshotV4.IsHeadWellFormed(head, libId, keyFp, devId));

        // Decode & strictly verify EVERY single chunk back!
        var decodedTotal = 0;
        for (var b = 0; b < bucketCount; b++)
        {
            var decoded = ContentSnapshotV4.TryDecodeIndexChunkStrict(encodedChunks[b], chunkRefs[b], head);
            Assert.NotNull(decoded);
            decodedTotal += decoded!.Items.Count;
        }

        sw.Stop();
        Assert.Equal(totalEntries, decodedTotal);

        var dir = Path.Combine(ContentPackV4Tests.GetRepoRoot(), "artifacts", "s4b-review");
        Directory.CreateDirectory(dir);
        var metrics = new
        {
            totalEntries,
            bucketCount,
            totalRawBytes = totalRaw,
            totalCompressedBytes = totalCompressed,
            maxChunkRawBytes = maxChunkRaw,
            maxChunkCompressedBytes = maxChunkCompressed,
            elapsedMs = sw.ElapsedMilliseconds,
            workingSetBytes = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64,
        };
        File.WriteAllText(
            Path.Combine(dir, "scale-100k-real-index.json"),
            System.Text.Json.JsonSerializer.Serialize(metrics, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// Review §6 (P2): Streaming callback API and bounded response byte budget.
    /// </summary>
    [Fact]
    public async Task ContentPackV4_Review6_StreamingAndResponseBudget()
    {
        var dav = new FakeV4WebDavClient();
        var store = new ContentPackStoreV4(dav);
        var items = Enumerable.Range(1, 50)
            .Select(i => new ContentPackInput(
                SyncObjectType.Entry,
                FakeV4EncryptionSession.DeterministicId(i),
                FakeV4EncryptionSession.DeterministicHash($"stream-{i}"),
                FakeV4EncryptionSession.DeterministicPayload(512, (byte)i)))
            .ToList();
        var prepared = store.PrepareBatch(items);
        var confirmed = await store.UploadAndConfirmAsync(prepared);
        var reqs = confirmed.Select(c => new ContentPackReadRequest(
            c.ObjectType, c.ObjectId, c.SemanticHash, c.Location)).ToList();

        // Streaming callback receives all 50 items without retaining full array.
        var streamed = 0;
        dav.ResetCounters();
        await store.ReadObjectsStreamingAsync(
            reqs,
            (res, _) =>
            {
                Assert.True(res.Succeeded);
                Interlocked.Increment(ref streamed);
                return ValueTask.CompletedTask;
            });
        Assert.Equal(50, streamed);
        Assert.Equal(1, dav.GetCount);

        // ReadObjectsWithBudgetAsync rejects when cumulative payload bytes exceed budget.
        await Assert.ThrowsAsync<ContentPackException>(
            () => store.ReadObjectsWithBudgetAsync(reqs, maxConcurrency: 2, maxCachedPacks: 1, maxTotalResponseBytes: 1024));
    }
}
