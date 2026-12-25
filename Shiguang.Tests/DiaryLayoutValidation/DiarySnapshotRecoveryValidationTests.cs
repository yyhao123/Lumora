using System.Diagnostics;
using System.Text.Json;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;
using Xunit.Abstractions;

namespace Shiguang.Tests.DiaryLayoutValidation;

[Collection("SyncEngineB2")]
public sealed class DiarySnapshotRecoveryValidationTests(ITestOutputHelper output)
{
    private const string LibraryId = "s3c-snap-lib-20261225";

    private static string ArtifactsDir()
    {
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "s3c-snapshot-recovery"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static SyntheticDiary MakeDiary(Random rng, int index, DateTimeOffset ts, string prefix = "D", int bodyLen = 600) =>
        new(
            BenchmarkDataset.NextGuid(rng),
            BenchmarkDataset.FixedBookId,
            $"{prefix}{index:D5}",
            BenchmarkDataset.GenerateChineseBody(rng, bodyLen),
            BenchmarkDataset.AnchorDate.AddDays(index % 3650),
            ts,
            ts,
            false,
            ["s3c"],
            []);

    [Fact]
    public async Task ThreeConsecutiveBatches_CumulativePacksRecovered()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions
        {
            SnapshotEnabled = true,
            SnapshotThreshold = 4,
            MaxSnapshotEntries = 100,
            VerifyBodyReadBack = true,
        };
        const string root = "s3c-3batch-fixed";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var oracle = new ValidationOracle();
        var rng = new Random(20261225);

        // Initial 2 base entries so subsequent writes are standalone deltas.
        for (var i = 0; i < 2; i++)
        {
            var e = MakeDiary(rng, i, clockA.GetUtcNow(), "BASE");
            devA.PutLocal(e);
            oracle.RecordPut(e, "phone");
        }

        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        // Track every snapshot pack PUT path to confirm unchanged old packs are NEVER re-uploaded.
        var uploadedSnapPacks = new List<string>();
        server.Inner.AfterPut = path =>
        {
            if (path.StartsWith($"{root}/bootstrap/", StringComparison.Ordinal) && path.EndsWith(".pack", StringComparison.Ordinal))
            {
                uploadedSnapPacks.Add(path);
            }
        };

        const int batchCount = 3;
        const int batchSize = 4;
        var snapGens = 0;
        var retainedPerBatch = new List<int>();
        for (var b = 0; b < batchCount; b++)
        {
            clockA.Advance(TimeSpan.FromHours(1));
            for (var i = 0; i < batchSize; i++)
            {
                var e = MakeDiary(rng, 100 + b * batchSize + i, clockA.GetUtcNow(), $"B{b + 1}-");
                devA.PutLocal(e);
                oracle.RecordPut(e, "phone");
            }

            await devA.SyncAsync();
            Assert.True(devA.LastSnapshotGenerated);
            snapGens++;
            retainedPerBatch.Add(devA.LastSnapshotRetainedPackCount);
            Assert.Equal(b, devA.LastSnapshotRetainedPackCount);
            Assert.Equal(1, devA.LastSnapshotNewPackCount);
        }

        // Only 3 packs uploaded total (each batch uploaded 1 new pack; zero re-uploads).
        Assert.Equal(3, uploadedSnapPacks.Count);
        Assert.Equal(3, uploadedSnapPacks.Distinct(StringComparer.Ordinal).Count());

        var headRaw = server.Inner.ReadRaw(devA.OwnSnapshotHeadPath);
        Assert.NotNull(headRaw);
        var head = devA.VerifySnapshotHead(headRaw!, "phone");
        Assert.NotNull(head);
        Assert.Equal(3, head!.Revision);
        Assert.Equal(3, head.Packs.Count);
        Assert.Equal(12, head.Packs.Sum(p => p.Items.Count));

        // Fresh empty device cold restore with source offline.
        var restoreServer = server.CloneSnapshot();
        var devB = new ValidationSyncDevice("newdev", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(restoreServer, "newdev", new CalibratedVirtualClock()), kB.Session, opts);
        devB.Client.BeginMeasurement();
        await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, "Fixed-3Batch");
        var metrics = devB.Client.CaptureMetrics("Fixed-3Batch", "D-Hybrid-Fixed", "Regression", "2base+12delta(3x4)", "Cold", true);

        Assert.Equal(12, devB.LastSnapshotHits);
        Assert.Equal(0, devB.LastSnapshotMisses);
        Assert.Equal(0, devB.LastSnapshotFallbackGets);
        // 1 marker + 1 list manifests + 1 phone manifest + 1 list bootstrap + 1 head + 3 snap packs + 1 base pack = 9
        Assert.True(metrics.TotalRequests <= 10, $"Expected <= 10 requests, got {metrics.TotalRequests}");

