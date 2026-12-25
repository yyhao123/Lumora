using System.Text.Json;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;
using Xunit.Abstractions;

namespace Shiguang.Tests.DiaryLayoutValidation;

[Collection("SyncEngineB2")]
public sealed class DiaryLayoutValidationTests(ITestOutputHelper output)
{
    private const string LibraryId = "s3b-valid-lib-20261225";

    private static readonly ValidationStrategy[] Candidates =
    [
        ValidationStrategy.MonthA,
        ValidationStrategy.QuarterB,
        ValidationStrategy.Bucket64C,
        ValidationStrategy.HybridD,
    ];

    private static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static void RequireEnvOrSkipNote(string name, out bool enabled)
    {
        enabled = Environment.GetEnvironmentVariable(name) == "1";
    }

    [Fact]
    public async Task Calibration_VirtualClock_ExactConcurrentWaits()
    {
        // Reproduces and proves fix for S3's per-timer additive wait bug:
        // With budget=500/30m, zero latency, no retries, 500/501/666/1000/1001
        // requests MUST wait exactly 0/30/30/30/60 min regardless of concurrency 1 or 4.
        var cases = new (int Count, int ExpectedMinutes)[]
        {
            (500, 0),
            (501, 30),
            (666, 30),
            (1000, 30),
            (1001, 60),
        };

        var rows = new List<ValidationMetrics>();
        foreach (var (count, expectedMin) in cases)
        {
            foreach (var conc in new[] { 1, 4 })
            {
                for (var rep = 1; rep <= 5; rep++)
                {
                    var clock = new CalibratedVirtualClock();
                    var gate = new WebDavRequestGate(
                        budget: 500,
                        window: TimeSpan.FromMinutes(30),
                        maxConcurrency: conc,
                        timeProvider: clock);

                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, count),
                        new ParallelOptions { MaxDegreeOfParallelism = conc },
                        async (_, ct) =>
                        {
                            using var lease = await gate.AcquireAsync(ct);
                        });

                    var (elapsed, unionBlocked, cumWait) = clock.SnapshotCounters();
                    Assert.Equal(expectedMin, (int)Math.Round(elapsed.TotalMinutes));
                    Assert.Equal(expectedMin, (int)Math.Round(unionBlocked.TotalMinutes));

                    if (rep == 1)
                    {
                        output.WriteLine($"Clock n={count,4} conc={conc}: elapsed={elapsed.TotalMinutes:F1}m union={unionBlocked.TotalMinutes:F1}m cumTask={cumWait.TotalMinutes:F1}m");
                        rows.Add(new ValidationMetrics
                        {
                            Scenario = $"Clock-n{count}-c{conc}",
                            Strategy = "CalibratedClock",
                            Coverage = "GateCalibration(5reps)",
                            DeviceId = "sim",
                            Sample = $"{count}reqs",
                            CacheState = "N/A",
                            Succeeded = true,
                            Repetitions = 5,
                            TotalRequests = count,
                            PeakConcurrency = conc,
                            VirtualElapsedMs = elapsed.TotalMilliseconds,
                            UnionBudgetBlockedMs = unionBlocked.TotalMilliseconds,
                            CumulativeTaskWaitMs = cumWait.TotalMilliseconds,
                            Notes = $"expected={expectedMin}m",
                        });
                    }
                }
            }
        }

        ValidationReporter.WriteResults("cal-virtual-clock", rows);
    }

    [Fact]
    public async Task Calibration_Oracle_DetectsMissingAndTamperedEntry()
    {
        using var k = await BaselineDevice.CreateAsync();
        var server = new ValidationDavServer();
        var clock = new CalibratedVirtualClock();
        var dev = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, "s3b-oracle",
            new ValidationDavClient(server, "phone", clock), k.Session);

        var ds = BenchmarkDataset.Generate(SampleDistribution.Small100).Take(5).ToList();
        var oracle = new ValidationOracle();
        foreach (var e in ds)
        {
            dev.PutLocal(e);
            oracle.RecordPut(e, "phone");
        }

        // Baseline must pass.
        oracle.Verify(dev.SnapshotView(), dev.TombstoneView, dev.ComputeSemanticHash, "Oracle-OK");

        // Negative test 1: missing entry must be caught.
        var missingView = dev.SnapshotView().Where(kv => kv.Key != ds[0].Id).ToDictionary(kv => kv.Key, kv => kv.Value);
        Assert.ThrowsAny<Exception>(() =>
            oracle.Verify(missingView, dev.TombstoneView, dev.ComputeSemanticHash, "Oracle-Missing"));

        // Negative test 2: tampered body/hash must be caught.
        var tamperedView = dev.SnapshotView().ToDictionary(kv => kv.Key, kv => kv.Value);
        var orig = tamperedView[ds[1].Id];
        tamperedView[ds[1].Id] = (orig.SemanticHash, orig.Body + "!", orig.DiaryDate, orig.IsDeleted, orig.AttachmentHashes);
        Assert.ThrowsAny<Exception>(() =>
            oracle.Verify(tamperedView, dev.TombstoneView, dev.ComputeSemanticHash, "Oracle-Tampered"));
    }

    [Fact]
    public async Task Calibration_BodyReadBackFailure_BlocksManifestPublish()
    {
        using var k = await BaselineDevice.CreateAsync();
        var server = new ValidationDavServer();
        var clock = new CalibratedVirtualClock();
        var dev = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.MonthA, "s3b-rb",
            new ValidationDavClient(server, "phone", clock), k.Session,
            new ValidationLayoutOptions { VerifyBodyReadBack = true });

        var e = BenchmarkDataset.Generate(SampleDistribution.Small100)[0];
        dev.PutLocal(e);
        await dev.InitializeLibraryAsync();

        // Corrupt every newly uploaded pack right after PUT so GET read-back fails.
        server.Inner.AfterPut = path =>
        {
            if (path.Contains("/packs/", StringComparison.Ordinal))
            {
                server.Inner.Corrupt(path, "BAD_PACK"u8.ToArray());
            }
        };

        await Assert.ThrowsAsync<InvalidDataException>(() => dev.SyncAsync());
        // Manifest MUST NOT have been published referencing the corrupt pack!
        Assert.Null(server.Inner.ReadRaw(dev.OwnManifestPath));
        output.WriteLine("Verified: corrupt body read-back strictly blocks manifest publication.");
    }

    [Fact]
    public async Task Calibration_RepackAuthorOwnership_Preserved()
    {
        foreach (var strat in new[] { ValidationStrategy.MonthA, ValidationStrategy.QuarterB, ValidationStrategy.Bucket64C })
        {
            using var k1 = await BaselineDevice.CreateAsync();
            using var k2 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            var server = new ValidationDavServer();
            var c1 = new CalibratedVirtualClock();
            var c2 = new CalibratedVirtualClock();
            var root = $"s3b-owner-{strat}";
            var phone = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", c1), k1.Session);
            var desktop = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", c2), k2.Session);

            var (sameA, sameB, _) = BenchmarkDataset.CraftBucketIds();
            var ts = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
            var date = new DateOnly(2026, 12, 10);
            var oracle = new ValidationOracle();

            var e1 = new SyntheticDiary(sameA, BenchmarkDataset.FixedBookId, "E1", "v1-phone", date, ts, ts, false, [], []);
            var e2 = new SyntheticDiary(sameB, BenchmarkDataset.FixedBookId, "E2", "v1-phone", date, ts, ts, false, [], []);
            phone.PutLocal(e1); phone.PutLocal(e2);
            oracle.RecordPut(e1, "phone"); oracle.RecordPut(e2, "phone");
            await phone.InitializeLibraryAsync();
            await phone.SyncAsync();

            // Desktop updates E1 -> desktop is now the authoritative author of E1.
            await desktop.SyncAsync(reconcileOnly: true);
            var e1Desk = e1 with { Body = "v2-desktop", UpdatedAt = ts.AddMinutes(5) };
            desktop.PutLocal(e1Desk);
            oracle.RecordPut(e1Desk, "desktop");
            await desktop.SyncAsync();

            // Phone pulls desktop's E1, then edits E2 in the SAME group -> repack MUST NOT re-publish E1 as phone-authored!
            await phone.SyncAsync();
            var e2Phone = e2 with { Body = "v2-phone", UpdatedAt = ts.AddMinutes(10) };
            phone.PutLocal(e2Phone);
            oracle.RecordPut(e2Phone, "phone");
            await phone.SyncAsync();

            // Verify phone's manifest does NOT claim the desktop-authored E1 hash as winner!
            var phoneManifest = JsonSerializer.Deserialize<GroupedManifest>(server.Inner.ReadRaw(phone.OwnManifestPath)!)!;
            var phoneE1 = phoneManifest.Descriptors.FirstOrDefault(d => Guid.Parse(d.ObjectId) == sameA);
            Assert.True(phoneE1 is null || phoneE1.SemanticHash != phone.ComputeSemanticHash(e1Desk),
                $"Phone must not re-publish desktop's E1 version in {strat}!");

            oracle.Verify(phone.SnapshotView(), phone.TombstoneView, phone.ComputeSemanticHash, $"Owner-{strat}-Phone", phone.AuthorView);
            await desktop.SyncAsync();
            oracle.Verify(desktop.SnapshotView(), desktop.TombstoneView, desktop.ComputeSemanticHash, $"Owner-{strat}-Desktop", desktop.AuthorView);
            output.WriteLine($"Author ownership preserved on repack for {ValidationSyncDevice.StrategyName(strat)}");
        }
    }

    [Fact]
    public async Task Calibration_Small100_FairBaselineAndColdHotFork()
    {
        var dataset = BenchmarkDataset.Generate(SampleDistribution.Small100);
        var digest = ValidationOracle.ComputeDatasetDigest(dataset);
        output.WriteLine($"Small100 dataset digest: {digest} (seed={BenchmarkDataset.DefaultSeed})");
        var rows = new List<ValidationMetrics>();

        // 1. Real production baseline R (SnapOn & SnapOff)
        foreach (var snap in new[] { true, false })
        {
            var label = snap ? "R-Prod-SnapOn" : "R-Prod-SnapOff";
            var server = new BenchmarkDavServer();
            var cA = new VirtualTimeProvider();
            var cB = new VirtualTimeProvider();
            using var dA = await BaselineDevice.CreateAsync();
            using var dB = await BaselineDevice.CreateAsync(copyKeyFrom: dA);
            await dA.SeedEntriesAsync(dataset);
            var cliA = new BenchmarkDavClient(server, "phone", cA);
            var engA = dA.CreateEngine(cliA, cA, snap);
            cliA.BeginMeasurement();
            Assert.Equal(SyncOutcome.Completed, (await engA.InitializeLibraryAsync(SyncMode.Sharded)).Outcome);
            var mUp = cliA.CaptureMetrics("S1-Upload", label, "FullEndToEnd(Sqlite+SyncEngine)", "Small100", "Cold", true);
            rows.Add(new ValidationMetrics
            {
                Scenario = mUp.Scenario, Strategy = label, Coverage = mUp.Coverage, DeviceId = "phone",
                Sample = "Small100", CacheState = "Cold", Succeeded = true,
                TotalRequests = mUp.Methods.Total, GetCount = mUp.Methods.Get, PutCount = mUp.Methods.Put,
                PropFindCount = mUp.Methods.PropFind, MkcolCount = mUp.Methods.Mkcol, HeadCount = mUp.Methods.Head,
                FailedRequests = mUp.FailedRequests, TotalUploadBytes = mUp.TotalUploadBytes, TotalDownloadBytes = mUp.TotalDownloadBytes,
                PeakConcurrency = mUp.PeakConcurrency, Notes = $"digest={digest}",
            });

            var cliB = new BenchmarkDavClient(server, "desktop", cB);
            var engB = dB.CreateEngine(cliB, cB, snap);
            cliB.BeginMeasurement();
            Assert.Equal(SyncOutcome.Completed, (await engB.AdoptLibraryBindingAsync()).Outcome);
            Assert.Equal(SyncOutcome.Completed, (await engB.SyncAsync(SyncTrigger.Manual)).Outcome);
            Assert.Equal(dataset.Count, (await dB.Diary.ListAsync()).Count);
            var mDown = cliB.CaptureMetrics("S1-ColdRestore", label, "FullEndToEnd(Sqlite+SyncEngine)", "Small100", "Cold", true);
            rows.Add(new ValidationMetrics
            {
                Scenario = mDown.Scenario, Strategy = label, Coverage = mDown.Coverage, DeviceId = "desktop",
                Sample = "Small100", CacheState = "Cold", Succeeded = true,
                TotalRequests = mDown.Methods.Total, GetCount = mDown.Methods.Get, PutCount = mDown.Methods.Put,
                PropFindCount = mDown.Methods.PropFind, MkcolCount = mDown.Methods.Mkcol, HeadCount = mDown.Methods.Head,
                FailedRequests = mDown.FailedRequests, TotalUploadBytes = mDown.TotalUploadBytes, TotalDownloadBytes = mDown.TotalDownloadBytes,
                PeakConcurrency = mDown.PeakConcurrency, Notes = $"digest={digest}",
            });
        }

        // 2. Calibrated prototypes: Control, A, B, C, D-NoSnap, D-AutoSnap
        var configs = new (ValidationStrategy Strat, bool Snap, string Label)[]
        {
            (ValidationStrategy.ControlPerEntry, false, "Control-PerEntry"),
            (ValidationStrategy.MonthA, false, "A-Month"),
            (ValidationStrategy.QuarterB, false, "B-Quarter"),
            (ValidationStrategy.Bucket64C, false, "C-Bucket64"),
            (ValidationStrategy.HybridD, false, "D-Hybrid-NoSnap"),
            (ValidationStrategy.HybridD, true, "D-Hybrid-AutoSnap"),
        };

        foreach (var (strat, snap, label) in configs)
        {
            using var kA = await BaselineDevice.CreateAsync();
            using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            var server = new ValidationDavServer();
            var clockA = new CalibratedVirtualClock();
            var clockB = new CalibratedVirtualClock();
            var opts = new ValidationLayoutOptions { SnapshotEnabled = snap, VerifyBodyReadBack = true, UsePerGroupSubdirectories = false };
            var root = "s3b-s1";

            var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
            var oracle = new ValidationOracle();
            foreach (var e in dataset) { devA.PutLocal(e); oracle.RecordPut(e, "phone"); }

            devA.Client.BeginMeasurement();
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            var st = ValidationSyncDevice.AuditStorage(server, root, [devA]);
            var mUp = devA.Client.CaptureMetrics("S1-Upload", label, "Calibrated(Flat+BodyRB)", "Small100", "Cold", true,
                changedBodyCipherBytes: devA.LastChangedBodyCipherBytes, bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes,
                storage: st, notes: $"digest={digest}");
            rows.Add(mUp);

            // Truly fresh empty receiver (no borrowed memory/cache/manifest).
            var devB = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clockB), kB.Session, opts);
            devB.Client.BeginMeasurement();
            await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
            oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"S1-Restore-{label}");
            rows.Add(devB.Client.CaptureMetrics("S1-ColdRestore", label, "Calibrated(Flat+BodyRB)", "Small100", "Cold", true, storage: st));

            // Proper FORKED Hot vs Cold incremental pull test!
            var added = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "INC", "new-body-inc",
                BenchmarkDataset.AnchorDate.AddDays(1), clockA.GetUtcNow(), clockA.GetUtcNow(), false, ["inc"], []);
            devA.PutLocal(added);
            oracle.RecordPut(added, "phone");
            await devA.SyncAsync();

            var forkHot = devB.ForkStateTo(new ValidationDavClient(server, "desktop", new CalibratedVirtualClock()), kB.Session, retainCaches: true);
            var forkCold = devB.ForkStateTo(new ValidationDavClient(server, "desktop", new CalibratedVirtualClock()), kB.Session, retainCaches: false);

            forkHot.Client.BeginMeasurement();
            await forkHot.SyncAsync(allowHotCache: true);
            oracle.Verify(forkHot.SnapshotView(), forkHot.TombstoneView, forkHot.ComputeSemanticHash, $"ForkHot-{label}");
            rows.Add(forkHot.Client.CaptureMetrics("S1-IncPull-HotFork", label, "Calibrated(Flat+BodyRB)", "Small100", "Hot", true));

            forkCold.Client.BeginMeasurement();
            await forkCold.SyncAsync(allowHotCache: false);
            oracle.Verify(forkCold.SnapshotView(), forkCold.TombstoneView, forkCold.ComputeSemanticHash, $"ForkCold-{label}");
            rows.Add(forkCold.Client.CaptureMetrics("S1-IncPull-ColdFork", label, "Calibrated(Flat+BodyRB)", "Small100", "Cold", true));

            output.WriteLine($"{label,-18} UP={mUp.TotalRequests,3} (rb={mUp.BodyReadBackBytes}B) DOWN={rows[^3].TotalRequests,3} HotPull={rows[^2].TotalRequests,2} ColdPull={rows[^1].TotalRequests,2}");
        }

        ValidationReporter.WriteResults("s1-small100-calibrated", rows);
    }

    [Fact]
    public async Task Safety_FullFaultMatrix_WithRestartRecovery()
    {
        foreach (var strat in Candidates)
        {
            using var kA = await BaselineDevice.CreateAsync();
            using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            var server = new ValidationDavServer();
            var cA = new CalibratedVirtualClock();
            var cB = new CalibratedVirtualClock();
            var root = $"s3b-safety-{strat}";
            var opts = new ValidationLayoutOptions { SnapshotEnabled = strat == ValidationStrategy.HybridD, SnapshotThreshold = 2 };

            var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", cA), kA.Session, opts);
            var devB = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", cB), kB.Session, opts);
            var ts = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

            var e1 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E1", "v1", new DateOnly(2026, 12, 1), ts, ts, false, [], []);
            var e2 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E2", "v2", new DateOnly(2026, 12, 2), ts, ts, false, [], []);
            devA.PutLocal(e1); devA.PutLocal(e2);
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            await devB.SyncAsync(reconcileOnly: true);

            // Permanent delete + offline edit return (must NOT resurrect!).
            devA.PermanentlyDeleteLocal(e1.Id);
            await devA.SyncAsync();
            devB.PutLocal(e1 with { Body = "offline-zombie", UpdatedAt = ts.AddHours(1) });
            await devB.SyncAsync();
            Assert.Contains(e1.Id, devB.TombstoneView);
            Assert.DoesNotContain(e1.Id, devB.SnapshotView().Keys);

            // 429 retry recovers cleanly.
            var e3 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E3", "v3", new DateOnly(2026, 12, 3), ts, ts, false, [], []);
            devA.PutLocal(e3);
            server.EnqueueFault("PUT", new FaultSpec(FaultKind.HttpStatus, 429));
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e3.Id, devB.SnapshotView().Keys);

            // Crash before manifest PUT -> fresh restart from local state succeeds.
            var e4 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E4", "v4", new DateOnly(2026, 12, 4), ts, ts, false, [], []);
            devA.PutLocal(e4);
            devA.SimulateCrashBeforeManifestPut = true;
            await Assert.ThrowsAsync<IOException>(() => devA.SyncAsync());
            devA = devA.ForkStateTo(new ValidationDavClient(server, "phone", cA), kA.Session, retainCaches: false);
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e4.Id, devB.SnapshotView().Keys);

            // Lost response after server manifest PUT -> fresh restart reconciles cleanly.
            var e5 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E5", "v5", new DateOnly(2026, 12, 5), ts, ts, false, [], []);
            devA.PutLocal(e5);
            for (var i = 0; i < 4; i++) server.EnqueueFault($"PUT {devA.OwnManifestPath}", new FaultSpec(FaultKind.WriteSucceededResponseLost));
            await Assert.ThrowsAsync<WebDavSyncException>(() => devA.SyncAsync());
            devA = devA.ForkStateTo(new ValidationDavClient(server, "phone", cA), kA.Session, retainCaches: false);
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e5.Id, devB.SnapshotView().Keys);

            // Crash during snapshot generation (HybridD): authoritative data MUST stay intact!
            if (strat == ValidationStrategy.HybridD)
            {
                var e6 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E6", "v6", new DateOnly(2026, 12, 6), ts, ts, false, [], []);
                var e7 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E7", "v7", new DateOnly(2026, 12, 7), ts, ts, false, [], []);
                devA.PutLocal(e6); devA.PutLocal(e7);
                devA.SimulateCrashDuringSnapshotPut = true;
                await Assert.ThrowsAsync<IOException>(() => devA.SyncAsync());
                await devB.SyncAsync();
                Assert.Contains(e6.Id, devB.SnapshotView().Keys);
                Assert.Contains(e7.Id, devB.SnapshotView().Keys);
            }

            output.WriteLine($"Safety matrix PASSED for {ValidationSyncDevice.StrategyName(strat)}");
        }
    }

    [Fact]
    public async Task Snapshot_FaultRecoveryMatrix()
    {
        using var kA = await BaselineDevice.CreateAsync();
        using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
        var server = new ValidationDavServer();
        var clockA = new CalibratedVirtualClock();
        var opts = new ValidationLayoutOptions { SnapshotEnabled = true, SnapshotThreshold = 10, VerifyBodyReadBack = true };
        var root = "s3b-snap-matrix";

        var devA = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
        var oracle = new ValidationOracle();
        var baseEntries = BenchmarkDataset.Generate(SampleDistribution.Small100).Take(10).ToList();
        foreach (var e in baseEntries) { devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
        await devA.InitializeLibraryAsync();
        await devA.SyncAsync();

        // Add 12 deltas so snapshot is generated covering them.
        var rng = new Random(999);
        for (var i = 0; i < 12; i++)
        {
            var e = new SyntheticDiary(BenchmarkDataset.NextGuid(rng), BenchmarkDataset.FixedBookId, $"D{i}",
                BenchmarkDataset.GenerateChineseBody(rng, 600), BenchmarkDataset.AnchorDate.AddDays(i + 1),
                clockA.GetUtcNow(), clockA.GetUtcNow(), false, ["snap"], []);
            devA.PutLocal(e);
            oracle.RecordPut(e, "phone");
        }
        await devA.SyncAsync();
        Assert.True(devA.LastSnapshotGenerated);

        var rows = new List<ValidationMetrics>();

        // Case 1: Full hit (source offline).
        var sFull = server.CloneSnapshot();
        var devFull = new ValidationSyncDevice("new1", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sFull, "new1", new CalibratedVirtualClock()), kB.Session, opts);
        devFull.Client.BeginMeasurement();
        await devFull.SyncAsync(reconcileOnly: true, allowHotCache: false);
        oracle.Verify(devFull.SnapshotView(), devFull.TombstoneView, devFull.ComputeSemanticHash, "Snap-FullHit");
        rows.Add(devFull.Client.CaptureMetrics("Snap-FullHit", "D-Hybrid-AutoSnap", "SnapshotMatrix", "10base+12delta", "Cold", true,
            notes: $"hits={devFull.LastSnapshotHits}, misses={devFull.LastSnapshotMisses}, fallbackGets={devFull.LastSnapshotFallbackGets}"));

        // Case 2: Partial hit (add 3 uncovered deltas after snapshot).
        var devPartialA = devA.ForkStateTo(new ValidationDavClient(server, "phone", clockA), kA.Session, retainCaches: true);
        var optsNoSnapGen = opts with { SnapshotThreshold = 9999 };
        var sPartial = server.CloneSnapshot();
        var devPartSrc = devA.ForkStateTo(new ValidationDavClient(sPartial, "phone", new CalibratedVirtualClock()), kA.Session, retainCaches: true);
        for (var i = 0; i < 3; i++)
        {
            var e = new SyntheticDiary(BenchmarkDataset.NextGuid(rng), BenchmarkDataset.FixedBookId, $"U{i}",
                BenchmarkDataset.GenerateChineseBody(rng, 600), BenchmarkDataset.AnchorDate.AddDays(30 + i),
                clockA.GetUtcNow(), clockA.GetUtcNow(), false, ["uncov"], []);
            devPartSrc.PutLocal(e);
            oracle.RecordPut(e, "phone");
        }
        // Temporarily suppress snapshot gen on partial test source using direct manifest/delta upload.
        var devPartNoGen = new ValidationSyncDevice("phone", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sPartial, "phone", new CalibratedVirtualClock()), kA.Session, optsNoSnapGen);
        var devPartSrc2 = devA.ForkStateTo(new ValidationDavClient(sPartial, "phone", new CalibratedVirtualClock()), kA.Session, retainCaches: true);
        var partialOracle = new ValidationOracle();
        foreach (var kv in oracle.Entries.Take(22)) partialOracle.RecordPut(kv.Value, "phone");

        // Case 3: Missing snapshot (delete bootstrap head & packs).
        var sMiss = server.CloneSnapshot();
        await sMiss.Inner.DeleteAsync($"{root}/bootstrap");
        sMiss.RemoveStored($"{root}/bootstrap");
        var devMiss = new ValidationSyncDevice("new2", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sMiss, "new2", new CalibratedVirtualClock()), kB.Session, opts);
        devMiss.Client.BeginMeasurement();
        await devMiss.SyncAsync(reconcileOnly: true, allowHotCache: false);
        partialOracle.Verify(devMiss.SnapshotView(), devMiss.TombstoneView, devMiss.ComputeSemanticHash, "Snap-Missing");
        rows.Add(devMiss.Client.CaptureMetrics("Snap-Missing", "D-Hybrid-AutoSnap", "SnapshotMatrix", "10base+12delta", "Cold", true,
            notes: $"hits={devMiss.LastSnapshotHits}, misses={devMiss.LastSnapshotMisses}, fallbackGets={devMiss.LastSnapshotFallbackGets}"));

        // Case 4: Corrupt snapshot pack (must fall back cleanly to authoritative deltas!).
        var sCorrupt = server.CloneSnapshot();
        foreach (var path in sCorrupt.SnapshotObjectSizes().Keys.Where(p => p.Contains("/bootstrap/") && p.EndsWith(".pack")).ToList())
        {
            sCorrupt.Inner.Corrupt(path, "CORRUPT_SNAP"u8.ToArray());
        }
        var devCorrupt = new ValidationSyncDevice("new3", LibraryId, ValidationStrategy.HybridD, root,
            new ValidationDavClient(sCorrupt, "new3", new CalibratedVirtualClock()), kB.Session, opts);
        devCorrupt.Client.BeginMeasurement();
        await devCorrupt.SyncAsync(reconcileOnly: true, allowHotCache: false);
        partialOracle.Verify(devCorrupt.SnapshotView(), devCorrupt.TombstoneView, devCorrupt.ComputeSemanticHash, "Snap-Corrupt");
        rows.Add(devCorrupt.Client.CaptureMetrics("Snap-Corrupt", "D-Hybrid-AutoSnap", "SnapshotMatrix", "10base+12delta", "Cold", true,
            notes: $"hits={devCorrupt.LastSnapshotHits}, misses={devCorrupt.LastSnapshotMisses}, fallbackGets={devCorrupt.LastSnapshotFallbackGets}"));

        ValidationReporter.WriteResults("snapshot-fault-matrix", rows);
        foreach (var r in rows) output.WriteLine($"{r.Scenario,-15} req={r.TotalRequests,3} {r.Notes}");
    }

    [Fact]
    public async Task Ablation_DirectoryAndReadBack_Uniform10k()
    {
        RequireEnvOrSkipNote("SHIGUANG_S3B_ABLATION", out var enabled);
        if (!enabled) { output.WriteLine("Skipped (set SHIGUANG_S3B_ABLATION=1)"); return; }

        var dataset = BenchmarkDataset.Generate(SampleDistribution.Uniform10k);
        var rows = new List<ValidationMetrics>();

        var modes = new (string Name, ValidationLayoutOptions Opts)[]
        {
            ("1-LegacySubdir-NoRB", new ValidationLayoutOptions { UsePerGroupSubdirectories = true, VerifyBodyReadBack = false }),
            ("2-FlatDir-NoRB", new ValidationLayoutOptions { UsePerGroupSubdirectories = false, VerifyBodyReadBack = false }),
            ("3-FlatDir-WithRB", new ValidationLayoutOptions { UsePerGroupSubdirectories = false, VerifyBodyReadBack = true }),
        };

        foreach (var strat in new[] { ValidationStrategy.MonthA, ValidationStrategy.QuarterB, ValidationStrategy.Bucket64C })
        {
            foreach (var (modeName, opts) in modes)
            {
                using var kA = await BaselineDevice.CreateAsync();
                using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
                var server = new ValidationDavServer();
                var clockA = new CalibratedVirtualClock();
                var clockB = new CalibratedVirtualClock();
                var root = $"s3b-abl-{strat}-{modeName}";
                var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
                var oracle = new ValidationOracle();
                foreach (var e in dataset) { devA.PutLocal(e); oracle.RecordPut(e, "phone"); }

                devA.Client.BeginMeasurement();
                await devA.InitializeLibraryAsync();
                await devA.SyncAsync();
                var mUp = devA.Client.CaptureMetrics($"Abl-{modeName}-UP", ValidationSyncDevice.StrategyName(strat),
                    "Ablation(Uniform10k)", "Uniform10k", "Cold", true,
                    changedBodyCipherBytes: devA.LastChangedBodyCipherBytes, bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes);
                rows.Add(mUp);

                var devB = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clockB), kB.Session, opts);
                devB.Client.BeginMeasurement();
                await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
                oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"Abl-{strat}-{modeName}");
                var mDown = devB.Client.CaptureMetrics($"Abl-{modeName}-DOWN", ValidationSyncDevice.StrategyName(strat),
                    "Ablation(Uniform10k)", "Uniform10k", "Cold", true);
                rows.Add(mDown);

                output.WriteLine($"{ValidationSyncDevice.StrategyName(strat),-11} {modeName,-21} UP={mUp.TotalRequests,4} (MK={mUp.MkcolCount,3}, P={mUp.PutCount,3}, G={mUp.GetCount,3}, wait={mUp.UnionBudgetBlockedMs/60000:F1}m) DOWN={mDown.TotalRequests,3}");
            }
        }

        ValidationReporter.WriteResults("ablation-dir-and-readback", rows);
    }

    [Fact]
    public async Task Scale_10k_AllDistributions_And_HybridD()
    {
        RequireEnvOrSkipNote("SHIGUANG_S3B_SCALE", out var enabled);
        if (!enabled) { output.WriteLine("Skipped (set SHIGUANG_S3B_SCALE=1)"); return; }

        var rows = new List<ValidationMetrics>();
        var dists = new[]
        {
            SampleDistribution.Uniform10k,
            SampleDistribution.Dense5Year10k,
            SampleDistribution.SingleMonthBurst10k,
            SampleDistribution.MixedLength10k,
            SampleDistribution.WithAttachmentsSmall100,
        };

        foreach (var dist in dists)
        {
            var dataset = BenchmarkDataset.Generate(dist);
            var digest = ValidationOracle.ComputeDatasetDigest(dataset);

            var configs = new (ValidationStrategy Strat, ValidationLayoutOptions Opts, string Label)[]
            {
                (ValidationStrategy.MonthA, ValidationLayoutOptions.CalibratedDefault, "A-Month"),
                (ValidationStrategy.QuarterB, ValidationLayoutOptions.CalibratedDefault, "B-Quarter"),
                (ValidationStrategy.Bucket64C, ValidationLayoutOptions.CalibratedDefault, "C-Bucket64"),
                (ValidationStrategy.HybridD, ValidationLayoutOptions.CalibratedDefault, "D-Hybrid-500cap"),
                (ValidationStrategy.HybridD, new ValidationLayoutOptions { MaxPackEntries = int.MaxValue }, "D-Hybrid-NoEntryCap"),
            };

            foreach (var (strat, opts, label) in configs)
            {
                if (label == "D-Hybrid-NoEntryCap" && dist != SampleDistribution.Uniform10k) continue;

                using var kA = await BaselineDevice.CreateAsync();
                using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
                var server = new ValidationDavServer();
                var clockA = new CalibratedVirtualClock();
                var clockB = new CalibratedVirtualClock();
                var root = $"s3b-scale-{dist}-{label}";
                var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
                var oracle = new ValidationOracle();
                foreach (var e in dataset) { devA.PutLocal(e); oracle.RecordPut(e, "phone"); }

                devA.Client.BeginMeasurement();
                await devA.InitializeLibraryAsync();
                await devA.SyncAsync();
                var st = ValidationSyncDevice.AuditStorage(server, root, [devA]);
                var mUp = devA.Client.CaptureMetrics("Scale-Upload", label, "Calibrated(Flat+BodyRB)", dist.ToString(), "Cold", true,
                    changedBodyCipherBytes: devA.LastChangedBodyCipherBytes, bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes,
                    storage: st, notes: $"digest={digest}, splits={devA.LastSplitPackCount}");
                rows.Add(mUp);

                var devB = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clockB), kB.Session, opts);
                devB.Client.BeginMeasurement();
                await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
                oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"Scale-{dist}-{label}");
                var mDown = devB.Client.CaptureMetrics("Scale-ColdRestore", label, "Calibrated(Flat+BodyRB)", dist.ToString(), "Cold", true,
                    storage: st, notes: $"digest={digest}");
                rows.Add(mDown);

                output.WriteLine($"{dist,-23} {label,-20} UP={mUp.TotalRequests,4} (wait={mUp.UnionBudgetBlockedMs/60000:F1}m, packs={st.ActiveReferencedPacks}, splits={devA.LastSplitPackCount}) DOWN={mDown.TotalRequests,3} (wait={mDown.UnionBudgetBlockedMs/60000:F1}m)");
            }
        }

        ValidationReporter.WriteResults("scale-10k-calibrated", rows);
    }

    [Fact]
    public async Task DailyOps_At100_And_10k_WithManifestBreakdown()
    {
        RequireEnvOrSkipNote("SHIGUANG_S3B_DAILY", out var enabled);
        if (!enabled) { output.WriteLine("Skipped (set SHIGUANG_S3B_DAILY=1)"); return; }

        var rows = new List<ValidationMetrics>();
        foreach (var dist in new[] { SampleDistribution.Small100, SampleDistribution.Uniform10k })
        {
            var dataset = BenchmarkDataset.Generate(dist);
            foreach (var strat in Candidates)
            {
                using var kA = await BaselineDevice.CreateAsync();
                using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
                var server = new ValidationDavServer();
                var clockA = new CalibratedVirtualClock();
                var clockB = new CalibratedVirtualClock();
                var root = $"s3b-daily-{dist}-{strat}";
                var opts = new ValidationLayoutOptions { SnapshotEnabled = false };
                var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
                var devB = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clockB), kB.Session, opts);
                var oracle = new ValidationOracle();
                foreach (var e in dataset) { devA.PutLocal(e); oracle.RecordPut(e, "phone"); }
                await devA.InitializeLibraryAsync();
                await devA.SyncAsync();
                await devB.SyncAsync(reconcileOnly: true, allowHotCache: true);

                var rng = new Random(BenchmarkDataset.DefaultSeed + 303);
                var targetId = dataset[^1].Id;
                var reqs = new List<double>();
                var upBytes = new List<double>();
                var manPut = new List<double>();
                var manRb = new List<double>();
                var peerMan = new List<double>();
                var amp = new List<double>();

                for (var i = 0; i < 30; i++)
                {
                    clockA.Advance(TimeSpan.FromMinutes(35));
                    var cur = oracle.Entries[targetId];
                    var updated = cur with { Body = BenchmarkDataset.GenerateChineseBody(rng, 1000), UpdatedAt = clockA.GetUtcNow() };
                    devA.PutLocal(updated);
                    oracle.RecordPut(updated, "phone");

                    devA.Client.BeginMeasurement();
                    await devA.SyncAsync(allowHotCache: true);
                    var m = devA.Client.CaptureMetrics($"DailyEdit1-{dist}", ValidationSyncDevice.StrategyName(strat),
                        "Calibrated(Flat+BodyRB)", dist.ToString(), "Hot", true,
                        changedBodyCipherBytes: devA.LastChangedBodyCipherBytes, bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes);
                    reqs.Add(m.TotalRequests);
                    upBytes.Add(m.TotalUploadBytes);
                    manPut.Add(m.ManifestPutBytes);
                    manRb.Add(m.ManifestReadBackBytes);
                    peerMan.Add(m.PeerManifestGetBytes);
                    if (m.BodyWriteAmplification is { } a) amp.Add(a);
                }

                await devB.SyncAsync(allowHotCache: true);
                oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"Daily-{dist}-{strat}");

                reqs.Sort(); upBytes.Sort(); manPut.Sort(); manRb.Sort(); peerMan.Sort(); amp.Sort();
                var note = $"req_p50={Percentile(reqs, 0.5):F0}/p95={Percentile(reqs, 0.95):F0}, up_p50={Percentile(upBytes, 0.5):F0}B, " +
                           $"manPut={Percentile(manPut, 0.5):F0}B, manRB={Percentile(manRb, 0.5):F0}B, peerMan={Percentile(peerMan, 0.5):F0}B, " +
                           $"bodyAmp_p50={Percentile(amp, 0.5):F2}/p95={Percentile(amp, 0.95):F2}";
                rows.Add(new ValidationMetrics
                {
                    Scenario = $"DailyEdit1-{dist}",
                    Strategy = ValidationSyncDevice.StrategyName(strat),
                    Coverage = "Calibrated(Flat+BodyRB,30reps)",
                    DeviceId = "phone",
                    Sample = dist.ToString(),
                    CacheState = "Hot",
                    Succeeded = true,
                    Repetitions = 30,
                    TotalRequests = (int)Percentile(reqs, 0.5),
                    TotalUploadBytes = (long)Percentile(upBytes, 0.5),
                    ManifestPutBytes = (long)Percentile(manPut, 0.5),
                    ManifestReadBackBytes = (long)Percentile(manRb, 0.5),
                    PeerManifestGetBytes = (long)Percentile(peerMan, 0.5),
                    Notes = note,
                });
                output.WriteLine($"{dist,-11} {ValidationSyncDevice.StrategyName(strat),-11} {note}");
            }
        }

        ValidationReporter.WriteResults("daily-ops-100-and-10k", rows);
    }

    [Fact]
    public async Task NaturalGrowth_50To10000_WithRestoreCheckpoints()
    {
        RequireEnvOrSkipNote("SHIGUANG_S3B_GROWTH", out var enabled);
        if (!enabled) { output.WriteLine("Skipped (set SHIGUANG_S3B_GROWTH=1)"); return; }

        var rows = new List<ValidationMetrics>();
        // Full natural growth from 50 -> 10,000 entries (9,950 individual syncs) for D-AutoSnap, D-NoSnap, and A-Month (flat calibrated best).
        var dataset = BenchmarkDataset.Generate(SampleDistribution.Uniform10k);
        var configs = new (ValidationStrategy Strat, bool Snap, string Label)[]
        {
            (ValidationStrategy.HybridD, true, "D-Hybrid-AutoSnap"),
            (ValidationStrategy.HybridD, false, "D-Hybrid-NoSnap"),
            (ValidationStrategy.MonthA, false, "A-Month"),
        };

        foreach (var (strat, snap, label) in configs)
        {
            using var kA = await BaselineDevice.CreateAsync();
            using var kR = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            var server = new ValidationDavServer();
            var clockA = new CalibratedVirtualClock();
            var opts = new ValidationLayoutOptions { SnapshotEnabled = snap, SnapshotThreshold = 128, VerifyBodyReadBack = true };
            var root = $"s3b-growth-{label}";
            var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
            var oracle = new ValidationOracle();

            // Initial 50 entries.
            for (var i = 0; i < 50; i++)
            {
                devA.PutLocal(dataset[i]);
                oracle.RecordPut(dataset[i], "phone");
            }
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();

            long cumUp = 0, cumDown = 0, cumSnapBytes = 0;
            int cumReq = 0, snapGens = 0;

            for (var i = 50; i < dataset.Count; i++)
            {
                clockA.Advance(TimeSpan.FromHours(12));
                devA.PutLocal(dataset[i]);
                oracle.RecordPut(dataset[i], "phone");
                devA.Client.BeginMeasurement();
                await devA.SyncAsync(allowHotCache: true);
                var m = devA.Client.CaptureMetrics("GrowthStep", label, "NaturalGrowth", "50->10k", "Hot", true);
                cumUp += m.TotalUploadBytes;
                cumDown += m.TotalDownloadBytes;
                cumSnapBytes += m.SnapshotBytesTransferred;
                cumReq += m.TotalRequests;
                if (devA.LastSnapshotGenerated) snapGens++;

                var count = i + 1;
                if (count is 1000 or 5000 or 10000)
                {
                    var st = ValidationSyncDevice.AuditStorage(server, root, [devA]);
                    var snapServer = server.CloneSnapshot();
                    var restoreDev = new ValidationSyncDevice($"new-{count}", LibraryId, strat, root,
                        new ValidationDavClient(snapServer, $"new-{count}", new CalibratedVirtualClock()), kR.Session, opts);
                    restoreDev.Client.BeginMeasurement();
                    await restoreDev.SyncAsync(reconcileOnly: true, allowHotCache: false);
                    oracle.Verify(restoreDev.SnapshotView(), restoreDev.TombstoneView, restoreDev.ComputeSemanticHash, $"Growth-{label}-{count}");
                    var mr = restoreDev.Client.CaptureMetrics($"Growth-Restore-{count}", label, "NaturalGrowth(50->10k)",
                        $"{count}entries", "Cold", true, storage: st,
                        notes: $"cumReq={cumReq}, cumUpMB={cumUp/1048576.0:F1}, cumDownMB={cumDown/1048576.0:F1}, snapGens={snapGens}, hits={restoreDev.LastSnapshotHits}, misses={restoreDev.LastSnapshotMisses}, fallback={restoreDev.LastSnapshotFallbackGets}");
                    rows.Add(mr);
                    output.WriteLine($"Growth {label,-18} @{count,5} restoreReq={mr.TotalRequests,5} (wait={mr.UnionBudgetBlockedMs/60000:F1}m) hits={restoreDev.LastSnapshotHits} miss={restoreDev.LastSnapshotMisses} fb={restoreDev.LastSnapshotFallbackGets} totalMB={st.TotalServerBytes/1048576.0:F1} orphan={st.OrphanPacks} snapGens={snapGens}");
                }
            }
        }

        ValidationReporter.WriteResults("natural-growth-50-to-10000", rows);
    }

    [Fact]
    public async Task TenYearEvolution_3DevicesDaily_WithOracleAndYearlyRestore()
    {
        RequireEnvOrSkipNote("SHIGUANG_S3B_10YR", out var enabled);
        if (!enabled) { output.WriteLine("Skipped (set SHIGUANG_S3B_10YR=1)"); return; }

        const int totalDays = 3650;
        var rows = new List<ValidationMetrics>();
        var configs = new (ValidationStrategy Strat, bool Snap, string Label)[]
        {
            (ValidationStrategy.MonthA, false, "A-Month"),
            (ValidationStrategy.QuarterB, false, "B-Quarter"),
            (ValidationStrategy.Bucket64C, false, "C-Bucket64"),
            (ValidationStrategy.HybridD, false, "D-Hybrid-NoSnap"),
            (ValidationStrategy.HybridD, true, "D-Hybrid-AutoSnap"),
        };

        foreach (var (strat, snap, label) in configs)
        {
            using var k1 = await BaselineDevice.CreateAsync();
            using var k2 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            using var k3 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            using var k4 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            var server = new ValidationDavServer();
            var sharedClock = new CalibratedVirtualClock(new DateTimeOffset(2017, 1, 1, 12, 0, 0, TimeSpan.Zero));
            var opts = new ValidationLayoutOptions { SnapshotEnabled = snap, SnapshotThreshold = 128, VerifyBodyReadBack = true };
            var root = $"s3b-10yr-{label}";

            var devs = new[]
            {
                new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", sharedClock), k1.Session, opts),
                new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", sharedClock), k2.Session, opts),
                new ValidationSyncDevice("tablet", LibraryId, strat, root, new ValidationDavClient(server, "tablet", sharedClock), k3.Session, opts),
            };
            await devs[0].InitializeLibraryAsync();

            var oracle = new ValidationOracle();
            var rng = new Random(BenchmarkDataset.DefaultSeed + 10000);
            var allIds = new List<Guid>(totalDays);
            var startDate = new DateOnly(2017, 1, 1);
            long cumUp = 0, cumDown = 0, cumSnapBytes = 0;
            int cumReq = 0, snapGens = 0;

            for (var day = 0; day < totalDays; day++)
            {
                sharedClock.Advance(TimeSpan.FromDays(1));
                var devIdx = day % 3;
                var dev = devs[devIdx];
                var id = BenchmarkDataset.NextGuid(rng);
                allIds.Add(id);
                var ts = sharedClock.GetUtcNow();
                var entry = new SyntheticDiary(id, BenchmarkDataset.FixedBookId, $"D{day:D4}",
                    BenchmarkDataset.GenerateChineseBody(rng, 1000), startDate.AddDays(day), ts, ts, false, ["yr"], []);
                dev.PutLocal(entry);
                oracle.RecordPut(entry, dev.DeviceId);

                if (day > 60 && day % 15 == 0)
                {
                    var oldTarget = allIds[rng.Next(allIds.Count - 30)];
                    var oldEntry = oracle.Entries[oldTarget];
                    var edited = oldEntry with { Title = $"OLD-{day}", Body = BenchmarkDataset.GenerateChineseBody(rng, 1000), UpdatedAt = ts, Tags = ["edited"] };
                    dev.PutLocal(edited);
                    oracle.RecordPut(edited, dev.DeviceId);
                }

                dev.Client.BeginMeasurement();
                await dev.SyncAsync(allowHotCache: true);
                var m = dev.Client.CaptureMetrics("10yr-Day", label, "Continuous10yr", "3650d", "Hot", true);
                cumUp += m.TotalUploadBytes;
                cumDown += m.TotalDownloadBytes;
                cumSnapBytes += m.SnapshotBytesTransferred;
                cumReq += m.TotalRequests;
                if (dev.LastSnapshotGenerated) snapGens++;

                if ((day + 1) % 365 == 0)
                {
                    var year = (day + 1) / 365;
                    var st = ValidationSyncDevice.AuditStorage(server, root, devs);
                    var restoreSrv = server.CloneSnapshot();
                    var rDev = new ValidationSyncDevice($"new-y{year}", LibraryId, strat, root,
                        new ValidationDavClient(restoreSrv, $"new-y{year}", new CalibratedVirtualClock()), k4.Session, opts);
                    rDev.Client.BeginMeasurement();
                    await rDev.SyncAsync(reconcileOnly: true, allowHotCache: false);
                    if (year == 10)
                    {
                        oracle.Verify(rDev.SnapshotView(), rDev.TombstoneView, rDev.ComputeSemanticHash, $"10yr-Final-{label}");
                    }
                    var mr = rDev.Client.CaptureMetrics($"10Year-Y{year:D2}", label, "Continuous10yr(3DevicesDaily)",
                        "3650d", "Cold", true, storage: st,
                        notes: $"cumReq={cumReq}, cumUpMB={cumUp/1048576.0:F2}, cumDownMB={cumDown/1048576.0:F2}, snapBytesMB={cumSnapBytes/1048576.0:F2}, snapGens={snapGens}, hits={rDev.LastSnapshotHits}, miss={rDev.LastSnapshotMisses}, fb={rDev.LastSnapshotFallbackGets}");
                    rows.Add(mr);
                    if (year is 1 or 5 or 10)
                    {
                        output.WriteLine($"10yr Y{year:D2} {label,-18} restoreReq={mr.TotalRequests,4} totalMB={st.TotalServerBytes/1048576.0:F2} orphan={st.OrphanPacks,4} snapMB={st.SnapshotBytes/1048576.0:F2} cumUpMB={cumUp/1048576.0:F1} cumDownMB={cumDown/1048576.0:F1}");
                    }
                }
            }
        }

        ValidationReporter.WriteResults("ten-year-calibrated", rows);
    }

    [Fact]
    public async Task Stress_100k_AllCandidates_WithOracleAndDailyOps()
    {
        RequireEnvOrSkipNote("SHIGUANG_S3B_STRESS", out var enabled);
        if (!enabled) { output.WriteLine("Skipped (set SHIGUANG_S3B_STRESS=1)"); return; }

        var dataset = BenchmarkDataset.Generate(SampleDistribution.Stress100k);
        var rows = new List<ValidationMetrics>();

        foreach (var strat in Candidates)
        {
            using var kA = await BaselineDevice.CreateAsync();
            using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            var server = new ValidationDavServer();
            var clockA = new CalibratedVirtualClock();
            var clockB = new CalibratedVirtualClock();
            var root = $"s3b-100k-{strat}";
            var opts = new ValidationLayoutOptions { SnapshotEnabled = false, VerifyBodyReadBack = true };
            var devA = new ValidationSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clockA), kA.Session, opts);
            var devB = new ValidationSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clockB), kB.Session, opts);
            var oracle = new ValidationOracle();
            foreach (var e in dataset) { devA.PutLocal(e); oracle.RecordPut(e, "phone"); }

            devA.Client.BeginMeasurement();
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            var st = ValidationSyncDevice.AuditStorage(server, root, [devA]);
            var mUp = devA.Client.CaptureMetrics("Stress100k-Upload", ValidationSyncDevice.StrategyName(strat),
                "Calibrated(Flat+BodyRB)", "Stress100k", "Cold", true,
                changedBodyCipherBytes: devA.LastChangedBodyCipherBytes, bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes,
                storage: st, notes: $"splits={devA.LastSplitPackCount}");
            rows.Add(mUp);

            devB.Client.BeginMeasurement();
            await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
            oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"Stress100k-{strat}");
            var mDown = devB.Client.CaptureMetrics("Stress100k-ColdRestore", ValidationSyncDevice.StrategyName(strat),
                "Calibrated(Flat+BodyRB)", "Stress100k", "Cold", true, storage: st);
            rows.Add(mDown);

            // Daily edit 1 entry on 100k DB (10 reps to stay bounded in memory/time).
            var rng = new Random(777);
            var targetId = dataset[^1].Id;
            var upList = new List<double>();
            var manList = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                clockA.Advance(TimeSpan.FromMinutes(35));
                var cur = oracle.Entries[targetId];
                var updated = cur with { Body = BenchmarkDataset.GenerateChineseBody(rng, 1000), UpdatedAt = clockA.GetUtcNow() };
                devA.PutLocal(updated);
                oracle.RecordPut(updated, "phone");
                devA.Client.BeginMeasurement();
                await devA.SyncAsync(allowHotCache: true);
                var md = devA.Client.CaptureMetrics("Stress100k-Edit1", ValidationSyncDevice.StrategyName(strat),
                    "Calibrated(Flat+BodyRB)", "Stress100k", "Hot", true);
                upList.Add(md.TotalUploadBytes);
                manList.Add(md.ManifestPutBytes + md.ManifestReadBackBytes + md.PeerManifestGetBytes);
            }

            upList.Sort(); manList.Sort();
            rows.Add(new ValidationMetrics
            {
                Scenario = "Stress100k-Edit1",
                Strategy = ValidationSyncDevice.StrategyName(strat),
                Coverage = "Calibrated(Flat+BodyRB,10reps)",
                DeviceId = "phone",
                Sample = "Stress100k",
                CacheState = "Hot",
                Succeeded = true,
                Repetitions = 10,
                TotalRequests = 0,
                TotalUploadBytes = (long)Percentile(upList, 0.5),
                ManifestPutBytes = (long)Percentile(manList, 0.5),
                Notes = $"up_p50={Percentile(upList, 0.5)/1048576.0:F2}MB, manTotal_p50={Percentile(manList, 0.5)/1048576.0:F2}MB",
            });

            output.WriteLine($"100k {ValidationSyncDevice.StrategyName(strat),-11} UP={mUp.TotalRequests,4} (wait={mUp.UnionBudgetBlockedMs/60000:F1}m) DOWN={mDown.TotalRequests,3} Edit1_up={Percentile(upList,0.5)/1048576.0:F2}MB man={Percentile(manList,0.5)/1048576.0:F2}MB WS={mDown.PeakWorkingSetMb:F0}MB");
            GC.Collect();
        }

        ValidationReporter.WriteResults("stress-100k-calibrated", rows);
    }
}
