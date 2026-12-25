using System.Text.Json;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Xunit.Abstractions;

namespace Shiguang.Tests.DiaryLayoutBenchmark;

[Collection("SyncEngineB2")]
public sealed class DiaryLayoutBenchmarkTests(ITestOutputHelper output)
{
    private const string LibraryId = "s3-bench-lib-20261225";

    private static readonly LayoutStrategy[] AllGroupedStrategies =
    [
        LayoutStrategy.ControlPerEntry,
        LayoutStrategy.MonthA,
        LayoutStrategy.QuarterB,
        LayoutStrategy.Bucket64C,
    ];

    private static readonly LayoutStrategy[] CandidateStrategies =
    [
        LayoutStrategy.MonthA,
        LayoutStrategy.QuarterB,
        LayoutStrategy.Bucket64C,
    ];

    private static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static SyntheticDiary CloneWithBody(SyntheticDiary e, string body, DateTimeOffset ts) =>
        e with { Body = body, UpdatedAt = ts };

    private static SyntheticDiary CloneWithDate(SyntheticDiary e, DateOnly date, DateTimeOffset ts) =>
        e with { DiaryDate = date, UpdatedAt = ts };

    private static SyntheticDiary CloneDeleted(SyntheticDiary e, bool deleted, DateTimeOffset ts) =>
        e with { IsDeleted = deleted, UpdatedAt = ts };

    [Fact]
    public void Grouping_DeterminismAndTimezoneIndependence()
    {
        var (sameA, sameB, diff) = BenchmarkDataset.CraftBucketIds();
        var date = new DateOnly(2026, 3, 31);

        Assert.Equal("y2026-m03", LayoutGrouping.GroupKey(LayoutStrategy.MonthA, sameA, date));
        Assert.Equal("y2026-q1", LayoutGrouping.GroupKey(LayoutStrategy.QuarterB, sameA, date));
        Assert.Equal("y2026-q2", LayoutGrouping.GroupKey(LayoutStrategy.QuarterB, sameA, new DateOnly(2026, 4, 1)));

        var bucketA = LayoutGrouping.GroupKey(LayoutStrategy.Bucket64C, sameA, date);
        var bucketB = LayoutGrouping.GroupKey(LayoutStrategy.Bucket64C, sameB, date);
        var bucketD = LayoutGrouping.GroupKey(LayoutStrategy.Bucket64C, diff, date);
        Assert.Equal(bucketA, bucketB);
        Assert.NotEqual(bucketA, bucketD);
        output.WriteLine($"Crafted bucket collision verified: {sameA:D} & {sameB:D} -> {bucketA}; {diff:D} -> {bucketD}");
    }

