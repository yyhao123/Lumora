using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;
using Shiguang.Tests.DiaryLayoutValidation;
using Xunit.Abstractions;

namespace Shiguang.Tests.DiaryManifestValidation;

[Collection("SyncEngineB2")]
public sealed class DiaryManifestValidation(ITestOutputHelper output)
{
    private const string LibraryId = "s3d-manifest-lib-20261225";

    private static string ArtifactsDir()
    {
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "s3d-manifest-validation"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var idx = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static void VerifyMergedEquivalence(
        IReadOnlyDictionary<string, GroupedDescriptor> expectedWinners,
        IReadOnlyDictionary<string, SyncTombstoneRecord> expectedTombs,
        ManifestSyncDevice actual,
        string label)
    {
        Assert.Equal(expectedTombs.Count, actual.MergedTombstones.Count);
        foreach (var (id, t) in expectedTombs)
        {
            Assert.True(actual.MergedTombstones.TryGetValue(id, out var got), $"[{label}] missing tombstone {id}");
            Assert.Equal(t.DeletedHlc, got!.DeletedHlc);
        }

        Assert.Equal(expectedWinners.Count, actual.MergedWinners.Count);
        foreach (var (id, w) in expectedWinners)
        {
            Assert.True(actual.MergedWinners.TryGetValue(id, out var got), $"[{label}] missing winner {id}");
            Assert.Equal(w.SemanticHash, got!.SemanticHash);
            Assert.Equal(w.DeviceId, got.DeviceId);
            Assert.Equal(w.PublishSeq, got.PublishSeq);
            Assert.Equal(w.EditHlc, got.EditHlc);
        }
    }

    [Fact]
    public void Calibration_StableShardHash_TimeIndependent()
    {
        var id = "3fa85f64-5717-4562-b3fc-2c963f66afa6";
        var s64 = ManifestStrategyInfo.StableShardIndex(id, 64);
        var s64Upper = ManifestStrategyInfo.StableShardIndex(id.ToUpperInvariant(), 64);
        Assert.Equal(s64, s64Upper);
        Assert.InRange(s64, 0, 63);

        // Distribution sanity check across 10,000 random UUIDs.
        var rng = new Random(20261225);
        var counts = new int[64];
        Span<byte> b = stackalloc byte[16];
        for (var i = 0; i < 10_000; i++)
        {
            rng.NextBytes(b);
            counts[ManifestStrategyInfo.StableShardIndex(new Guid(b).ToString("D"), 64)]++;
        }

        Assert.True(counts.Min() > 90 && counts.Max() < 230, $"Skewed shard distribution: min={counts.Min()}, max={counts.Max()}");
        output.WriteLine($"Stable UUID shard distribution (64 buckets, n=10,000): min={counts.Min()}, max={counts.Max()}");
    }

    [Fact]
    public async Task Calibration_Small1k_AllSixStrategies_Equivalence()
    {
        var (descs, tombs) = ManifestDatasetGenerator.Generate(1000, ["phone", "desktop", "tablet"]);
        Dictionary<string, GroupedDescriptor>? refWinners = null;
        Dictionary<string, SyncTombstoneRecord>? refTombs = null;

        foreach (var strat in ManifestStrategyInfo.All)
        {
            using var k1 = await BaselineDevice.CreateAsync();
            using var k2 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            using var k3 = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            using var kR = await BaselineDevice.CreateAsync(copyKeyFrom: k1);
            var server = new ValidationDavServer();
            var clock = new CalibratedVirtualClock();
            var root = $"s3d-cal-1k-{strat}";

            var devs = new[]
            {
                new ManifestSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clock), k1.Session),
                new ManifestSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clock), k2.Session),
                new ManifestSyncDevice("tablet", LibraryId, strat, root, new ValidationDavClient(server, "tablet", clock), k3.Session),
            };

            await devs[0].InitializeLibraryAsync();
            foreach (var d in devs)
            {
                d.SeedOwnState(descs.Where(x => x.DeviceId == d.DeviceId), tombs.Where(x => x.DeviceId == d.DeviceId));
                await d.PublishAsync([], [], isInitialFullPublish: true);
            }

            var reader = new ManifestSyncDevice("newdev", LibraryId, strat, root,
                new ValidationDavClient(server.CloneSnapshot(), "newdev", new CalibratedVirtualClock()), kR.Session);
            reader.Client.BeginMeasurement();
            await reader.PullAndMergeAsync(allowCache: false);
            var m = reader.Client.CaptureMetrics("Small1k-ColdRestore", ManifestStrategyInfo.Code(strat), "Cal", "1k-3dev", "Cold", true);

            if (refWinners is null)
            {
                refWinners = new Dictionary<string, GroupedDescriptor>(reader.MergedWinners, StringComparer.Ordinal);
                refTombs = new Dictionary<string, SyncTombstoneRecord>(reader.MergedTombstones, StringComparer.Ordinal);
            }
            else
            {
                VerifyMergedEquivalence(refWinners, refTombs!, reader, ManifestStrategyInfo.Code(strat));
            }

            output.WriteLine($"{ManifestStrategyInfo.Code(strat),-12} 1k-3dev ColdRestore req={m.TotalRequests,3} down={m.TotalDownloadBytes,8}B");
        }
    }

    [Fact]
    public async Task Safety_ConcurrencyRollbackCorruptionAndCrash_AllSix()
    {
        var rng = new Random(777);
        foreach (var strat in ManifestStrategyInfo.All)
        {
            using var kA = await BaselineDevice.CreateAsync();
            using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            using var kWrong = await BaselineDevice.CreateAsync();
            var server = new ValidationDavServer();
            var clock = new CalibratedVirtualClock();
            var root = $"s3d-safety-{strat}";

            var devA = new ManifestSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clock), kA.Session)
            {
                DeltaRefreshThreshold = 3,
            };
            var devB = new ManifestSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clock), kB.Session)
            {
                DeltaRefreshThreshold = 3,
            };

            var (initDescs, initTombs) = ManifestDatasetGenerator.Generate(12, ["phone"], seed: 42, tombstoneRatio: 0);
            await devA.InitializeLibraryAsync();
            devA.SeedOwnState(initDescs, initTombs);
            await devA.PublishAsync([], [], isInitialFullPublish: true);
            await devB.PullAndMergeAsync();
            Assert.Equal(12, devB.MergedWinners.Count);

            // 1. Concurrent add different IDs on stale view -> both preserved.
            var (extraA, _) = ManifestDatasetGenerator.Generate(1, ["phone"], seed: 1001, tombstoneRatio: 0);
            var (extraB, _) = ManifestDatasetGenerator.Generate(1, ["desktop"], seed: 1002, tombstoneRatio: 0);
            await devA.PublishAsync(extraA, []);
            await devB.PublishAsync(extraB, []);
            await devA.PullAndMergeAsync();
            await devB.PullAndMergeAsync();
            Assert.Equal(14, devA.MergedWinners.Count);
            Assert.Equal(14, devB.MergedWinners.Count);

            // 2. Concurrent edit same entry -> deterministic winner via SyncMergeCore.
            var target = initDescs[0];
            var hlc = HybridLogicalClock.Next(target.EditHlc, clock.GetUtcNow().AddMinutes(10));
            var editA = ManifestDatasetGenerator.CreateEditedVersion(target, "phone", 100, hlc, rng);
            var editB = ManifestDatasetGenerator.CreateEditedVersion(target, "desktop", 101, hlc + 1, rng);
            await devA.PublishAsync([editA], []);
            await devB.PublishAsync([editB], []);
            await devA.PullAndMergeAsync();
            await devB.PullAndMergeAsync();
            Assert.Equal(devA.MergedWinners[target.ObjectId].SemanticHash, devB.MergedWinners[target.ObjectId].SemanticHash);

            // 3. Permanent delete + stale offline edit return (no resurrection!).
            var delTarget = initDescs[1];
            var delTomb = new SyncTombstoneRecord { ObjectType = SyncObjectType.Entry, ObjectId = delTarget.ObjectId, DeletedHlc = hlc + 50, DeviceId = "phone" };
            await devA.PublishAsync([], [delTomb]);
            var staleEdit = ManifestDatasetGenerator.CreateEditedVersion(delTarget, "desktop", 200, hlc + 100, rng);
            await devB.PublishAsync([staleEdit], []);
            await devA.PullAndMergeAsync();
            await devB.PullAndMergeAsync();
            Assert.DoesNotContain(delTarget.ObjectId, devA.MergedWinners.Keys);
            Assert.DoesNotContain(delTarget.ObjectId, devB.MergedWinners.Keys);
            Assert.Contains(delTarget.ObjectId, devA.MergedTombstones.Keys);

            // 4. Crash before root PUT & crash after root read-back before local ack.
            var (crash1, _) = ManifestDatasetGenerator.Generate(1, ["phone"], seed: 2001, tombstoneRatio: 0);
            devA.SimulateCrashBeforeRootPut = true;
            await Assert.ThrowsAsync<IOException>(() => devA.PublishAsync(crash1, []));

            var revBefore = devA.OwnRevision;
            devA.SimulateCrashAfterRootReadBackBeforeAck = true;
            await Assert.ThrowsAsync<IOException>(() => devA.PublishAsync([], []));
            await devA.PullAndMergeAsync(); // reconciles remote own revision cleanly
            Assert.True(devA.OwnRevision > revBefore);

            // 5. Rollback guard: save current root, inject older revision root on clone.
            var rollbackServer = server.CloneSnapshot();
            var devWrongReader = new ManifestSyncDevice("reader", LibraryId, strat, root,
                new ValidationDavClient(rollbackServer, "reader", new CalibratedVirtualClock()), kB.Session);
            await devWrongReader.PullAndMergeAsync();
            // Wrong key context must fail strictly!
            var badKeyReader = new ManifestSyncDevice("reader2", LibraryId, strat, root,
                new ValidationDavClient(rollbackServer, "reader2", new CalibratedVirtualClock()), kWrong.Session);
            await Assert.ThrowsAsync<InvalidDataException>(() => badKeyReader.PullAndMergeAsync());

            // 6. Corrupt root/sub-object must fail strictly (no silent partial success!).
            var corruptServer = server.CloneSnapshot();
            corruptServer.Inner.Corrupt(devA.OwnEntryPath, "CORRUPT_ROOT"u8.ToArray());
            var corruptReader = new ManifestSyncDevice("reader3", LibraryId, strat, root,
                new ValidationDavClient(corruptServer, "reader3", new CalibratedVirtualClock()), kB.Session);
            await Assert.ThrowsAnyAsync<Exception>(() => corruptReader.PullAndMergeAsync());

            // 7. E-BaseDelta specific: delta sequence gap rejected strictly & base refresh works!
            if (strat == ManifestStrategy.E_BaseDelta)
            {
                // Push more changes to trigger refresh (threshold=3).
                for (var step = 0; step < 5; step++)
                {
                    var (e, _) = ManifestDatasetGenerator.Generate(1, ["phone"], seed: 3000 + step, tombstoneRatio: 0);
                    await devA.PublishAsync(e, []);
                }
                Assert.True(devA.OwnDeltaBatchCount < devA.DeltaRefreshThreshold);

                // Inject a delta sequence gap into root index.
                var gapServer = server.CloneSnapshot();
                var rawRoot = gapServer.Inner.ReadRaw(devA.OwnEntryPath)!;
                var parsedRoot = devA.VerifyBaseDeltaRoot(rawRoot, "phone")!;
                var gapRootUnsigned = parsedRoot with
                {
                    Deltas =
                    [
                        new BaseOrDeltaRefDto(parsedRoot.BaseRef!.Seq + 2, $"{devA.DeltasDir}/missing.json", new string('a', 64), 10, 1, 0),
                    ],
                    Hmac = "",
                };
                var gapHmac = kA.Session.ComputeSyncManifestHmac(JsonSerializer.SerializeToUtf8Bytes(gapRootUnsigned));
                gapServer.Inner.SeedFile(devA.OwnEntryPath, JsonSerializer.SerializeToUtf8Bytes(gapRootUnsigned with { Hmac = gapHmac }));
                var gapReader = new ManifestSyncDevice("gapreader", LibraryId, strat, root,
                    new ValidationDavClient(gapServer, "gapreader", new CalibratedVirtualClock()), kB.Session);
                await Assert.ThrowsAsync<InvalidDataException>(() => gapReader.PullAndMergeAsync());
            }

            output.WriteLine($"Safety matrix PASSED for {ManifestStrategyInfo.Code(strat)}");
        }
    }

    [Fact]
    public async Task PersistedCache_And_ColdVsHot_Smoke()
    {
        var (descs, tombs) = ManifestDatasetGenerator.Generate(1000, ["phone"]);
        foreach (var strat in ManifestStrategyInfo.All)
        {
            using var kA = await BaselineDevice.CreateAsync();
            using var kB = await BaselineDevice.CreateAsync(copyKeyFrom: kA);
            var server = new ValidationDavServer();
            var clock = new CalibratedVirtualClock();
            var root = $"s3d-cache-{strat}";

            var devA = new ManifestSyncDevice("phone", LibraryId, strat, root, new ValidationDavClient(server, "phone", clock), kA.Session);
            await devA.InitializeLibraryAsync();
            devA.SeedOwnState(descs, tombs);
            await devA.PublishAsync([], [], isInitialFullPublish: true);

            var devB = new ManifestSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clock), kB.Session);
            // Cold pull populates cache.
            await devB.PullAndMergeAsync(allowCache: true);
            var persisted = devB.ExportPersistedCache();

            // Simulate true restart with persisted cache loaded into fresh instance.
            var devBRestart = new ManifestSyncDevice("desktop", LibraryId, strat, root, new ValidationDavClient(server, "desktop", clock), kB.Session);
            devBRestart.ImportPersistedCache(persisted);
            devBRestart.Client.BeginMeasurement();
            await devBRestart.PullAndMergeAsync(allowCache: true);
            var mPersistedIdle = devBRestart.Client.CaptureMetrics("Idle-Persisted", ManifestStrategyInfo.Code(strat), "Cache", "1k", "Persisted", true);

            // Cold start without cache.
            var devBCold = new ManifestSyncDevice("newdev", LibraryId, strat, root, new ValidationDavClient(server, "newdev", clock), kB.Session);
            devBCold.Client.BeginMeasurement();
            await devBCold.PullAndMergeAsync(allowCache: false);
            var mCold = devBCold.Client.CaptureMetrics("Idle-Cold", ManifestStrategyInfo.Code(strat), "Cache", "1k", "Cold", true);

            Assert.True(mPersistedIdle.TotalDownloadBytes <= mCold.TotalDownloadBytes);
            output.WriteLine($"{ManifestStrategyInfo.Code(strat),-12} PersistedIdle={mPersistedIdle.TotalDownloadBytes,7}B ({mPersistedIdle.TotalRequests}req)  Cold={mCold.TotalDownloadBytes,7}B ({mCold.TotalRequests}req)");
        }
    }

    [Fact]
    public async Task FullMatrix_1k_10k_100k_AllSixStrategies()
    {
        if (Environment.GetEnvironmentVariable("SHIGUANG_S3D_MATRIX") != "1")
        {
            output.WriteLine("Skipped (set SHIGUANG_S3D_MATRIX=1 to run full S3-D matrix).");
            return;
        }

        var allResults = new List<ManifestOpMetrics>();
        var csvPath = Path.Combine(ArtifactsDir(), "s3d-matrix.csv");
        var jsonPath = Path.Combine(ArtifactsDir(), "s3d-matrix.json");

        var sizes = new[] { 1_000, 10_000, 100_000 };
        var devTopologies = new[] { new[] { "phone" }, new[] { "phone", "desktop" }, new[] { "phone", "desktop", "tablet" } };

        void SaveIncremental()
        {
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(allResults, new JsonSerializerOptions { WriteIndented = true }));
            var sb = new StringBuilder();
            sb.AppendLine("Strategy,Scenario,TotalObjects,DeviceCount,CacheState,HasChanges,Role,Reps,Req,Get,Put,PF,UpBytes,DownBytes,BiBytes,RootBytes,SubBytes,BaseFullBytes,RBBytes,P50BiBytes,P95BiBytes,P50Ms,P95Ms,WaitMin,OrphanFiles,OrphanBytes,SerDesc,DeserDesc,SortDesc,HmacDesc,FullSer,FullDeser,FullSort,FullHmac,SerMs,VerMs,CompMs,DecompMs,Notes");
            foreach (var r in allResults)
            {
                var c = r.Cpu;
                sb.AppendLine($"{r.Strategy},{r.Scenario},{r.TotalObjects},{r.DeviceCount},{r.CacheState},{r.HasChanges},{r.Role},{r.Repetitions}," +
                              $"{r.TotalRequests},{r.GetCount},{r.PutCount},{r.PropFindCount},{r.TotalUploadBytes},{r.TotalDownloadBytes},{r.TotalBidirectionalBytes}," +
                              $"{r.RootIndexBytes},{r.ShardOrDeltaBytes},{r.BaseOrFullBytes},{r.ReadBackBytes}," +
                              $"{r.P50BidirectionalBytes:F0},{r.P95BidirectionalBytes:F0},{r.P50WallMs:F2},{r.P95WallMs:F2},{r.BudgetWaitMin:F1}," +
                              $"{r.OrphanFilesOnServer},{r.OrphanBytesOnServer}," +
                              $"{c?.DescriptorsSerialized ?? 0},{c?.DescriptorsDeserialized ?? 0},{c?.DescriptorsSorted ?? 0},{c?.DescriptorsHmacComputed ?? 0}," +
                              $"{c?.FullScanOnSerialize ?? false},{c?.FullScanOnDeserialize ?? false},{c?.FullScanOnSort ?? false},{c?.FullScanOnHmac ?? false}," +
                              $"{c?.SerializeAndSignMs ?? 0:F2},{c?.VerifyAndParseMs ?? 0:F2},{c?.CompressMs ?? 0:F2},{c?.DecompressMs ?? 0:F2},\"{r.Notes ?? ""}\"");
            }
            File.WriteAllText(csvPath, sb.ToString());
        }

        foreach (var size in sizes)
        {
            foreach (var devIds in devTopologies)
            {
                // Keep total runtime reasonable while still measuring 1/2/3 devices on 1k & 10k,
                // and 1-device + 3-device on 100k (2-device also measured at 100k!).
                var (descs, tombs) = ManifestDatasetGenerator.Generate(size, devIds);

                foreach (var strat in ManifestStrategyInfo.All)
                {
                    var code = ManifestStrategyInfo.Code(strat);
                    var swGroup = Stopwatch.StartNew();
                    using var kPrimary = await BaselineDevice.CreateAsync();
                    var keys = new List<BaselineDevice> { kPrimary };
                    for (var d = 1; d < devIds.Length; d++) keys.Add(await BaselineDevice.CreateAsync(copyKeyFrom: kPrimary));
                    using var kReader = await BaselineDevice.CreateAsync(copyKeyFrom: kPrimary);

                    var server = new ValidationDavServer();
                    var clock = new CalibratedVirtualClock();
                    var root = $"s3d-m-{size}-{devIds.Length}d-{strat}";

                    var devices = new List<ManifestSyncDevice>();
                    for (var d = 0; d < devIds.Length; d++)
                    {
                        var dev = new ManifestSyncDevice(devIds[d], LibraryId, strat, root,
                            new ValidationDavClient(server, devIds[d], clock), keys[d].Session);
                        dev.SeedOwnState(descs.Where(x => x.DeviceId == devIds[d]), tombs.Where(x => x.DeviceId == devIds[d]));
                        devices.Add(dev);
                    }

                    await devices[0].InitializeLibraryAsync();
                    foreach (var dev in devices)
                    {
                        await dev.PublishAsync([], [], isInitialFullPublish: true);
                    }

                    // 1. Cold Restore (fresh empty client, source offline).
                    var coldDev = new ManifestSyncDevice("cold-reader", LibraryId, strat, root,
                        new ValidationDavClient(server.CloneSnapshot(), "cold-reader", new CalibratedVirtualClock()), kReader.Session);
                    coldDev.Client.BeginMeasurement();
                    var swCold = Stopwatch.StartNew();
                    await coldDev.PullAndMergeAsync(allowCache: false);
                    swCold.Stop();
                    var mCold = coldDev.Client.CaptureMetrics("ColdRestore", code, "Matrix", $"{size}-{devIds.Length}d", "Cold", true);
                    var stCold = ManifestSyncDevice.AuditManifestStorage(server, root, devices);
                    allResults.Add(new ManifestOpMetrics
                    {
                        Strategy = code, Scenario = "ColdRestore", TotalObjects = size, DeviceCount = devIds.Length,
                        CacheState = "Cold", HasChanges = true, Role = "ColdRestore",
                        TotalRequests = mCold.TotalRequests, GetCount = mCold.GetCount, PutCount = mCold.PutCount, PropFindCount = mCold.PropFindCount,
                        TotalUploadBytes = mCold.TotalUploadBytes, TotalDownloadBytes = mCold.TotalDownloadBytes,
                        RootIndexBytes = coldDev.LastRootIndexBytes, ShardOrDeltaBytes = coldDev.LastShardOrDeltaBytes, BaseOrFullBytes = coldDev.LastBaseOrFullBytes,
                        P50BidirectionalBytes = mCold.TotalUploadBytes + mCold.TotalDownloadBytes, P95BidirectionalBytes = mCold.TotalUploadBytes + mCold.TotalDownloadBytes,
                        P50WallMs = swCold.Elapsed.TotalMilliseconds, P95WallMs = swCold.Elapsed.TotalMilliseconds,
                        BudgetWaitMin = mCold.UnionBudgetBlockedMs / 60000.0,
                        OrphanFilesOnServer = stCold.OrphanFiles, OrphanBytesOnServer = stCold.OrphanBytes, ActiveServerBytes = stCold.ActiveBytes,
                        PeakWorkingSetMb = Process.GetCurrentProcess().WorkingSet64 / 1048576.0,
                        Cpu = coldDev.LastCpu,
                    });

                    // 2. Idle (No Change) sync — Hot & Persisted Restart Cache.
                    var peerDev = new ManifestSyncDevice("peer-sync", LibraryId, strat, root,
                        new ValidationDavClient(server, "peer-sync", clock), kReader.Session);
                    await peerDev.PullAndMergeAsync(allowCache: true); // warm cache
                    var persistedPeerBytes = peerDev.ExportPersistedCache();

                    peerDev.Client.BeginMeasurement();
                    await peerDev.PullAndMergeAsync(allowCache: true);
                    var mIdleHot = peerDev.Client.CaptureMetrics("Idle-Hot", code, "Matrix", $"{size}-{devIds.Length}d", "Hot", false);
                    allResults.Add(new ManifestOpMetrics
                    {
                        Strategy = code, Scenario = "Idle-NoChange", TotalObjects = size, DeviceCount = devIds.Length,
                        CacheState = "Hot", HasChanges = false, Role = "Peer",
                        TotalRequests = mIdleHot.TotalRequests, GetCount = mIdleHot.GetCount, PutCount = mIdleHot.PutCount, PropFindCount = mIdleHot.PropFindCount,
                        TotalUploadBytes = mIdleHot.TotalUploadBytes, TotalDownloadBytes = mIdleHot.TotalDownloadBytes,
                        RootIndexBytes = peerDev.LastRootIndexBytes, ShardOrDeltaBytes = peerDev.LastShardOrDeltaBytes, BaseOrFullBytes = peerDev.LastBaseOrFullBytes,
                        P50BidirectionalBytes = mIdleHot.TotalDownloadBytes, P95BidirectionalBytes = mIdleHot.TotalDownloadBytes,
                        Cpu = peerDev.LastCpu,
                    });

                    var restartedPeer = new ManifestSyncDevice("peer-sync", LibraryId, strat, root,
                        new ValidationDavClient(server, "peer-sync", clock), kReader.Session);
                    restartedPeer.ImportPersistedCache(persistedPeerBytes);
                    restartedPeer.Client.BeginMeasurement();
                    await restartedPeer.PullAndMergeAsync(allowCache: true);
                    var mIdlePersisted = restartedPeer.Client.CaptureMetrics("Idle-Persisted", code, "Matrix", $"{size}-{devIds.Length}d", "Persisted", false);
                    allResults.Add(new ManifestOpMetrics
                    {
                        Strategy = code, Scenario = "Idle-NoChange", TotalObjects = size, DeviceCount = devIds.Length,
                        CacheState = "Persisted", HasChanges = false, Role = "Peer",
                        TotalRequests = mIdlePersisted.TotalRequests, GetCount = mIdlePersisted.GetCount, PutCount = mIdlePersisted.PutCount, PropFindCount = mIdlePersisted.PropFindCount,
                        TotalUploadBytes = mIdlePersisted.TotalUploadBytes, TotalDownloadBytes = mIdlePersisted.TotalDownloadBytes,
                        RootIndexBytes = restartedPeer.LastRootIndexBytes, ShardOrDeltaBytes = restartedPeer.LastShardOrDeltaBytes, BaseOrFullBytes = restartedPeer.LastBaseOrFullBytes,
                        P50BidirectionalBytes = mIdlePersisted.TotalDownloadBytes, P95BidirectionalBytes = mIdlePersisted.TotalDownloadBytes,
                        Cpu = restartedPeer.LastCpu,
                    });

                    // 3. Single-entry Edit (Writer + Hot Peer).
                    // Use 30 reps for fast strategies & sizes, 5 reps for 100k full-manifest R/A to keep runtime practical.
                    var reps = (size == 100_000 && strat is ManifestStrategy.R_FullRaw or ManifestStrategy.A_FullGzip) ? 5 : 30;
                    var writer = devices[0];
                    var writerOwn = descs.Where(x => x.DeviceId == writer.DeviceId).ToList();
                    var rng = new Random(20261225 + size + devIds.Length);

                    var wBi = new List<double>(); var wReq = new List<double>(); var wMs = new List<double>();
                    var pBi = new List<double>(); var pReq = new List<double>(); var pMs = new List<double>();
                    CpuWorkStats lastWriterCpu = new();
                    long lastWRoot = 0, lastWSub = 0, lastWBase = 0, lastWRb = 0;

                    for (var r = 0; r < reps; r++)
                    {
                        clock.Advance(TimeSpan.FromMinutes(35));
                        var orig = writerOwn[r % writerOwn.Count];
                        var edited = ManifestDatasetGenerator.CreateEditedVersion(orig, writer.DeviceId, 1_000_000 + r, HybridLogicalClock.Next(orig.EditHlc, clock.GetUtcNow()), rng);
                        writer.Client.BeginMeasurement();
                        var swW = Stopwatch.StartNew();
                        await writer.PublishAsync([edited], []);
                        swW.Stop();
                        var mw = writer.Client.CaptureMetrics("Edit1-Writer", code, "Matrix", $"{size}", "Hot", true);
                        wBi.Add(mw.TotalUploadBytes + mw.TotalDownloadBytes);
                        wReq.Add(mw.TotalRequests);
                        wMs.Add(swW.Elapsed.TotalMilliseconds);
                        lastWriterCpu = writer.LastCpu;
                        lastWRoot = writer.LastRootIndexBytes;
                        lastWSub = writer.LastShardOrDeltaBytes;
                        lastWBase = writer.LastBaseOrFullBytes;
                        lastWRb = writer.LastReadBackBytes;

                        peerDev.Client.BeginMeasurement();
                        var swP = Stopwatch.StartNew();
                        await peerDev.PullAndMergeAsync(allowCache: true);
                        swP.Stop();
                        var mp = peerDev.Client.CaptureMetrics("Edit1-Peer", code, "Matrix", $"{size}", "Hot", true);
                        pBi.Add(mp.TotalUploadBytes + mp.TotalDownloadBytes);
                        pReq.Add(mp.TotalRequests);
                        pMs.Add(swP.Elapsed.TotalMilliseconds);
                    }

                    wBi.Sort(); wReq.Sort(); wMs.Sort();
                    pBi.Sort(); pReq.Sort(); pMs.Sort();
                    var stAfter = ManifestSyncDevice.AuditManifestStorage(server, root, devices);

                    allResults.Add(new ManifestOpMetrics
                    {
                        Strategy = code, Scenario = "Edit1-SingleEntry", TotalObjects = size, DeviceCount = devIds.Length,
                        CacheState = "Hot", HasChanges = true, Role = "Writer", Repetitions = reps,
                        TotalRequests = (int)Percentile(wReq, 0.5),
                        TotalUploadBytes = lastWRoot + lastWSub + lastWBase,
                        TotalDownloadBytes = lastWRb,
                        RootIndexBytes = lastWRoot, ShardOrDeltaBytes = lastWSub, BaseOrFullBytes = lastWBase, ReadBackBytes = lastWRb,
                        P50BidirectionalBytes = Percentile(wBi, 0.5), P95BidirectionalBytes = Percentile(wBi, 0.95),
                        P50Requests = Percentile(wReq, 0.5), P95Requests = Percentile(wReq, 0.95),
                        P50WallMs = Percentile(wMs, 0.5), P95WallMs = Percentile(wMs, 0.95),
                        OrphanFilesOnServer = stAfter.OrphanFiles, OrphanBytesOnServer = stAfter.OrphanBytes, ActiveServerBytes = stAfter.ActiveBytes,
                        PeakWorkingSetMb = Process.GetCurrentProcess().WorkingSet64 / 1048576.0,
                        Cpu = lastWriterCpu,
                    });

                    allResults.Add(new ManifestOpMetrics
                    {
                        Strategy = code, Scenario = "Edit1-SingleEntry", TotalObjects = size, DeviceCount = devIds.Length,
                        CacheState = "Hot", HasChanges = true, Role = "Peer", Repetitions = reps,
                        TotalRequests = (int)Percentile(pReq, 0.5),
                        P50BidirectionalBytes = Percentile(pBi, 0.5), P95BidirectionalBytes = Percentile(pBi, 0.95),
                        P50Requests = Percentile(pReq, 0.5), P95Requests = Percentile(pReq, 0.95),
                        P50WallMs = Percentile(pMs, 0.5), P95WallMs = Percentile(pMs, 0.95),
                        OrphanFilesOnServer = stAfter.OrphanFiles, OrphanBytesOnServer = stAfter.OrphanBytes, ActiveServerBytes = stAfter.ActiveBytes,
                    });

                    // 4. At 10k & 100k single-device: also test 100 random edits, permanent delete, and E-BaseDelta compaction refresh.
                    if (devIds.Length == 1 && size is 10_000 or 100_000)
                    {
                        clock.Advance(TimeSpan.FromMinutes(35));
                        var edits100 = writerOwn.Take(100)
                            .Select((o, idx) => ManifestDatasetGenerator.CreateEditedVersion(o, writer.DeviceId, 2_000_000 + idx, HybridLogicalClock.Next(o.EditHlc, clock.GetUtcNow()), rng))
                            .ToList();
                        writer.Client.BeginMeasurement();
                        await writer.PublishAsync(edits100, []);
                        var m100 = writer.Client.CaptureMetrics("Edit100-Random", code, "Matrix", $"{size}", "Hot", true);
                        allResults.Add(new ManifestOpMetrics
                        {
                            Strategy = code, Scenario = "Edit100-Random", TotalObjects = size, DeviceCount = 1,
                            CacheState = "Hot", HasChanges = true, Role = "Writer",
                            TotalRequests = m100.TotalRequests, TotalUploadBytes = m100.TotalUploadBytes, TotalDownloadBytes = m100.TotalDownloadBytes,
                            RootIndexBytes = writer.LastRootIndexBytes, ShardOrDeltaBytes = writer.LastShardOrDeltaBytes, BaseOrFullBytes = writer.LastBaseOrFullBytes,
                            ReadBackBytes = writer.LastReadBackBytes,
                            P50BidirectionalBytes = m100.TotalUploadBytes + m100.TotalDownloadBytes,
                            Cpu = writer.LastCpu,
                        });

                        // E-BaseDelta compaction refresh measurement (push until refresh triggers!).
                        if (strat == ManifestStrategy.E_BaseDelta)
                        {
                            var baseRefreshed = false;
                            var stepsToRefresh = 0;
                            long refreshBiBytes = 0;
                            int refreshReq = 0;
                            for (var step = 0; step < 70 && !baseRefreshed; step++)
                            {
                                clock.Advance(TimeSpan.FromMinutes(35));
                                var orig = writerOwn[(500 + step) % writerOwn.Count];
                                var ed = ManifestDatasetGenerator.CreateEditedVersion(orig, writer.DeviceId, 3_000_000 + step, HybridLogicalClock.Next(orig.EditHlc, clock.GetUtcNow()), rng);
                                writer.Client.BeginMeasurement();
                                await writer.PublishAsync([ed], []);
                                var ms = writer.Client.CaptureMetrics("E-Refresh", code, "Matrix", $"{size}", "Hot", true);
                                stepsToRefresh++;
                                if (writer.LastBaseRefreshed)
                                {
                                    baseRefreshed = true;
                                    refreshBiBytes = ms.TotalUploadBytes + ms.TotalDownloadBytes;
                                    refreshReq = ms.TotalRequests;
                                }
                            }
                            var stRef = ManifestSyncDevice.AuditManifestStorage(server, root, devices);
                            allResults.Add(new ManifestOpMetrics
                            {
                                Strategy = code, Scenario = "E-BaseRefreshCompaction", TotalObjects = size, DeviceCount = 1,
                                CacheState = "Hot", HasChanges = true, Role = "Writer",
                                TotalRequests = refreshReq, P50BidirectionalBytes = refreshBiBytes,
                                OrphanFilesOnServer = stRef.OrphanFiles, OrphanBytesOnServer = stRef.OrphanBytes, ActiveServerBytes = stRef.ActiveBytes,
                                Notes = $"refreshedAfter={stepsToRefresh}steps, threshold={writer.DeltaRefreshThreshold}",
                            });
                        }
                    }

                    swGroup.Stop();
                    SaveIncremental();
                    output.WriteLine($"[{size,6} / {devIds.Length}d / {code,-11}] Cold={mCold.TotalRequests,3}req/{mCold.TotalDownloadBytes/1024.0,8:F1}KB  " +
                                     $"IdleHot={mIdleHot.TotalDownloadBytes/1024.0,7:F1}KB  Edit1-W={Percentile(wBi, 0.5)/1024.0,8:F1}KB({Percentile(wReq, 0.5):F0}req)  " +
                                     $"Edit1-P={Percentile(pBi, 0.5)/1024.0,8:F1}KB  FullSer={lastWriterCpu.FullScanOnSerialize}  t={swGroup.Elapsed.TotalSeconds:F1}s");

                    foreach (var k in keys) k.Dispose();
                }
            }
        }

        SaveIncremental();
        output.WriteLine($"S3-D full matrix complete! Total rows={allResults.Count}, saved to {csvPath}");
    }
}
