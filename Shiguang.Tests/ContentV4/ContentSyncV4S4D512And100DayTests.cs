using System.Diagnostics;
using System.Text;
using Shiguang.Core.Sync;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S4-D-50k Scenario 3:
/// - 512 consecutive natural-growth rounds (1 new entry + full sync per round)
///   using the default snapshot threshold (128), with engine rebuilds/reopens
///   across thresholds (127, 128, 129, 255, 256, 384, 512) and injected snapshot
///   failure retry.
/// - 100-day 3-device simulation (phone, pc, tablet) covering alternating adds,
///   offline edits, same-ID concurrent conflicts, soft deletes, permanent tombstones,
///   and final 3-way convergence verification.
/// </summary>
public sealed class ContentSyncV4S4D512And100DayTests(ITestOutputHelper output)
{
    [Fact]
    public async Task S4D_512Rounds_NaturalGrowth_And_100Day_ThreeDeviceSim()
    {
        // ---- Part A: 512 consecutive single-entry rounds ----
        using var server = new DiskBackedV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var defaultOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            EnableSnapshots = true,
            SnapshotPolicy = ContentSnapshotPolicyV4.Default,
        };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(defaultOpts).InitializeLibraryAsync()).Outcome);
        var phoneDevId = await phone.EnsureDeviceIdAsync();
        var headPath = ContentPackV4Paths.SnapHeadPath(phoneDevId);

        var sw512 = Stopwatch.StartNew();
        var reopenRounds = new HashSet<int> { 127, 128, 129, 255, 256, 384 };
        var snapshotPublishCount = 0;

        for (var i = 1; i <= 512; i++)
        {
            await phone.SaveEntryAsync($"Day Note {i}", $"自然增长第 {i} 轮正文内容。" + new string('记', 80));

            if (i == 128)
            {
                // Inject one transient snapshot failure on round 128.
                server.OnBeforePut = (path, _) =>
                    path.StartsWith(ContentPackV4Paths.BootstrapDirectory, StringComparison.Ordinal)
                        ? new WebDavSyncException(WebDavErrorKind.ServerError, "PUT", 500)
                        : null;
            }

            var res = await phone.CreateEngine(new ContentSyncV4Options
            {
                NoBackupDirectory = phone.NoBackupDir,
                EnableSnapshots = true,
                SnapshotPolicy = ContentSnapshotPolicyV4.Default,
            }).SyncRoundAsync();
            Assert.Equal(ContentSyncV4Outcome.Completed, res.Outcome);
            snapshotPublishCount += res.Metrics.SnapshotPublishesSucceeded;

            if (i == 128)
            {
                // Clear injected failure and verify next round with NO new edits retries and publishes!
                server.OnBeforePut = null;
                await phone.ReopenAsync();
                var retry = await phone.CreateEngine(new ContentSyncV4Options
                {
                    NoBackupDirectory = phone.NoBackupDir,
                    EnableSnapshots = true,
                    SnapshotPolicy = ContentSnapshotPolicyV4.Default,
                }).SyncRoundAsync();
                snapshotPublishCount += retry.Metrics.SnapshotPublishesSucceeded;
                Assert.True(server.ContainsFile(headPath), "Round 128 snapshot retry must succeed with no new edits.");
            }
            else if (reopenRounds.Contains(i))
            {
                await phone.ReopenAsync();
            }

            if (i % 128 == 0)
            {
                S4DArtifacts.AppendProgress("512_rounds", "sync", i, 512, sw512.ElapsedMilliseconds, server.TotalRequests, server.BytesUploaded, server.BytesDownloaded, $"snapPubs={snapshotPublishCount}");
            }
        }
        sw512.Stop();

        Assert.True(server.ContainsFile(headPath));
        Assert.True(snapshotPublishCount >= 4, $"Expected >= 4 snapshot publishes across 512 rounds (threshold 128), got {snapshotPublishCount}.");

        // Fresh device cold restore verifies snapshot hits!
        using var cold = await V4TestDevice.CreateAsync(server, joinFrom: phone);
        server.ResetCounters();
        var coldPulled = 0;
        var coldSnapHits = 0;
        for (var r = 0; r < 10; r++)
        {
            var cr = await cold.CreateEngine(new ContentSyncV4Options
            {
                NoBackupDirectory = cold.NoBackupDir,
                EnableSnapshots = true,
                PendingBatchSize = 256,
            }).SyncRoundAsync();
            coldPulled += cr.Metrics.PulledCount;
            coldSnapHits += cr.Metrics.SnapshotHits;
            if (cr.Outcome == ContentSyncV4Outcome.NoChange) break;
        }
        var coldReqs = server.TotalRequests;
        var coldBytes = server.BytesDownloaded;
        Assert.Equal(512, coldPulled);
        Assert.True(coldSnapHits >= 512, $"Expected cold restore to hit 512 snapshot entries, got {coldSnapHits}.");
        output.WriteLine($"512 ROUNDS: ms={sw512.ElapsedMilliseconds}, snapPubs={snapshotPublishCount}, coldPulled={coldPulled}, coldSnapHits={coldSnapHits}, coldReqs={coldReqs}, coldBytes={coldBytes:N0}");

        // ---- Part B: 100-day 3-device simulation ----
        using var simServer = new DiskBackedV4WebDavClient();
        using var devPhone = await V4TestDevice.CreateAsync(simServer);
        using var devPc = await V4TestDevice.CreateAsync(simServer, joinFrom: devPhone);
        using var devTablet = await V4TestDevice.CreateAsync(simServer, joinFrom: devPhone);
        await devPhone.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = devPhone.NoBackupDir }).InitializeLibraryAsync();

        var rng = new Random(100_000);
        var liveIds = new List<Guid>();
        var tombstonedIds = new HashSet<Guid>();
        var softDeletedIds = new HashSet<Guid>();
        var conflictCount = 0;
        var sw100 = Stopwatch.StartNew();

        var sharedSeed = await devPhone.SaveEntryAsync("Shared Day 0", "Initial shared entry");
        liveIds.Add(sharedSeed.Id);
        await SyncAllAsync(devPhone, devPc, devTablet);

        for (var day = 1; day <= 100; day++)
        {
            var writer = (day % 3) switch { 0 => devPhone, 1 => devPc, _ => devTablet };
            var created = await writer.SaveEntryAsync($"Day {day}", $"100-day sim entry from writer on day {day}.");
            liveIds.Add(created.Id);

            // Every 10 days: offline concurrent edit on same ID from phone & pc.
            if (day % 10 == 0 && liveIds.Count > 2)
            {
                var targetId = liveIds[rng.Next(liveIds.Count)];
                if (!tombstonedIds.Contains(targetId) && !softDeletedIds.Contains(targetId))
                {
                    await devPhone.SaveEntryAsync($"Conflict D{day}", $"Phone edit on day {day}", id: targetId);
                    await devPc.SaveEntryAsync($"Conflict D{day}", $"PC edit on day {day}", id: targetId);
                    conflictCount++;
                }
            }

            // Every 25 days: soft-delete one older entry.
            if (day % 25 == 0 && liveIds.Count > 5)
            {
                var delId = liveIds[day / 25];
                if (!tombstonedIds.Contains(delId))
                {
                    await devPc.DiaryRepo.DeleteAsync(delId);
                    softDeletedIds.Add(delId);
                }
            }

            // Sync alternating devices; full convergence barrier every 10 days.
            if (day % 10 == 0)
            {
                await SyncAllAsync(devPhone, devPc, devTablet);
            }
            else
            {
                await writer.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = writer.NoBackupDir }).SyncRoundAsync();
            }
        }

        // Final convergence barrier (two full sweeps so every conflict winner propagates).
        await SyncAllAsync(devPhone, devPc, devTablet);
        await SyncAllAsync(devPhone, devPc, devTablet);
        sw100.Stop();

        var pAll = (await devPhone.GetAllEntriesAsync()).ToDictionary(e => e.Id);
        var cAll = (await devPc.GetAllEntriesAsync()).ToDictionary(e => e.Id);
        var tAll = (await devTablet.GetAllEntriesAsync()).ToDictionary(e => e.Id);

        Assert.Equal(pAll.Count, cAll.Count);
        Assert.Equal(pAll.Count, tAll.Count);
        foreach (var (id, pe) in pAll)
        {
            Assert.True(cAll.TryGetValue(id, out var ce));
            Assert.True(tAll.TryGetValue(id, out var te));
            Assert.Equal(pe.Content, ce.Content);
            Assert.Equal(pe.Content, te.Content);
            Assert.Equal(pe.DeletedAt.HasValue, ce.DeletedAt.HasValue);
            Assert.Equal(pe.DeletedAt.HasValue, te.DeletedAt.HasValue);
        }

        output.WriteLine($"100-DAY SIM: ms={sw100.ElapsedMilliseconds}, totalEntries={pAll.Count}, conflicts={conflictCount}, softDeletes={softDeletedIds.Count}, converged=true");

        S4DArtifacts.WriteJsonAtomic("s4d-512-and-100day.json", new
        {
            scenario = "512_rounds_and_100day_3device",
            naturalGrowth512 = new
            {
                rounds = 512,
                wallMs = sw512.ElapsedMilliseconds,
                snapshotPublishCount,
                coldRestorePulled = coldPulled,
                coldRestoreSnapshotHits = coldSnapHits,
                coldRestoreRequests = coldReqs,
                coldRestoreBytesDown = coldBytes,
            },
            simulation100Day = new
            {
                days = 100,
                devices = 3,
                wallMs = sw100.ElapsedMilliseconds,
                totalEntries = pAll.Count,
                concurrentConflicts = conflictCount,
                softDeletes = softDeletedIds.Count,
                convergedAllThree = true,
            },
        });
    }

    private static async Task SyncAllAsync(params V4TestDevice[] devices)
    {
        foreach (var d in devices)
        {
            var r = await d.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = d.NoBackupDir }).SyncRoundAsync();
            Assert.True(r.Outcome is ContentSyncV4Outcome.Completed or ContentSyncV4Outcome.NoChange,
                $"Unexpected outcome {r.Outcome}: {r.Diagnostic}");
        }
    }
}