    [Fact]
    public async Task Scenario1_Small100_UploadColdRestoreIdle()
    {
        var dataset = BenchmarkDataset.Generate(SampleDistribution.Small100);
        var rows = new List<ScenarioMetrics>();

        // --- Baseline R: real SyncEngine (snapshot enabled & snapshot disabled) ---
        foreach (var snapEnabled in new[] { true, false })
        {
            var label = snapEnabled ? "R-Prod-SnapOn" : "R-Prod-SnapOff";
            var server = new BenchmarkDavServer();
            var clockA = new VirtualTimeProvider();
            var clockB = new VirtualTimeProvider();
            using var devA = await BaselineDevice.CreateAsync();
            using var devB = await BaselineDevice.CreateAsync(copyKeyFrom: devA);

            await devA.SeedEntriesAsync(dataset);
            var clientA = new BenchmarkDavClient(server, "phone", clockA);
            var engA = devA.CreateEngine(clientA, clockA, snapEnabled);

            clientA.BeginMeasurement();
            var initRes = await engA.InitializeLibraryAsync(SyncMode.Sharded);
            Assert.Equal(SyncOutcome.Completed, initRes.Outcome);
            rows.Add(clientA.CaptureMetrics(
                "S1-Upload", label, "FullEndToEnd(Sqlite+SyncEngine)", "Small100", "Cold", true,
                notes: $"snapshot={snapEnabled}, pushed={initRes.Pushed}"));

            // Receiver cold restore (fresh empty DB, source offline).
            var clientB = new BenchmarkDavClient(server, "desktop", clockB);
            var engB = devB.CreateEngine(clientB, clockB, snapEnabled);
            clientB.BeginMeasurement();
            var adopt = await engB.AdoptLibraryBindingAsync();
            Assert.Equal(SyncOutcome.Completed, adopt.Outcome);
            var syncB = await engB.SyncAsync(SyncTrigger.Manual);
            Assert.Equal(SyncOutcome.Completed, syncB.Outcome);
            rows.Add(clientB.CaptureMetrics(
                "S1-ColdRestore", label, "FullEndToEnd(Sqlite+SyncEngine)", "Small100", "Cold", true,
                notes: $"snapshot={snapEnabled}, pulled={syncB.Pulled}"));

            // Verify all 100 entries landed on receiver.
            var countB = (await devB.Diary.ListAsync()).Count;
            Assert.Equal(dataset.Count, countB);

            // Idle sync.
            clientB.BeginMeasurement();
            var idle = await engB.SyncAsync(SyncTrigger.Manual);
            Assert.Equal(SyncOutcome.NoChange, idle.Outcome);
            rows.Add(clientB.CaptureMetrics(
                "S1-Idle", label, "FullEndToEnd(Sqlite+SyncEngine)", "Small100", "Hot", true));
        }

        // --- Control & A / B / C (shared prototype harness) ---
        foreach (var strat in AllGroupedStrategies)
        {
            var server = new BenchmarkDavServer();
            var clockA = new VirtualTimeProvider();
            var clockB = new VirtualTimeProvider();
            using var keyA = await BaselineDevice.CreateAsync();
            using var keyB = await BaselineDevice.CreateAsync(copyKeyFrom: keyA);

            var root = "s3-bench-sync";
            var devA = new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clockA), keyA.Session);
            var devB = new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clockB), keyB.Session);

            var oracle = new ExpectedOracle();
            foreach (var e in dataset)
            {
                devA.PutLocal(e);
                oracle.Put(e);
            }

            devA.Client.BeginMeasurement();
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            var stUpload = await GroupedSyncDevice.CaptureServerStorageAsync(server, root, [devA, devB]);
            rows.Add(devA.Client.CaptureMetrics(
                "S1-Upload", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", "Small100", "Cold", true,
                changedBodyCipherBytes: devA.LastChangedBodyCipherBytes,
                bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes,
                storage: stUpload,
                notes: $"splits={devA.LastSplitPackCount}"));

            // Receiver cold restore (fresh empty device, zero cache/index).
            devB.ClearAllLocalState();
            devB.Client.BeginMeasurement();
            await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
            oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"S1-Restore-{strat}");
            rows.Add(devB.Client.CaptureMetrics(
                "S1-ColdRestore", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", "Small100", "Cold", true,
                storage: stUpload));

            // Idle sync (hot cache).
            devB.Client.BeginMeasurement();
            await devB.SyncAsync(allowHotCache: true);
            rows.Add(devB.Client.CaptureMetrics(
                "S1-Idle", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", "Small100", "Hot", true,
                storage: stUpload));
        }

        BenchmarkReporter.WriteResults("s1-small100", rows);
        foreach (var r in rows)
        {
            output.WriteLine($"{r.Scenario,-15} {r.Strategy,-17} req={r.Methods.Total,4} (G={r.Methods.Get},P={r.Methods.Put},PF={r.Methods.PropFind},MK={r.Methods.Mkcol}) up={r.TotalUploadBytes,7}B down={r.TotalDownloadBytes,7}B");
        }
    }

    [Fact]
    public async Task Scenario2_DailyOperations_MedianAndP95()
    {
        var baseDataset = BenchmarkDataset.Generate(SampleDistribution.Small100);
        var rows = new List<ScenarioMetrics>();

        foreach (var strat in AllGroupedStrategies)
        {
            var server = new BenchmarkDavServer();
            var clockA = new VirtualTimeProvider();
            var clockB = new VirtualTimeProvider();
            using var keyA = await BaselineDevice.CreateAsync();
            using var keyB = await BaselineDevice.CreateAsync(copyKeyFrom: keyA);
            var root = "s3-daily";
            var devA = new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clockA), keyA.Session);
            var devB = new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clockB), keyB.Session);

            var oracle = new ExpectedOracle();
            foreach (var e in baseDataset)
            {
                devA.PutLocal(e);
                oracle.Put(e);
            }

            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            await devB.SyncAsync(reconcileOnly: true, allowHotCache: true);

            // Seed a 10-year-old entry for the "edit 10-year-old" scenario.
            var oldId = Guid.Parse("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeee0001");
            var oldEntry = new SyntheticDiary(
                oldId, BenchmarkDataset.FixedBookId, "十年前", BenchmarkDataset.GenerateChineseBody(new Random(77), 1000),
                new DateOnly(2016, 6, 15), new DateTimeOffset(2016, 6, 15, 12, 0, 0, TimeSpan.Zero),
                new DateTimeOffset(2016, 6, 15, 12, 0, 0, TimeSpan.Zero), false, ["old"], []);
            devA.PutLocal(oldEntry);
            oracle.Put(oldEntry);
            await devA.SyncAsync();
            await devB.SyncAsync(allowHotCache: true);

            var rng = new Random(BenchmarkDataset.DefaultSeed + 202);
            var opDefs = new (string Name, Func<int, Task<(long Changed, long Uploaded)>> Run)[]
            {
                ("Add1", async i =>
                {
                    var d = BenchmarkDataset.AnchorDate.AddDays(1 + i);
                    var ts = clockA.GetUtcNow();
                    var entry = new SyntheticDiary(
                        BenchmarkDataset.NextGuid(rng), BenchmarkDataset.FixedBookId, $"新增-{i}",
                        BenchmarkDataset.GenerateChineseBody(rng, 1000), d, ts, ts, false, ["daily"], []);
                    devA.PutLocal(entry);
                    oracle.Put(entry);
                    await devA.SyncAsync();
                    return (devA.LastChangedBodyCipherBytes, devA.LastBodyUploadCipherBytes);
                }),
                ("EditRecent3", async i =>
                {
                    var ts = clockA.GetUtcNow();
                    var targets = oracle.Entries.Values.OrderByDescending(e => e.DiaryDate).Take(3).ToList();
                    foreach (var t in targets)
                    {
                        var updated = CloneWithBody(t, BenchmarkDataset.GenerateChineseBody(rng, 1000), ts);
                        devA.PutLocal(updated);
                        oracle.Put(updated);
                    }

                    await devA.SyncAsync();
                    return (devA.LastChangedBodyCipherBytes, devA.LastBodyUploadCipherBytes);
                }),
                ("Edit3DiffYears", async i =>
                {
                    var ts = clockA.GetUtcNow();
                    var targets = new[]
                    {
                        oldEntry with { Id = oldId },
                        oracle.Entries.Values.OrderBy(e => e.DiaryDate).First(),
                        oracle.Entries.Values.OrderByDescending(e => e.DiaryDate).First(),
                    };
                    foreach (var t in targets.DistinctBy(x => x.Id))
                    {
                        var cur = oracle.Entries[t.Id];
                        var updated = CloneWithBody(cur, BenchmarkDataset.GenerateChineseBody(rng, 1000), ts);
                        devA.PutLocal(updated);
                        oracle.Put(updated);
                    }

                    await devA.SyncAsync();
                    return (devA.LastChangedBodyCipherBytes, devA.LastBodyUploadCipherBytes);
                }),
                ("Edit10YearOld", async i =>
                {
                    var ts = clockA.GetUtcNow();
                    var cur = oracle.Entries[oldId];
                    var updated = CloneWithBody(cur, BenchmarkDataset.GenerateChineseBody(rng, 1000), ts);
                    devA.PutLocal(updated);
                    oracle.Put(updated);
                    await devA.SyncAsync();
                    return (devA.LastChangedBodyCipherBytes, devA.LastBodyUploadCipherBytes);
                }),
                ("MoveCrossQuarter", async i =>
                {
                    var ts = clockA.GetUtcNow();
                    var cur = oracle.Entries[oldId];
                    var newDate = i % 2 == 0 ? new DateOnly(2016, 10, 5) : new DateOnly(2017, 1, 10);
                    var updated = CloneWithDate(cur, newDate, ts);
                    devA.PutLocal(updated);
                    oracle.Put(updated);
                    await devA.SyncAsync();
                    return (devA.LastChangedBodyCipherBytes, devA.LastBodyUploadCipherBytes);
                }),
                ("SoftDeleteRestore", async i =>
                {
                    var ts = clockA.GetUtcNow();
                    var cur = oracle.Entries[oldId];
                    var updated = CloneDeleted(cur, i % 2 == 0, ts);
                    devA.PutLocal(updated);
                    oracle.Put(updated);
                    await devA.SyncAsync();
                    return (devA.LastChangedBodyCipherBytes, devA.LastBodyUploadCipherBytes);
                }),
            };

            const int reps = 30;
            foreach (var op in opDefs)
            {
                var reqs = new List<double>(reps);
                var upBytes = new List<double>(reps);
                var ampList = new List<double>(reps);
                var pullHotReqs = new List<double>(reps);
                var pullColdReqs = new List<double>(reps);

                for (var i = 0; i < reps; i++)
                {
                    clockA.Advance(TimeSpan.FromMinutes(35));
                    clockB.Advance(TimeSpan.FromMinutes(35));
                    devA.Client.BeginMeasurement();
                    var (changed, uploaded) = await op.Run(i);
                    var mA = devA.Client.CaptureMetrics($"S2-{op.Name}", LayoutGrouping.Name(strat), "Prototype", "Small100", "Hot", true, changedBodyCipherBytes: changed, bodyUploadCipherBytes: uploaded);
                    reqs.Add(mA.Methods.Total);
                    upBytes.Add(mA.TotalUploadBytes);
                    if (mA.WriteAmplification is { } a) ampList.Add(a);

                    // Receiver hot cache pull.
                    devB.Client.BeginMeasurement();
                    await devB.SyncAsync(allowHotCache: true);
                    pullHotReqs.Add(devB.Client.CaptureMetrics($"S2-{op.Name}-PullHot", LayoutGrouping.Name(strat), "Prototype", "Small100", "Hot", true).Methods.Total);

                    // Periodic cold cache check (every 10th rep) — avoid resetting baseline, only clear pack/manifest cache!
                    if (i % 10 == 0)
                    {
                        devB.ClearLocalCaches();
                        devB.Client.BeginMeasurement();
                        await devB.SyncAsync(allowHotCache: false);
                        pullColdReqs.Add(devB.Client.CaptureMetrics($"S2-{op.Name}-PullCold", LayoutGrouping.Name(strat), "Prototype", "Small100", "Cold", true).Methods.Total);
                    }
                }

                oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"S2-{op.Name}-{strat}");
                reqs.Sort();
                upBytes.Sort();
                ampList.Sort();
                pullHotReqs.Sort();
                pullColdReqs.Sort();

                var st = await GroupedSyncDevice.CaptureServerStorageAsync(server, root, [devA, devB]);
                var note = $"req_p50={Percentile(reqs, 0.5):F0}, req_p95={Percentile(reqs, 0.95):F0}, " +
                           $"up_p50={Percentile(upBytes, 0.5):F0}B, up_p95={Percentile(upBytes, 0.95):F0}B, " +
                           $"amp_p50={Percentile(ampList, 0.5):F2}, amp_p95={Percentile(ampList, 0.95):F2}, " +
                           $"pullHot_p50={Percentile(pullHotReqs, 0.5):F0}, pullCold_p50={Percentile(pullColdReqs, 0.5):F0}";
                rows.Add(new ScenarioMetrics
                {
                    Scenario = $"S2-{op.Name}",
                    Strategy = LayoutGrouping.Name(strat),
                    Coverage = "Transport+Crypto+Merge(InMemoryStore)",
                    DeviceId = "phone",
                    Sample = "Small100",
                    CacheState = "Hot",
                    Succeeded = true,
                    Repetitions = reps,
                    Methods = new MethodBreakdown(0, 0, 0, 0, 0, 0),
                    TotalUploadBytes = (long)Percentile(upBytes, 0.5),
                    BodyUploadCipherBytes = (long)Percentile(ampList, 0.5),
                    Storage = st,
                    Notes = note,
                });
                output.WriteLine($"{LayoutGrouping.Name(strat),-16} {op.Name,-17} {note}");
            }
        }

        BenchmarkReporter.WriteResults("s2-daily-ops", rows);
    }

    [Fact]
    public async Task Scenario3_MultiDeviceConcurrencyAndBarriers()
    {
        var (sameBucketA, sameBucketB, diffBucket) = BenchmarkDataset.CraftBucketIds();
        foreach (var strat in CandidateStrategies)
        {
            var server = new BenchmarkDavServer();
            var clock1 = new VirtualTimeProvider();
            var clock2 = new VirtualTimeProvider();
            var clock3 = new VirtualTimeProvider();
            using var k1 = await BaselineDevice.CreateAsync();
            using var k2 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            using var k3 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);

            var root = $"s3-conc-{strat}";
            var phone = new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clock1), k1.Session);
            var desktop = new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clock2), k2.Session);
            var tablet = new GroupedSyncDevice("tablet", LibraryId, strat, root, new BenchmarkDavClient(server, "tablet", clock3), k3.Session);

            var oracle = new ExpectedOracle();
            var ts0 = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
            var dateSame = new DateOnly(2026, 12, 20);
            var dateDiff = new DateOnly(2026, 8, 5);

            // 1. Phone uploads A, B, C.
            var a = new SyntheticDiary(sameBucketA, BenchmarkDataset.FixedBookId, "A", "body-A-v1", dateSame, ts0, ts0, false, [], []);
            var b = new SyntheticDiary(sameBucketB, BenchmarkDataset.FixedBookId, "B", "body-B-v1", dateSame, ts0, ts0, false, [], []);
            var c = new SyntheticDiary(diffBucket, BenchmarkDataset.FixedBookId, "C", "body-C-v1", dateDiff, ts0, ts0, false, [], []);
            phone.PutLocal(a); phone.PutLocal(b); phone.PutLocal(c);
            oracle.Put(a); oracle.Put(b); oracle.Put(c);
            await phone.InitializeLibraryAsync();
            await phone.SyncAsync();

            // 2. Desktop pulls A/B/C, edits all 3, pushes; phone pulls and sees all 3 updated.
            await desktop.SyncAsync(reconcileOnly: true);
            var a2 = CloneWithBody(a, "body-A-v2-desktop", ts0.AddMinutes(5));
            var b2 = CloneWithBody(b, "body-B-v2-desktop", ts0.AddMinutes(5));
            var c2 = CloneWithBody(c, "body-C-v2-desktop", ts0.AddMinutes(5));
            desktop.PutLocal(a2); desktop.PutLocal(b2); desktop.PutLocal(c2);
            oracle.Put(a2); oracle.Put(b2); oracle.Put(c2);
            await desktop.SyncAsync();
            await phone.SyncAsync();
            oracle.Verify(phone.SnapshotView(), phone.TombstoneView, phone.ComputeSemanticHash, $"S3-PhonePull3-{strat}");

            // 3. Concurrent add D & E (same group!) with swapped commit order — both must survive!
            var d = new SyntheticDiary(Guid.Parse("10000000-0000-4000-8000-00000000000d"), BenchmarkDataset.FixedBookId, "D", "body-D", dateSame, ts0.AddMinutes(10), ts0.AddMinutes(10), false, [], []);
            var e = new SyntheticDiary(Guid.Parse("10000000-0000-4000-8000-00000000000e"), BenchmarkDataset.FixedBookId, "E", "body-E", dateSame, ts0.AddMinutes(10), ts0.AddMinutes(10), false, [], []);
            phone.PutLocal(d);
            desktop.PutLocal(e);
            oracle.Put(d);
            oracle.Put(e);
            // Commit barrier: phone commits first, then desktop (and reverse read).
            await phone.SyncAsync();
            await desktop.SyncAsync();
            await phone.SyncAsync();
            oracle.Verify(phone.SnapshotView(), phone.TombstoneView, phone.ComputeSemanticHash, $"S3-ConcurrentAdd-Phone-{strat}");
            oracle.Verify(desktop.SnapshotView(), desktop.TombstoneView, desktop.ComputeSemanticHash, $"S3-ConcurrentAdd-Desktop-{strat}");

            // 4. Concurrent edit of same entry A from identical view, then 3rd empty device joins!
            var aPhone = CloneWithBody(a2, "body-A-concurrent-phone", ts0.AddMinutes(20));
            var aDesk = CloneWithBody(a2, "body-A-concurrent-desktop", ts0.AddMinutes(20));
            phone.PutLocal(aPhone);
            desktop.PutLocal(aDesk);
            // Deterministic barrier: phone commits first (lower seq), desktop commits second (higher seq -> visible later wins).
            await phone.SyncAsync();
            await desktop.SyncAsync();
            await phone.SyncAsync();
            await tablet.SyncAsync(reconcileOnly: true, allowHotCache: false);
            oracle.Put(aDesk);

            oracle.Verify(phone.SnapshotView(), phone.TombstoneView, phone.ComputeSemanticHash, $"S3-3Way-Phone-{strat}");
            oracle.Verify(desktop.SnapshotView(), desktop.TombstoneView, desktop.ComputeSemanticHash, $"S3-3Way-Desktop-{strat}");
            oracle.Verify(tablet.SnapshotView(), tablet.TombstoneView, tablet.ComputeSemanticHash, $"S3-3Way-Tablet-{strat}");
            output.WriteLine($"S3 Concurrency PASSED for {LayoutGrouping.Name(strat)} (3 devices converged identically)");
        }
    }

    [Fact]
    public async Task Scenario5_FaultRecoveryAndSafety()
    {
        foreach (var strat in CandidateStrategies)
        {
            var server = new BenchmarkDavServer();
            var clockA = new VirtualTimeProvider();
            var clockB = new VirtualTimeProvider();
            using var kA = await BaselineDevice.CreateAsync();
            using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            var root = $"s5-fault-{strat}";
            var devA = new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clockA), kA.Session);
            var devB = new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clockB), kB.Session);

            var ts = new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);
            var e1 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E1", "v1", new DateOnly(2026, 12, 1), ts, ts, false, [], []);
            var e2 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E2", "v2", new DateOnly(2026, 12, 2), ts, ts, false, [], []);
            devA.PutLocal(e1);
            devA.PutLocal(e2);
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            await devB.SyncAsync(reconcileOnly: true);

            // 5a. Permanent delete + offline device return (must NOT resurrect e1!).
            devA.PermanentlyDeleteLocal(e1.Id);
            await devA.SyncAsync();
            devB.PutLocal(CloneWithBody(e1, "offline-edit-should-not-resurrect", ts.AddHours(1)));
            await devB.SyncAsync();
            Assert.Contains(e1.Id, devB.TombstoneView);
            Assert.DoesNotContain(e1.Id, devB.SnapshotView().Keys);

            // 5b. 429 retry recovers cleanly.
            var e3 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E3", "v3", new DateOnly(2026, 12, 3), ts, ts, false, [], []);
            devA.PutLocal(e3);
            server.EnqueueFault("PUT", new FaultSpec(FaultKind.HttpStatus, 429, "Too Many Requests"));
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e3.Id, devB.SnapshotView().Keys);

            // 5c. Crash before manifest PUT -> retry succeeds cleanly.
            var e4 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E4", "v4", new DateOnly(2026, 12, 4), ts, ts, false, [], []);
            devA.PutLocal(e4);
            devA.SimulateCrashBeforeManifestPut = true;
            await Assert.ThrowsAsync<IOException>(() => devA.SyncAsync());
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e4.Id, devB.SnapshotView().Keys);

            // 5d. Server wrote manifest but response lost (all retries fail) -> next sync reconciles without losing/duplicating!
            var e5 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E5", "v5", new DateOnly(2026, 12, 5), ts, ts, false, [], []);
            devA.PutLocal(e5);
            for (var r = 0; r < 4; r++)
            {
                server.EnqueueFault($"PUT {devA.OwnManifestPath}", new FaultSpec(FaultKind.WriteSucceededResponseLost, 0, "Response lost"));
            }
            await Assert.ThrowsAsync<WebDavSyncException>(() => devA.SyncAsync());
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e5.Id, devB.SnapshotView().Keys);

            // 5e. Crash after read-back before local ack -> retry reconciles cleanly!
            var e6 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E6", "v6", new DateOnly(2026, 12, 6), ts, ts, false, [], []);
            devA.PutLocal(e6);
            devA.SimulateCrashAfterReadBackBeforeAck = true;
            await Assert.ThrowsAsync<IOException>(() => devA.SyncAsync());
            await devA.SyncAsync();
            await devB.SyncAsync();
            Assert.Contains(e6.Id, devB.SnapshotView().Keys);

            // 5f. Corrupt pack detection (must fail loudly, never silently accept!).
            var e7 = new SyntheticDiary(Guid.NewGuid(), BenchmarkDataset.FixedBookId, "E7", "v7", new DateOnly(2026, 12, 7), ts, ts, false, [], []);
            devA.PutLocal(e7);
            await devA.SyncAsync();
            var manifestBytes = server.Inner.ReadRaw(devA.OwnManifestPath)!;
            var manifest = JsonSerializer.Deserialize<GroupedManifest>(manifestBytes)!;
            var e7Desc = manifest.Descriptors.Single(d => Guid.Parse(d.ObjectId) == e7.Id);
            server.Inner.Corrupt(e7Desc.Location.PackPath, "TRUNCATED"u8.ToArray());
            devB.ClearLocalCaches();
            await Assert.ThrowsAsync<InvalidDataException>(() => devB.SyncAsync(allowHotCache: false));

            output.WriteLine($"S5 FaultRecovery PASSED for {LayoutGrouping.Name(strat)}");
        }
    }

    [Fact]
    public async Task Scenario_Scale10k_AllDistributions_And_10YearEvolution()
    {
        if (Environment.GetEnvironmentVariable("SHIGUANG_S3_BENCHMARK") != "1")
        {
            output.WriteLine("Skipped heavy 10k benchmark (set SHIGUANG_S3_BENCHMARK=1 to run).");
            return;
        }

        var rows = new List<ScenarioMetrics>();
        var distributions = new[]
        {
            SampleDistribution.Uniform10k,
            SampleDistribution.Dense5Year10k,
            SampleDistribution.SingleMonthBurst10k,
            SampleDistribution.MixedLength10k,
            SampleDistribution.WithAttachmentsSmall100,
        };

        foreach (var dist in distributions)
        {
            var dataset = BenchmarkDataset.Generate(dist);
            foreach (var strat in CandidateStrategies)
            {
                var server = new BenchmarkDavServer();
                var clockA = new VirtualTimeProvider();
                var clockB = new VirtualTimeProvider();
                using var keyA = await BaselineDevice.CreateAsync();
                using var keyB = await BaselineDevice.CreateAsync(copyKeyFrom: keyA);
                var root = $"s3-10k-{dist}-{strat}";
                var devA = new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clockA), keyA.Session);
                var devB = new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clockB), keyB.Session);

                var oracle = new ExpectedOracle();
                foreach (var e in dataset)
                {
                    devA.PutLocal(e);
                    oracle.Put(e);
                }

                devA.Client.BeginMeasurement();
                await devA.InitializeLibraryAsync();
                await devA.SyncAsync();
                var st = await GroupedSyncDevice.CaptureServerStorageAsync(server, root, [devA, devB]);
                var mUp = devA.Client.CaptureMetrics(
                    "Scale-Upload", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", dist.ToString(), "Cold", true,
                    changedBodyCipherBytes: devA.LastChangedBodyCipherBytes,
                    bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes,
                    storage: st,
                    notes: $"splits={devA.LastSplitPackCount}");
                rows.Add(mUp);

                devB.ClearAllLocalState();
                devB.Client.BeginMeasurement();
                await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
                oracle.Verify(devB.SnapshotView(), devB.TombstoneView, devB.ComputeSemanticHash, $"Scale-{dist}-{strat}");
                var mDown = devB.Client.CaptureMetrics(
                    "Scale-ColdRestore", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", dist.ToString(), "Cold", true,
                    storage: st);
                rows.Add(mDown);

                output.WriteLine($"{dist,-24} {LayoutGrouping.Name(strat),-12} UP={mUp.Methods.Total,4} (wait={mUp.VirtualBudgetWaitMs/60000:F1}m, packs={st.ReferencedPacks}, splits={devA.LastSplitPackCount}, {mUp.WallClockMs:F0}ms) | DOWN={mDown.Methods.Total,4} (wait={mDown.VirtualBudgetWaitMs/60000:F1}m, {mDown.WallClockMs:F0}ms) | WS={mDown.PeakWorkingSetMb:F0}MB");
            }
        }

        // --- 10-year continuous evolution: 3 devices alternating, daily writes (3,650 days), periodic old edits ---
        const int totalDays = 3650;
        foreach (var strat in CandidateStrategies)
        {
            var server = new BenchmarkDavServer();
            var clocks = new[] { new VirtualTimeProvider(), new VirtualTimeProvider(), new VirtualTimeProvider() };
            using var k1 = await BaselineDevice.CreateAsync();
            using var k2 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            using var k3 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            var root = $"s3-10yr-{strat}";
            var devs = new[]
            {
                new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clocks[0]), k1.Session),
                new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clocks[1]), k2.Session),
                new GroupedSyncDevice("tablet", LibraryId, strat, root, new BenchmarkDavClient(server, "tablet", clocks[2]), k3.Session),
            };
            await devs[0].InitializeLibraryAsync();
            var rng = new Random(BenchmarkDataset.DefaultSeed + 10000);
            var allIds = new List<Guid>(totalDays);
            var startDate = new DateOnly(2017, 1, 1);

            long cumUploadBytes = 0, cumDownloadBytes = 0;
            int cumRequests = 0;
            var yearStart = DateTime.UtcNow;

            for (var day = 0; day < totalDays; day++)
            {
                var date = startDate.AddDays(day);
                var devIdx = day % 3;
                var dev = devs[devIdx];
                foreach (var c in clocks) c.Advance(TimeSpan.FromDays(1));

                var id = BenchmarkDataset.NextGuid(rng);
                allIds.Add(id);
                var ts = clocks[devIdx].GetUtcNow();
                var entry = new SyntheticDiary(id, BenchmarkDataset.FixedBookId, $"D{day:D4}", BenchmarkDataset.GenerateChineseBody(rng, 1000), date, ts, ts, false, ["yr"], []);
                dev.PutLocal(entry);

                // Every 15 days edit an older entry to simulate realistic historical revisions & orphan pack growth.
                if (day > 60 && day % 15 == 0)
                {
                    var oldTarget = allIds[rng.Next(allIds.Count - 30)];
                    var oldView = dev.SnapshotView();
                    if (oldView.TryGetValue(oldTarget, out var info))
                    {
                        dev.PutLocal(new SyntheticDiary(
                            oldTarget, BenchmarkDataset.FixedBookId, $"OLD-{day}",
                            BenchmarkDataset.GenerateChineseBody(rng, 1000), info.DiaryDate, ts, ts, false, ["edited"], []));
                    }
                }

                dev.Client.BeginMeasurement();
                await dev.SyncAsync(allowHotCache: true);
                var m = dev.Client.CaptureMetrics($"10yr-Day", LayoutGrouping.Name(strat), "Continuous10yr", "3650d", "Hot", true);
                cumUploadBytes += m.TotalUploadBytes;
                cumDownloadBytes += m.TotalDownloadBytes;
                cumRequests += m.Methods.Total;

                if ((day + 1) % 365 == 0)
                {
                    var year = (day + 1) / 365;
                    var st = await GroupedSyncDevice.CaptureServerStorageAsync(server, root, devs);
                    rows.Add(new ScenarioMetrics
                    {
                        Scenario = $"10Year-Y{year:D2}",
                        Strategy = LayoutGrouping.Name(strat),
                        Coverage = "Continuous10yr(3DevicesDaily)",
                        DeviceId = "all-3",
                        Sample = "10Year3650d",
                        CacheState = "Hot",
                        Succeeded = true,
                        Methods = new MethodBreakdown(0, 0, 0, 0, 0, 0),
                        TotalUploadBytes = cumUploadBytes,
                        TotalDownloadBytes = cumDownloadBytes,
                        WallClockMs = (DateTime.UtcNow - yearStart).TotalMilliseconds,
                        PeakWorkingSetMb = System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0),
                        Storage = st,
                        Notes = $"cumReq={cumRequests}, entries={day + 1}",
                    });
                    output.WriteLine($"10yr Y{year:D2} {LayoutGrouping.Name(strat),-12} refPacks={st.ReferencedPacks,5} unrefPacks={st.UnreferencedPacks,5} totalMB={st.TotalServerBytes/1048576.0:F2} manifestKB={st.ManifestBytes/1024.0:F1} cumUpMB={cumUploadBytes/1048576.0:F2} cumDownMB={cumDownloadBytes/1048576.0:F2}");
                }
            }

            // Fresh 4th device cold restore after 10 years!
            using var k4 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            var clock4 = new VirtualTimeProvider();
            var restoreDev = new GroupedSyncDevice("newphone", LibraryId, strat, root, new BenchmarkDavClient(server, "newphone", clock4), k4.Session);
            restoreDev.Client.BeginMeasurement();
            await restoreDev.SyncAsync(reconcileOnly: true, allowHotCache: false);
            var stFinal = await GroupedSyncDevice.CaptureServerStorageAsync(server, root, devs);
            var mRestore = restoreDev.Client.CaptureMetrics("10Year-ColdRestore", LayoutGrouping.Name(strat), "Continuous10yr(3DevicesDaily)", "10Year3650d", "Cold", true, storage: stFinal);
            rows.Add(mRestore);
            output.WriteLine($"10yr ColdRestore {LayoutGrouping.Name(strat),-12} req={mRestore.Methods.Total} (wait={mRestore.VirtualBudgetWaitMs/60000:F1}m) downMB={mRestore.TotalDownloadBytes/1048576.0:F2}");
        }

        BenchmarkReporter.WriteResults("s3-scale-10k-and-10yr", rows);
    }

    [Fact]
    public async Task Scenario_Stress100k_SeparateProcess()
    {
        if (Environment.GetEnvironmentVariable("SHIGUANG_S3_STRESS") != "1")
        {
            output.WriteLine("Skipped 100k stress benchmark (set SHIGUANG_S3_STRESS=1 to run).");
            return;
        }

        var dataset = BenchmarkDataset.Generate(SampleDistribution.Stress100k);
        var rows = new List<ScenarioMetrics>();

        foreach (var strat in CandidateStrategies)
        {
            var server = new BenchmarkDavServer();
            var clockA = new VirtualTimeProvider();
            var clockB = new VirtualTimeProvider();
            using var keyA = await BaselineDevice.CreateAsync();
            using var keyB = await BaselineDevice.CreateAsync(copyKeyFrom: keyA);
            var root = $"s3-100k-{strat}";
            var devA = new GroupedSyncDevice("phone", LibraryId, strat, root, new BenchmarkDavClient(server, "phone", clockA), keyA.Session);
            var devB = new GroupedSyncDevice("desktop", LibraryId, strat, root, new BenchmarkDavClient(server, "desktop", clockB), keyB.Session);

            foreach (var e in dataset)
            {
                devA.PutLocal(e);
            }

            devA.Client.BeginMeasurement();
            await devA.InitializeLibraryAsync();
            await devA.SyncAsync();
            var st = await GroupedSyncDevice.CaptureServerStorageAsync(server, root, [devA, devB]);
            var mUp = devA.Client.CaptureMetrics(
                "Stress100k-Upload", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", "Stress100k(10/day,10000d)", "Cold", true,
                changedBodyCipherBytes: devA.LastChangedBodyCipherBytes,
                bodyUploadCipherBytes: devA.LastBodyUploadCipherBytes,
                storage: st,
                notes: $"splits={devA.LastSplitPackCount}");
            rows.Add(mUp);

            devB.ClearAllLocalState();
            devB.Client.BeginMeasurement();
            await devB.SyncAsync(reconcileOnly: true, allowHotCache: false);
            var mDown = devB.Client.CaptureMetrics(
                "Stress100k-ColdRestore", LayoutGrouping.Name(strat), "Transport+Crypto+Merge(InMemoryStore)", "Stress100k(10/day,10000d)", "Cold", true,
                storage: st);
            rows.Add(mDown);

            output.WriteLine($"Stress100k {LayoutGrouping.Name(strat),-12} UP={mUp.Methods.Total,4} (wait={mUp.VirtualBudgetWaitMs/60000:F1}m, splits={devA.LastSplitPackCount}, refPacks={st.ReferencedPacks}, {mUp.WallClockMs/1000:F1}s) | DOWN={mDown.Methods.Total,4} (wait={mDown.VirtualBudgetWaitMs/60000:F1}m, {mDown.WallClockMs/1000:F1}s) | WS={mDown.PeakWorkingSetMb:F0}MB");
            GC.Collect();
        }

        BenchmarkReporter.WriteResults("s3-stress-100k", rows);
    }
}