        var summary = new
        {
            phase = "after-fix",
            batchCount,
            batchSize,
            totalDeltas = batchCount * batchSize,
            snapGens,
            uploadedSnapPackCount = uploadedSnapPacks.Count,
            retainedPerBatch,
            headRevision = head.Revision,
            headPackRefCount = head.Packs.Count,
            headItemCount = head.Packs.Sum(p => p.Items.Count),
            restoreTotalRequests = metrics.TotalRequests,
            restoreGetCount = metrics.GetCount,
            snapshotHits = devB.LastSnapshotHits,
            snapshotMisses = devB.LastSnapshotMisses,
            snapshotFallbackGets = devB.LastSnapshotFallbackGets,
        };
        var json = JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(ArtifactsDir(), "after-fix-3batch.json"), json);
        output.WriteLine(json);
    }

    [Fact]
    public async Task ThresholdBoundaries_BelowAtAbove()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        const int threshold = 4;
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = threshold, VerifyBodyReadBack = true };
        const string root = "s3c-threshold";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var rng = new Random(101);
        for (var i = 0; i < 2; i++) devA.PutLocal(MakeDiary(rng, i, clockA.GetUtcNow(), "BASE"));
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();
        Assert.False(devA.LastSnapshotGenerated);

        // threshold - 1 -> MUST NOT generate snapshot.
        for (var i = 0; i < threshold - 1; i++) devA.PutLocal(MakeDiary(rng, 10 + i, clockA.GetUtcNow(), "T"));
        await devA.SyncAsync();
        Assert.False(devA.LastSnapshotGenerated);
        Assert.Equal(threshold - 1, devA.LastSnapshotUncoveredCount);

        // +1 -> exactly threshold -> MUST generate snapshot.
        devA.PutLocal(MakeDiary(rng, 20, clockA.GetUtcNow(), "T"));
        await devA.SyncAsync();
        Assert.True(devA.LastSnapshotGenerated);
        Assert.Equal(threshold, devA.CurrentSnapshotCoveredCount);

        // threshold + 1 uncovered -> MUST generate and accumulate all (2 * threshold + 1).
        for (var i = 0; i < threshold + 1; i++) devA.PutLocal(MakeDiary(rng, 30 + i, clockA.GetUtcNow(), "U"));
        await devA.SyncAsync();
        Assert.True(devA.LastSnapshotGenerated);
        Assert.Equal(threshold * 2 + 1, devA.CurrentSnapshotCoveredCount);
        Assert.Equal(2, devA.CurrentSnapshotPackRefCount);
        output.WriteLine("Threshold boundaries PASSED: below=no, at=yes, above=cumulative.");
    }

    [Fact]
    public async Task EditSoftDeletePermanentDelete_AndPackInvalidation()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = 3, VerifyBodyReadBack = true };
        const string root = "s3c-mutations";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var oracle = new ValidationOracle();
        var rng = new Random(202);

        // 2 base entries.
        for (var i = 0; i < 2; i++)
        {
            var e = MakeDiary(rng, i, clockA.GetUtcNow(), "BASE");
            devA.PutLocal(e);
            oracle.RecordPut(e, "phone");
        }
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        // Batch 1: 3 entries (d0, d1, d2) -> snapshot pack #1.
        var batch1 = new List<SyntheticDiary>();
        for (var i = 0; i < 3; i++)
        {
            var e = MakeDiary(rng, 10 + i, clockA.GetUtcNow(), $"B1-{i}-");
            batch1.Add(e);
            devA.PutLocal(e);
            oracle.RecordPut(e, "phone");
        }
        await devA.SyncAsync();
        Assert.True(devA.LastSnapshotGenerated);
        var pack1Path = devA.VerifySnapshotHead(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath)!, "phone")!.Packs[0].PackPath;

        // Track uploads to ensure pack #1 is NEVER re-uploaded.
        var reuploadedPack1 = false;
        server.Inner.AfterPut = path => { if (path == pack1Path) reuploadedPack1 = true; };

        // Mutate d0 (edit), d1 (soft-delete), d2 (permanent-delete) -> pack #1 becomes COMPLETELY invalidated!
        // Also add 2 fresh entries (d3, d4) -> total uncovered = d0(v2) + d1(soft-del) + d3 + d4 = 4 >= 3!
        clockA.Advance(TimeSpan.FromHours(1));
        var d0v2 = batch1[0] with { Body = "EDITED_V2_" + batch1[0].Body, UpdatedAt = clockA.GetUtcNow() };
        var d1Soft = batch1[1] with { IsDeleted = true, UpdatedAt = clockA.GetUtcNow() };
        devA.PutLocal(d0v2); oracle.RecordPut(d0v2, "phone");
        devA.PutLocal(d1Soft); oracle.RecordPut(d1Soft, "phone");
        devA.PermanentlyDeleteLocal(batch1[2].Id); oracle.RecordTombstone(batch1[2].Id);

        var d3 = MakeDiary(rng, 30, clockA.GetUtcNow(), "B2-");
        var d4 = MakeDiary(rng, 31, clockA.GetUtcNow(), "B2-");
        devA.PutLocal(d3); oracle.RecordPut(d3, "phone");
        devA.PutLocal(d4); oracle.RecordPut(d4, "phone");
        await devA.SyncAsync();

        Assert.True(devA.LastSnapshotGenerated);
        Assert.Equal(1, devA.LastSnapshotDroppedPackCount); // Pack #1 completely dropped from index!
        Assert.False(reuploadedPack1);
        Assert.NotNull(server.Inner.ReadRaw(pack1Path)); // Old pack NOT physically deleted on server!

        // Partial invalidation test: edit d3 only, add 2 more (d5, d6) -> pack #2 stays with ONLY valid siblings (d0v2, d1Soft, d4).
        clockA.Advance(TimeSpan.FromHours(1));
        var d3v2 = d3 with { Body = "EDITED_D3_V2", UpdatedAt = clockA.GetUtcNow() };
        var d5 = MakeDiary(rng, 40, clockA.GetUtcNow(), "B3-");
        var d6 = MakeDiary(rng, 41, clockA.GetUtcNow(), "B3-");
        devA.PutLocal(d3v2); oracle.RecordPut(d3v2, "phone");
        devA.PutLocal(d5); oracle.RecordPut(d5, "phone");
        devA.PutLocal(d6); oracle.RecordPut(d6, "phone");
        await devA.SyncAsync();

        Assert.True(devA.LastSnapshotGenerated);
        Assert.Equal(1, devA.LastSnapshotRetainedPackCount);
        Assert.Equal(0, devA.LastSnapshotDroppedPackCount);

        var finalHead = devA.VerifySnapshotHead(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath)!, "phone")!;
        Assert.Equal(2, finalHead.Packs.Count);
        // Pack #2 now references 3 items (d0v2, d1Soft, d4), NOT old d3!
        var allItemIds = finalHead.Packs.SelectMany(p => p.Items).Select(i => i.EntryId).ToList();
        Assert.Equal(allItemIds.Count, allItemIds.Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(batch1[2].Id.ToString("D").ToLowerInvariant(), allItemIds);
        Assert.Equal(6, allItemIds.Count); // d0v2, d1Soft, d4, d3v2, d5, d6

        // Cold restore on empty device and verify with Oracle.
        var devB = new ValidationSyncDevice("newdev", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server.CloneSnapshot(), "newdev", new CalibratedVirtualClock()), kB.Session, opts);
        await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, "Mutations-Restore");
        Assert.Equal(6, devB.LastSnapshotHits);
        Assert.Equal(0, devB.LastSnapshotMisses);
        Assert.Equal(0, devB.LastSnapshotFallbackGets);
        output.WriteLine("Edit, soft-delete, permanent-delete, partial & full pack invalidation PASSED.");
    }

    [Fact]
    public async Task RestartReconstructsCoverageFromVerifiedHead_AndLegacyHeadRebuild()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = 3, VerifyBodyReadBack = true };
        const string root = "s3c-restart";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var oracle = new ValidationOracle();
        var rng = new Random(303);

        for (var i = 0; i < 2; i++) { var e = MakeDiary(rng, i, clockA.GetUtcNow(), "BASE"); devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        // Publish 2 batches (6 deltas total).
        for (var i = 0; i < 3; i++) { var e = MakeDiary(rng, 10 + i, clockA.GetUtcNow(), "B1-"); devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await devA.SyncAsync();
        for (var i = 0; i < 3; i++) { var e = MakeDiary(rng, 20 + i, clockA.GetUtcNow(), "B2-"); devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await devA.SyncAsync();
        Assert.Equal(6, devA.CurrentSnapshotCoveredCount);
        Assert.Equal(2, devA.CurrentSnapshotRevision);

        // Simulate TRUE process restart: fork WITHOUT copying snapshot state or caches!
        var restarted = devA.ForkStateTo(new ValidationDavClient(server, "phone", clockA), kA.Session, retainCaches: false, retainSnapshotState: false);
        Assert.Equal(0, restarted.CurrentSnapshotCoveredCount);
        Assert.Equal(0, restarted.CurrentSnapshotRevision);

        var snapPutCount = 0;
        server.Inner.AfterPut = path => { if (path.StartsWith($"{root}/bootstrap/", StringComparison.Ordinal)) snapPutCount++; };

        // Sync with NO new entries -> must reconcile head from server and NOT re-upload packs!
        await restarted.SyncAsync();
        Assert.True(restarted.LastSnapshotHeadReconciled);
        Assert.Equal(6, restarted.CurrentSnapshotCoveredCount);
        Assert.Equal(2, restarted.CurrentSnapshotRevision);
        Assert.Equal(0, snapPutCount);

        // Add 3 more entries after restart -> must advance to revision 3 and keep all 3 packs (9 items)!
        for (var i = 0; i < 3; i++) { var e = MakeDiary(rng, 30 + i, clockA.GetUtcNow(), "B3-"); restarted.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await restarted.SyncAsync();
        Assert.True(restarted.LastSnapshotGenerated);
        Assert.Equal(3, restarted.CurrentSnapshotRevision);
        Assert.Equal(3, restarted.CurrentSnapshotPackRefCount);
        Assert.Equal(9, restarted.CurrentSnapshotCoveredCount);

        // Legacy head missing history (only last pack kept): restart must safely rebuild uncovered items!
        var fullHead = restarted.VerifySnapshotHead(server.Inner.ReadRaw(restarted.OwnSnapshotHeadPath)!, "phone")!;
        var legacyHead = fullHead with { Packs = [fullHead.Packs[^1]], Revision = 4 };
        server.Inner.SeedFile(restarted.OwnSnapshotHeadPath, restarted.SignSnapshotHead(legacyHead));

        var rebuilt = restarted.ForkStateTo(new ValidationDavClient(server, "phone", clockA), kA.Session, retainCaches: false, retainSnapshotState: false);
        await rebuilt.SyncAsync();
        Assert.True(rebuilt.LastSnapshotGenerated);
        Assert.Equal(5, rebuilt.CurrentSnapshotRevision);
        Assert.Equal(9, rebuilt.CurrentSnapshotCoveredCount);

        var devB = new ValidationSyncDevice("newdev", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server.CloneSnapshot(), "newdev", new CalibratedVirtualClock()), kB.Session, opts);
        await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, "Restart-And-Rebuild");
        Assert.Equal(9, devB.LastSnapshotHits);
        Assert.Equal(0, devB.LastSnapshotFallbackGets);
        output.WriteLine("Restart coverage reconstruction & legacy head rebuild PASSED.");
    }

    [Fact]
    public async Task ThreeDevicesAlternating_AndOriginalAuthorOffline()
    {
        using var k1 = await BaselineDevice.CreateAsync();
        using var k2 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
        using var k3 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
        using var k4 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
        var server = new ValidationDavServer();
        var clock = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = 3, VerifyBodyReadBack = true };
        const string root = "s3c-3dev";

        var phone = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clock), k1.Session, opts);
        var desktop = new ValidationSyncDevice("desktop", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "desktop", clock), k2.Session, opts);
        var tablet = new ValidationSyncDevice("tablet", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "tablet", clock), k3.Session, opts);
        var oracle = new ValidationOracle();
        var rng = new Random(404);

        // Phone seeds base (2 entries).
        for (var i = 0; i < 2; i++) { var e = MakeDiary(rng, i, clock.GetUtcNow(), "BASE"); phone.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await phone.InitializeLibraryAsync();
        await phone.SyncAsync();

        await desktop.SyncAsync(reconcileOnly: true);
        await tablet.SyncAsync(reconcileOnly: true);

        // Each device writes 4 deltas (each triggers its own snapshot head!).
        for (var i = 0; i < 4; i++)
        {
            var e = MakeDiary(rng, 100 + i, clock.GetUtcNow(), "PH-");
            phone.PutLocal(e); oracle.RecordPut(e, "phone");
        }
        await phone.SyncAsync();

        await desktop.SyncAsync();
        for (var i = 0; i < 4; i++)
        {
            var e = MakeDiary(rng, 200 + i, clock.GetUtcNow(), "DT-");
            desktop.PutLocal(e); oracle.RecordPut(e, "desktop");
        }
        await desktop.SyncAsync();

        await tablet.SyncAsync();
        for (var i = 0; i < 4; i++)
        {
            var e = MakeDiary(rng, 300 + i, clock.GetUtcNow(), "TB-");
            tablet.PutLocal(e); oracle.RecordPut(e, "tablet");
        }
        await tablet.SyncAsync();

        // Phone edits one of desktop's entries -> desktop's old snapshot entry MUST NOT overwrite phone's winner!
        await phone.SyncAsync();
        var deskEntry = oracle.Entries.Values.First(e => e.Title.StartsWith("DT-", StringComparison.Ordinal));
        var updatedByPhone = deskEntry with { Body = "PHONE_WINS_OVER_DESKTOP", UpdatedAt = clock.GetUtcNow().AddMinutes(10) };
        phone.PutLocal(updatedByPhone);
        oracle.RecordPut(updatedByPhone, "phone");
        await phone.SyncAsync();

        // All 3 original devices offline! 4th fresh empty device cold restores.
        var dev4 = new ValidationSyncDevice("new4", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server.CloneSnapshot(), "new4", new CalibratedVirtualClock()), k4.Session, opts);
        await dev4.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(dev4.SnapshotView(), dev4.TombstoneView, dev4.ComputeSemanticHash, "3Dev-AuthorOffline", dev4.AuthorView);
        Assert.Equal(11, dev4.LastSnapshotHits); // 4 phone + 3 remaining desktop + 4 tablet = 11
        Assert.Equal(1, dev4.LastSnapshotMisses); // updatedByPhone is uncovered (1 < threshold 3)
        output.WriteLine("Three devices alternating + author offline PASSED (11 hits, 1 uncovered miss, Oracle exact match).");
    }

    [Fact]
    public async Task PublishFaults_AndStrictHeadValidation()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        using var kOther = await BaselineDevice.CreateAsync();
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = 3, VerifyBodyReadBack = true };
        const string root = "s3c-faults";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var rng = new Random(505);
        for (var i = 0; i < 2; i++) devA.PutLocal(MakeDiary(rng, i, clockA.GetUtcNow(), "BASE"));
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        for (var i = 0; i < 3; i++) devA.PutLocal(MakeDiary(rng, 10 + i, clockA.GetUtcNow(), "F1-"));

        // 1. Pack upload interrupted -> authoritative data intact, no head published.
        devA.SimulateCrashDuringSnapshotPut = true;
        await Assert.ThrowsAsync<IOException>(() => devA.SyncAsync());
        Assert.Null(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath));

        // 2. Head write aborted -> authoritative data intact, no head published.
        devA.SimulateCrashBeforeSnapshotHeadPut = true;
        await Assert.ThrowsAsync<IOException>(() => devA.SyncAsync());
        Assert.Null(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath));

        // 3. Head PUT succeeded, response lost -> throws, then restart reconciles revision!
        for (var i = 0; i < 4; i++) server.EnqueueFault($"PUT {devA.OwnSnapshotHeadPath}", new FaultSpec(FaultKind.WriteSucceededResponseLost));
        await Assert.ThrowsAsync<WebDavSyncException>(() => devA.SyncAsync());
        Assert.NotNull(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath));
        var afterLost = devA.ForkStateTo(new ValidationDavClient(server, "phone", clockA), kA.Session, retainCaches: false, retainSnapshotState: false);
        await afterLost.SyncAsync();
        Assert.Equal(1, afterLost.CurrentSnapshotRevision);
        Assert.Equal(3, afterLost.CurrentSnapshotCoveredCount);

        // 4. Stale old head returned on read-back -> MUST fail verification and NOT advance local revision!
        var oldHeadBytes = server.Inner.ReadRaw(afterLost.OwnSnapshotHeadPath)!;
        for (var i = 0; i < 3; i++) afterLost.PutLocal(MakeDiary(rng, 20 + i, clockA.GetUtcNow(), "F2-"));
        var injectedStale = false;
        server.Inner.AfterPut = path =>
        {
            if (path == afterLost.OwnSnapshotHeadPath && !injectedStale)
            {
                injectedStale = true;
                server.Inner.SeedFile(path, oldHeadBytes); // Simulate stale read-back!
            }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => afterLost.SyncAsync());
        Assert.Equal(1, afterLost.CurrentSnapshotRevision);
        server.Inner.AfterPut = null;

        // 5. Crash after head read-back before local ack -> restart reconciles revision 2!
        afterLost.SimulateCrashAfterSnapshotHeadReadBackBeforeAck = true;
        await Assert.ThrowsAsync<IOException>(() => afterLost.SyncAsync());
        var afterAckCrash = afterLost.ForkStateTo(new ValidationDavClient(server, "phone", clockA), kA.Session, retainCaches: false, retainSnapshotState: false);
        await afterAckCrash.SyncAsync();
        Assert.Equal(2, afterAckCrash.CurrentSnapshotRevision);
        Assert.Equal(6, afterAckCrash.CurrentSnapshotCoveredCount);

        // 6. Strict VerifySnapshotHead negative cases.
        var goodHead = afterAckCrash.VerifySnapshotHead(server.Inner.ReadRaw(afterAckCrash.OwnSnapshotHeadPath)!, "phone")!;
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { LibraryId = "wrong-lib" }), "phone"));
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { DeviceId = "other" }), "phone"));
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { KeyFingerprint = "deadbeef" }), "phone"));
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { Generation = 0 }), "phone"));
        // Duplicate pack path
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { Packs = [goodHead.Packs[0], goodHead.Packs[0]] }), "phone"));
        // Path traversal
        var badPathPack = goodHead.Packs[0] with { PackPath = $"{root}/bootstrap/../packs/evil.pack" };
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { Packs = [badPathPack] }), "phone"));
        // Out-of-bounds offset/len
        var badItem = goodHead.Packs[0].Items[0] with { Offset = 1, Length = (int)goodHead.Packs[0].PackBytes };
        var badBoundPack = goodHead.Packs[0] with { Items = [badItem] };
        Assert.Null(afterAckCrash.VerifySnapshotHead(afterAckCrash.SignSnapshotHead(goodHead with { Packs = [badBoundPack] }), "phone"));
        // Wrong key context (signed by kOther)
        var devOther = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kOther.Session, opts);
        Assert.Null(afterAckCrash.VerifySnapshotHead(devOther.SignSnapshotHead(goodHead), "phone"));
        // Oversized head rejection
        var tinyOpts = opts with { MaxSnapshotHeadBytes = 64 };
        var devTiny = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, tinyOpts);
        Assert.Null(devTiny.VerifySnapshotHead(server.Inner.ReadRaw(afterAckCrash.OwnSnapshotHeadPath)!, "phone"));

        // 7. Auth failure (401) & cancellation MUST NOT degrade to per-entry fallback storm.
        var authServer = server.CloneSnapshot();
        authServer.EnqueueFault($"GET {afterAckCrash.OwnSnapshotHeadPath}", new FaultSpec(FaultKind.HttpStatus, 401));
        var devAuth = new ValidationSyncDevice("newauth", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(authServer, "newauth", new CalibratedVirtualClock()), kB.Session, opts);
        await Assert.ThrowsAsync<WebDavSyncException>(() => devAuth.SyncAsync(reconcileOnly: true, allowHotCache: false));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var devCancel = new ValidationSyncDevice("newcancel", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server.CloneSnapshot(), "newcancel", new CalibratedVirtualClock()), kB.Session, opts);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => devCancel.SyncAsync(reconcileOnly: true, allowHotCache: false, ct: cts.Token));

        output.WriteLine("All publish faults, stale head read-back, strict validation, 401 & cancel tests PASSED.");
    }

    [Fact]
    public async Task SnapshotCorruptionAndMissing_PartialFallbackIsolation()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = 4, VerifyBodyReadBack = true };
        const string root = "s3c-corrupt-matrix";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var oracle = new ValidationOracle();
        var rng = new Random(606);

        for (var i = 0; i < 2; i++) { var e = MakeDiary(rng, i, clockA.GetUtcNow(), "BASE"); devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        // 3 batches x 4 deltas = 12 deltas in 3 snap packs + 2 uncovered tail deltas.
        for (var b = 0; b < 3; b++)
        {
            for (var i = 0; i < 4; i++) { var e = MakeDiary(rng, 100 + b * 4 + i, clockA.GetUtcNow(), $"B{b}-"); devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
            await devA.SyncAsync();
        }
        for (var i = 0; i < 2; i++) { var e = MakeDiary(rng, 200 + i, clockA.GetUtcNow(), "TAIL-"); devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await devA.SyncAsync();

        var head = devA.VerifySnapshotHead(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath)!, "phone")!;
        Assert.Equal(3, head.Packs.Count);

        // Case 1: Normal (12 hit, 2 tail miss)
        var dev1 = new ValidationSyncDevice("r1", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server.CloneSnapshot(), "r1", new CalibratedVirtualClock()), kB.Session, opts);
        await dev1.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(dev1.SnapshotView(), dev1.TombstoneView, dev1.ComputeSemanticHash, "Matrix-Normal");
        Assert.Equal(12, dev1.LastSnapshotHits);
        Assert.Equal(2, dev1.LastSnapshotMisses);

        // Case 2: Single pack corrupted -> ONLY 4 affected items fall back; other 8 still HIT!
        var sOneCorrupt = server.CloneSnapshot();
        sOneCorrupt.Inner.Corrupt(head.Packs[1].PackPath, "CORRUPT_SINGLE_PACK"u8.ToArray());
        var dev2 = new ValidationSyncDevice("r2", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sOneCorrupt, "r2", new CalibratedVirtualClock()), kB.Session, opts);
        await dev2.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(dev2.SnapshotView(), dev2.TombstoneView, dev2.ComputeSemanticHash, "Matrix-OnePackCorrupt");
        Assert.Equal(8, dev2.LastSnapshotHits);
        Assert.Equal(6, dev2.LastSnapshotMisses); // 4 from corrupt pack + 2 tail

        // Case 3: Single pack missing -> ONLY 4 affected items fall back; other 8 still HIT!
        var sOneMiss = server.CloneSnapshot();
        await sOneMiss.Inner.DeleteAsync(head.Packs[0].PackPath);
        sOneMiss.RemoveStored(head.Packs[0].PackPath);
        var dev3 = new ValidationSyncDevice("r3", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sOneMiss, "r3", new CalibratedVirtualClock()), kB.Session, opts);
        await dev3.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(dev3.SnapshotView(), dev3.TombstoneView, dev3.ComputeSemanticHash, "Matrix-OnePackMissing");
        Assert.Equal(8, dev3.LastSnapshotHits);
        Assert.Equal(6, dev3.LastSnapshotMisses);

        // Case 4: Head completely corrupt -> 0 hit, 14 fallback, Oracle exact match!
        var sBadHead = server.CloneSnapshot();
        sBadHead.Inner.Corrupt(devA.OwnSnapshotHeadPath, "{bad json"u8.ToArray());
        var dev4 = new ValidationSyncDevice("r4", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sBadHead, "r4", new CalibratedVirtualClock()), kB.Session, opts);
        await dev4.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(dev4.SnapshotView(), dev4.TombstoneView, dev4.ComputeSemanticHash, "Matrix-CorruptHead");
        Assert.Equal(0, dev4.LastSnapshotHits);
        Assert.Equal(14, dev4.LastSnapshotMisses);

        output.WriteLine("Corruption & missing matrix PASSED (single pack fault isolated cleanly).");
    }

    [Fact]
    public async Task NaturalGrowth_50To10000_WithCheckpointsAndProgress()
    {
        if (Environment.GetEnvironmentVariable("SHIGUANG_S3C_GROWTH") != "1")
        {
            output.WriteLine("Skipped (set SHIGUANG_S3C_GROWTH=1 to run full 50->10,000 natural growth test).");
            return;
        }

        var dataset = BenchmarkDataset.Generate(SampleDistribution.Uniform10k);
        var digest = ValidationOracle.ComputeDatasetDigest(dataset);
        var opts = new ValidationLayoutOptions
        {
            SnapshotEnabled = true,
            SnapshotThreshold = 128,
            MaxSnapshotEntries = 500,
            VerifyBodyReadBack = true,
        };
        const string root = "s3c-growth-10k";
        var progressPath = Path.Combine(ArtifactsDir(), "natural-growth-progress.jsonl");
        if (File.Exists(progressPath)) File.Delete(progressPath);

        using var kA = await BaselineDevice.CreateAsync();
        using var kR = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var oracle = new ValidationOracle();

        // Seed initial 50 base entries.
        for (var i = 0; i < 50; i++)
        {
            devA.PutLocal(dataset[i]);
            oracle.RecordPut(dataset[i], "phone");
        }
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        var sw = Stopwatch.StartNew();
        long cumUp = 0, cumDown = 0;
        long cumSnapPackUp = 0, cumSnapPackRb = 0, cumSnapIndexUp = 0, cumSnapIndexRb = 0;
        int cumReq = 0, snapGens = 0;
        var checkpointRows = new List<ValidationMetrics>();

        for (var i = 50; i < dataset.Count; i++)
        {
            clockA.Advance(TimeSpan.FromHours(12));
            devA.PutLocal(dataset[i]);
            oracle.RecordPut(dataset[i], "phone");

            devA.Client.BeginMeasurement();
            await devA.SyncAsync(allowHotCache: true);
            var m = devA.Client.CaptureMetrics("GrowthStep", "D-Hybrid-Cumulative", "NaturalGrowth", "50->10k", "Hot", true);
            cumUp += m.TotalUploadBytes;
            cumDown += m.TotalDownloadBytes;
            cumReq += m.TotalRequests;
            if (devA.LastSnapshotGenerated)
            {
                snapGens++;
                cumSnapPackUp += devA.LastSnapshotPackUploadBytes;
                cumSnapPackRb += devA.LastSnapshotPackReadBackBytes;
                cumSnapIndexUp += devA.LastSnapshotIndexUploadBytes;
                cumSnapIndexRb += devA.LastSnapshotIndexReadBackBytes;
            }

            var count = i + 1;
            if (count % 500 == 0)
            {
                var line = JsonSerializer.Serialize(new
                {
                    entries = count,
                    elapsedSec = Math.Round(sw.Elapsed.TotalSeconds, 1),
                    snapGens,
                    covered = devA.CurrentSnapshotCoveredCount,
                    packRefs = devA.CurrentSnapshotPackRefCount,
                    cumReq,
                    cumUpMB = Math.Round(cumUp / 1048576.0, 2),
                    cumSnapPackUpMB = Math.Round(cumSnapPackUp / 1048576.0, 2),
                    cumSnapIndexUpMB = Math.Round(cumSnapIndexUp / 1048576.0, 2),
                    cumSnapIndexRbMB = Math.Round(cumSnapIndexRb / 1048576.0, 2),
                });
                await File.AppendAllTextAsync(progressPath, line + Environment.NewLine);
                output.WriteLine($"[PROGRESS] {line}");
            }

            if (count is 1000 or 5000 or 10000)
            {
                var st = ValidationSyncDevice.AuditStorage(server, root, [devA]);
                var snapServer = server.CloneSnapshot();
                var restoreDev = new ValidationSyncDevice($"new-{count}", LibraryId, ValidationStrategy.HybridD, root,
                    new ValidationDavClient(snapServer, $"new-{count}", new CalibratedVirtualClock()), kR.Session, opts);
                restoreDev.Client.BeginMeasurement();
                await restoreDev.SyncAsync(reconcileOnly: true, allowHotCache: false);
                oracle.Verify(restoreDev.SnapshotView(), restoreDev.TombstoneView, restoreDev.ComputeSemanticHash, $"S3C-Growth-{count}");
                var mr = restoreDev.Client.CaptureMetrics($"Growth-Restore-{count}", "D-Hybrid-Cumulative", "NaturalGrowth(50->10k)",
                    $"{count}entries", "Cold", true, storage: st,
                    notes: $"digest={digest}, snapGens={snapGens}, packRefs={devA.CurrentSnapshotPackRefCount}, covered={devA.CurrentSnapshotCoveredCount}, " +
                           $"hits={restoreDev.LastSnapshotHits}, misses={restoreDev.LastSnapshotMisses}, fallback={restoreDev.LastSnapshotFallbackGets}, " +
                           $"snapPackUp={cumSnapPackUp}, snapPackRB={cumSnapPackRb}, snapIdxUp={cumSnapIndexUp}, snapIdxRB={cumSnapIndexRb}, " +
                           $"cumReq={cumReq}, cumUp={cumUp}, cumDown={cumDown}");
                checkpointRows.Add(mr);
                output.WriteLine($"[CHECKPOINT @{count}] req={mr.TotalRequests} (GET={mr.GetCount}, PF={mr.PropFindCount}, wait={mr.UnionBudgetBlockedMs/60000:F1}m) " +
                                 $"hits={restoreDev.LastSnapshotHits} miss={restoreDev.LastSnapshotMisses} fb={restoreDev.LastSnapshotFallbackGets} " +
                                 $"totalMB={st.TotalServerBytes/1048576.0:F2} snapMB={st.SnapshotBytes/1048576.0:F2}");

                if (count == 10000)
                {
                    // Assert S3-C primary target: <= 200 requests, 0 budget wait!
                    Assert.Equal(9856, restoreDev.LastSnapshotHits);
                    Assert.Equal(94, restoreDev.LastSnapshotMisses);
                    Assert.Equal(94, restoreDev.LastSnapshotFallbackGets);
                    Assert.True(mr.TotalRequests <= 200, $"Expected <= 200 requests at 10k, got {mr.TotalRequests}");
                    Assert.True(mr.UnionBudgetBlockedMs <= 0.01, $"Expected 0 budget wait at 10k, got {mr.UnionBudgetBlockedMs}ms");

                    var finalHead = devA.VerifySnapshotHead(server.Inner.ReadRaw(devA.OwnSnapshotHeadPath)!, "phone")!;

                    // Fault scenario at 10k: 10 missing packs
                    var sMiss10 = server.CloneSnapshot();
                    foreach (var p in finalHead.Packs.Take(10))
                    {
                        await sMiss10.Inner.DeleteAsync(p.PackPath);
                        sMiss10.RemoveStored(p.PackPath);
                    }
                    var devMiss10 = new ValidationSyncDevice("new-miss10", LibraryId, ValidationStrategy.HybridD, root,
                        new ValidationDavClient(sMiss10, "new-miss10", new CalibratedVirtualClock()), kR.Session, opts);
                    devMiss10.Client.BeginMeasurement();
                    await devMiss10.SyncAsync(reconcileOnly: true, allowHotCache: false);
                    oracle.Verify(devMiss10.SnapshotView(), devMiss10.TombstoneView, devMiss10.ComputeSemanticHash, "S3C-10k-Missing10Packs");
                    checkpointRows.Add(devMiss10.Client.CaptureMetrics("Growth-10k-Missing10Packs", "D-Hybrid-Cumulative", "Fault10k",
                        "10000entries", "Cold", true, storage: st,
                        notes: $"hits={devMiss10.LastSnapshotHits}, misses={devMiss10.LastSnapshotMisses}, fallback={devMiss10.LastSnapshotFallbackGets}"));

                    // Fault scenario at 10k: 1 corrupt pack
                    var sCorrupt1 = server.CloneSnapshot();
                    sCorrupt1.Inner.Corrupt(finalHead.Packs[38].PackPath, "CORRUPT_10K_PACK"u8.ToArray());
                    var devCorr1 = new ValidationSyncDevice("new-corr1", LibraryId, ValidationStrategy.HybridD, root,
                        new ValidationDavClient(sCorrupt1, "new-corr1", new CalibratedVirtualClock()), kR.Session, opts);
                    devCorr1.Client.BeginMeasurement();
                    await devCorr1.SyncAsync(reconcileOnly: true, allowHotCache: false);
                    oracle.Verify(devCorr1.SnapshotView(), devCorr1.TombstoneView, devCorr1.ComputeSemanticHash, "S3C-10k-Corrupt1Pack");
                    checkpointRows.Add(devCorr1.Client.CaptureMetrics("Growth-10k-Corrupt1Pack", "D-Hybrid-Cumulative", "Fault10k",
                        "10000entries", "Cold", true, storage: st,
                        notes: $"hits={devCorr1.LastSnapshotHits}, misses={devCorr1.LastSnapshotMisses}, fallback={devCorr1.LastSnapshotFallbackGets}"));
                }
            }
        }

        var jsonPath = Path.Combine(ArtifactsDir(), "natural-growth-10k-checkpoints.json");
        await File.WriteAllTextAsync(jsonPath, JsonSerializer.Serialize(checkpointRows, new JsonSerializerOptions { WriteIndented = true }));

        var headBytes = server.Inner.ReadRaw(devA.OwnSnapshotHeadPath)!.LongLength;
        var summary = new
        {
            digest,
            elapsedSec = Math.Round(sw.Elapsed.TotalSeconds, 1),
            totalEntries = dataset.Count,
            baseEntries = 50,
            deltaEntries = 9950,
            snapshotThreshold = opts.SnapshotThreshold,
            snapGens,
            coveredDeltas = devA.CurrentSnapshotCoveredCount,
            uncoveredTail = 9950 - devA.CurrentSnapshotCoveredCount,
            headBytes,
            headMB = Math.Round(headBytes / 1048576.0, 3),
            maintenance = new
            {
                snapPackUploadBytes = cumSnapPackUp,
                snapPackReadBackBytes = cumSnapPackRb,
                snapIndexUploadBytes = cumSnapIndexUp,
                snapIndexReadBackBytes = cumSnapIndexRb,
                totalMaintenanceBytes = cumSnapPackUp + cumSnapPackRb + cumSnapIndexUp + cumSnapIndexRb,
                cumReq,
                cumUpBytes = cumUp,
                cumDownBytes = cumDown,
            },
            checkpoints = checkpointRows.Select(r => new
            {
                r.Scenario,
                r.TotalRequests,
                r.GetCount,
                r.PropFindCount,
                waitMin = Math.Round(r.UnionBudgetBlockedMs / 60000.0, 1),
                r.TotalDownloadBytes,
                r.Notes,
            }),
        };
        await File.WriteAllTextAsync(Path.Combine(ArtifactsDir(), "natural-growth-summary.json"),
            JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public async Task Scale100k_IndexCodec_And_Estimate()
    {
        using var k = await BaselineDevice.CreateAsync();
        var server = new ValidationDavServer();
        var opts = new ValidationLayoutOptions
        {
            SnapshotEnabled = true,
            SnapshotThreshold = 128,
            MaxSnapshotHeadBytes = 64 * 1024 * 1024,
            MaxSnapshotPackBytes = 8 * 1024 * 1024,
        };
        const string root = "s3c-100k";
        var dev = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", new CalibratedVirtualClock()), k.Session, opts);

        const int totalEntries = 100_000;
        const int avgPackItems = 128; // natural growth at default threshold 128
        var packCount = totalEntries / avgPackItems; // 781 packs (+ tail)
        var fakeSha = new string('a', 64);

        var packs = new List<SnapshotPackRefDto>(packCount);
        for (var p = 0; p < packCount; p++)
        {
            var items = new List<SnapshotEntryIndexDto>(avgPackItems);
            for (var i = 0; i < avgPackItems; i++)
            {
                var id = new Guid(p * avgPackItems + i + 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1).ToString("D").ToLowerInvariant();
                items.Add(new SnapshotEntryIndexDto(id, fakeSha, i * 1024, 1024, fakeSha));
            }

            packs.Add(new SnapshotPackRefDto($"{root}/bootstrap/snap-{p:x20}.pack", fakeSha, avgPackItems * 1024L, items));
        }

        var head = new SnapshotHeadDto
        {
            Schema = 1,
            LibraryId = LibraryId,
            DeviceId = "phone",
            Generation = 1,
            KeyFingerprint = k.Session.SyncKeyFingerprint,
            Revision = packCount,
            Packs = packs,
        };

        var beforeMem = GC.GetTotalMemory(forceFullCollection: true);
        var swSer = Stopwatch.StartNew();
        var headBytes = dev.SignSnapshotHead(head);
        swSer.Stop();

        var swVer = Stopwatch.StartNew();
        var verified = dev.VerifySnapshotHead(headBytes, "phone");
        swVer.Stop();
        var afterMem = GC.GetAllocatedBytesForCurrentThread();
        var workingSetMb = Process.GetCurrentProcess().WorkingSet64 / 1048576.0;

        Assert.NotNull(verified);
        Assert.Equal(packCount, verified!.Packs.Count);
        Assert.Equal(packCount * avgPackItems, verified.Packs.Sum(p => p.Items.Count));

        // Tail = 100,000 - 781*128 = 32 entries.
        var tail = totalEntries - packCount * avgPackItems;
        // Cold restore request breakdown (estimate):
        // 1 marker + 1 list manifests + 1 manifest + 1 list bootstrap + 1 head + 781 packs + 1 base + 32 tail
        var estRestoreReq = 1 + 1 + 1 + 1 + 1 + packCount + 1 + tail;

        // Also estimate maintenance cumulative index upload/readback cost across 781 generations:
        // Triangular sum ~ (781 / 2) * headBytes.LongLength * 2 (PUT + read-back).
        var estCumMaintenanceIdxBytes = (long)(packCount / 2.0 * headBytes.LongLength * 2);

        var result = new
        {
            measurementType = "codec-measured + restore-estimated",
            totalEntries,
            thresholdAndItemsPerPack = avgPackItems,
            packCount,
            coveredEntries = packCount * avgPackItems,
            tailEntries = tail,
            headBytes = headBytes.LongLength,
            headMB = Math.Round(headBytes.LongLength / 1048576.0, 2),
            serializeAndSignMs = Math.Round(swSer.Elapsed.TotalMilliseconds, 1),
            verifyMs = Math.Round(swVer.Elapsed.TotalMilliseconds, 1),
            deltaManagedHeapMB = Math.Round((GC.GetTotalMemory(false) - beforeMem) / 1048576.0, 2),
            processWorkingSetMB = Math.Round(workingSetMb, 1),
            estimatedColdRestoreRequests = estRestoreReq,
            estimatedBudgetWaitMin = estRestoreReq > 500 ? 30.0 : 0.0,
            estimatedCumIndexMaintenanceBytesGB = Math.Round(estCumMaintenanceIdxBytes / (1024.0 * 1024.0 * 1024.0), 2),
            notes = "Index size, serialize/HMAC/verify timing are directly measured with the real codec. Restore request count and cumulative index maintenance traffic are arithmetic estimates for natural growth at threshold=128.",
        };

        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(ArtifactsDir(), "scale-100k-index-codec.json"), json);
        output.WriteLine(json);
    }
}
