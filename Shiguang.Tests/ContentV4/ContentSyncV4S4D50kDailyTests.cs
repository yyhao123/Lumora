using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S4-D-50k Scenario 2: 50,000 real encrypted entries in SQLite with consistent
/// V4 baseline (fixture setup separated from measured operations). Benchmarks
/// hot idle, cold/reopen idle, add 1, edit 1, soft-delete 1, edit 100, and peer
/// incremental receive — compared against a 1,000-entry library performing the
/// exact same operations. Also captures EXPLAIN QUERY PLAN for production SQL.
/// </summary>
public sealed class ContentSyncV4S4D50kDailyTests(ITestOutputHelper output)
{
    private sealed record OpMeasurement(
        string Op,
        string Outcome,
        long WallMs,
        long Requests,
        long BytesUp,
        long BytesDown,
        long V4Queries,
        int FullScanVisited,
        int DirtyPrepared,
        int DescriptorsDeserialized,
        int FullMerges,
        int Pushed,
        int Pulled,
        double WorkingSetMb);

    private static async Task<(List<Guid> EntryIds, double AvgUtf8Bytes)> SeedSyncedLibraryAsync(
        V4TestDevice phone, DiskBackedV4WebDavClient server, int count, int seed)
    {
        var rng = new Random(seed);
        var ids = new List<Guid>(count);
        long totalUtf8 = 0;
        var devId = await phone.EnsureDeviceIdAsync();
        var libId = Guid.NewGuid().ToString("D").ToLowerInvariant();

        // Initialize V4 library marker via real engine.
        var init = await phone.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir })
            .InitializeLibraryAsync(libId);
        Assert.Equal(ContentSyncV4Outcome.Completed, init.Outcome);

        var ctxKey = SyncV4ContextKey.Compute(server.ServerBindingFingerprint, libId, phone.Session.SyncKeyFingerprint);
        var now = DateTimeOffset.UtcNow.ToString("O");
        var baseDescriptors = new List<ContentV4Descriptor>(count);
        var baseCandidates = new List<SyncV4CandidateRow>(count);

        string bookId;
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var bk = conn.CreateCommand();
            bk.CommandText = "SELECT Id FROM DiaryBooks ORDER BY CreatedAt LIMIT 1;";
            bookId = (string)(await bk.ExecuteScalarAsync())!;

            const int batchSize = 1000;
            var baseDate = new DateOnly(2020, 1, 1);
            for (var start = 0; start < count; start += batchSize)
            {
                var end = Math.Min(count, start + batchSize);
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

                await using var entryCmd = conn.CreateCommand();
                entryCmd.Transaction = tx;
                entryCmd.CommandText = """
                    INSERT INTO DiaryEntries
                        (Id, Title, Content, DiaryDate, BookId, CategoryId, Mood, Weather,
                         IsPinned, IsFavorite, DeletedAt, WordCount, CreatedAt, UpdatedAt,
                         EditorMode, Encryption, DirectoryId, Source)
                    VALUES
                        ($id, $title, $content, $date, $book, NULL, NULL, NULL,
                         0, 0, NULL, $wc, $now, $now, 1, 1, $dir, 'user');
                    """;
                var pId = entryCmd.Parameters.Add("$id", SqliteType.Text);
                var pTitle = entryCmd.Parameters.Add("$title", SqliteType.Text);
                var pContent = entryCmd.Parameters.Add("$content", SqliteType.Text);
                var pDate = entryCmd.Parameters.Add("$date", SqliteType.Text);
                entryCmd.Parameters.AddWithValue("$book", bookId);
                var pWc = entryCmd.Parameters.Add("$wc", SqliteType.Integer);
                entryCmd.Parameters.AddWithValue("$now", now);
                entryCmd.Parameters.AddWithValue("$dir", DirectoryDefaults.LifeDiaryId.ToString());

                await using var stateCmd = conn.CreateCommand();
                stateCmd.Transaction = tx;
                stateCmd.CommandText = """
                    INSERT INTO SyncState
                        (ObjectType, ObjectId, SemanticHash, LastSyncedHash, ParentHash,
                         EditHlc, DeviceId, Dirty, ChangeKind)
                    VALUES
                        ('entry', $oid, $h, $h, NULL, $hlc, $dev, 0, 'baseline');
                    """;
                var psId = stateCmd.Parameters.Add("$oid", SqliteType.Text);
                var psH = stateCmd.Parameters.Add("$h", SqliteType.Text);
                var psHlc = stateCmd.Parameters.Add("$hlc", SqliteType.Integer);
                stateCmd.Parameters.AddWithValue("$dev", devId);

                await using var candCmd = conn.CreateCommand();
                candCmd.Transaction = tx;
                candCmd.CommandText = """
                    INSERT INTO SyncRemoteCandidates
                        (ContextKey, DeviceId, ObjectType, ObjectId, BaseGen, SourceDeltaSeq,
                         SemanticHash, ParentHash, PublishSeq, EditHlc, Deleted, IsTombstone,
                         LocJson, PayloadJson, AncJson, ExtJson)
                    VALUES
                        ($ctx, $dev, 'entry', $oid, 1, 0, $h, NULL, $seq, $hlc, 0, 0,
                         $loc, NULL, NULL, NULL);
                    """;
                candCmd.Parameters.AddWithValue("$ctx", ctxKey);
                candCmd.Parameters.AddWithValue("$dev", devId);
                var pcId = candCmd.Parameters.Add("$oid", SqliteType.Text);
                var pcH = candCmd.Parameters.Add("$h", SqliteType.Text);
                var pcSeq = candCmd.Parameters.Add("$seq", SqliteType.Integer);
                var pcHlc = candCmd.Parameters.Add("$hlc", SqliteType.Integer);
                var pcLoc = candCmd.Parameters.Add("$loc", SqliteType.Text);

                for (var i = start; i < end; i++)
                {
                    var id = Guid.NewGuid();
                    var oid = id.ToString("D").ToLowerInvariant();
                    var title = $"知识条目 {i + 1:D5}";
                    // Representative real encrypted Markdown body (~1 KiB average UTF-8).
                    var body = $"# {title}\n\n今天记录了第 {i + 1} 条知识笔记，包含一些随机摘要：{rng.Next():X8}-{rng.Next():X8}。\n" +
                               "在本地使用 AES-256-GCM 真实加密存储，用于验证五万篇规模下的日常增量同步性能。\n" +
                               new string('文', 180 + (i % 120));
                    totalUtf8 += Encoding.UTF8.GetByteCount(body);

                    var envelope = phone.Session.EncryptContent(id, body);
                    var semHash = phone.Session.ComputeSyncSemanticHash("shiguang/diary-sync/entry", Encoding.UTF8.GetBytes($"{oid}:{body.Length}:{i}"));
                    var fakeSha = SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes($"seed-loc-{oid}"));
                    var locJson = $"{{\"k\":\"entry\",\"len\":{envelope.Length},\"sha\":\"{fakeSha}\"}}";
                    var hlc = (i + 1) * 10L;

                    pId.Value = id.ToString();
                    pTitle.Value = title;
                    pContent.Value = envelope;
                    pDate.Value = baseDate.AddDays(i % 2000).ToString("yyyy-MM-dd");
                    pWc.Value = body.Length;
                    await entryCmd.ExecuteNonQueryAsync();

                    psId.Value = oid;
                    psH.Value = semHash;
                    psHlc.Value = hlc;
                    await stateCmd.ExecuteNonQueryAsync();

                    pcId.Value = oid;
                    pcH.Value = semHash;
                    pcSeq.Value = i + 1;
                    pcHlc.Value = hlc;
                    pcLoc.Value = locJson;
                    await candCmd.ExecuteNonQueryAsync();

                    ids.Add(id);
                }

                await tx.CommitAsync();
                if (count >= 10000 && (end % 10000 == 0 || end == count))
                {
                    S4DArtifacts.AppendProgress("50k_daily", "seed_fixture", end, count, 0, 0, 0, 0);
                }
            }

            // Create minimal consistent remote root matching the baseline.
            var unsignedRoot = new ContentRootV4
            {
                LibraryId = libId,
                DeviceId = devId,
                KeyFingerprint = phone.Session.SyncKeyFingerprint,
                RootRevision = 1,
                PrevRootSha256 = null,
                Retired = false,
                MaxPublishSeq = count,
                BaseRef = null,
                Deltas = [],
                Hmac = "",
            };
            var signedRoot = ContentManifestV4.SignRoot(unsignedRoot, phone.Session);
            var rootBytes = ContentManifestV4.SerializeRoot(signedRoot);
            var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);
            await server.PutAsync(ContentManifestV4Paths.RootPath(devId), rootBytes, WebDavWriteCondition.None);

            await phone.V4Store.UpdateObservedRootAsync(ctxKey, devId, 1, rootSha, retired: false);
            await using var updDev = conn.CreateCommand();
            updDev.CommandText = "UPDATE SyncRemoteDevices SET AppliedRootRev = 1, AppliedDeltaSeq = 0 WHERE ContextKey = $ctx AND DeviceId = $dev;";
            updDev.Parameters.AddWithValue("$ctx", ctxKey);
            updDev.Parameters.AddWithValue("$dev", devId);
            await updDev.ExecuteNonQueryAsync();
        }

        // Note: baseline is strictly a fixture for daily incremental benchmarks,
        // NOT counted as a 50k full upload or fresh-device cold restore.
        return (ids, totalUtf8 / (double)count);
    }

    private static async Task<List<OpMeasurement>> RunDailySuiteAsync(
        V4TestDevice phone, V4TestDevice peer, DiskBackedV4WebDavClient server, List<Guid> ids)
    {
        var results = new List<OpMeasurement>();
        var sharedCache = new WebDavCollectionCache(server.ServerBindingFingerprint);
        var peerCache = new WebDavCollectionCache(server.ServerBindingFingerprint);
        var opts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            PrepareBatchSize = 500,
            EnableSnapshots = true,
            CollectionCache = sharedCache,
        };

        async Task<OpMeasurement> MeasureAsync(string opName, Func<Task> prepareAction, bool runOnPeer = false)
        {
            await prepareAction();
            server.ResetCounters();
            phone.V4Store.ResetQueryCount();
            var target = runOnPeer ? peer : phone;
            var targetOpts = runOnPeer
                ? new ContentSyncV4Options { NoBackupDirectory = peer.NoBackupDir, CollectionCache = peerCache }
                : opts;
            var sw = Stopwatch.StartNew();
            var res = await target.CreateEngine(targetOpts).SyncRoundAsync();
            sw.Stop();
            return new OpMeasurement(
                opName,
                res.Outcome.ToString(),
                sw.ElapsedMilliseconds,
                server.TotalRequests,
                server.BytesUploaded,
                server.BytesDownloaded,
                phone.V4Store.QueryCount,
                res.Metrics.FullScanObjectsVisited,
                res.Metrics.DirtyPreparedObjects,
                res.Metrics.DescriptorsDeserialized,
                res.Metrics.FullMergesExecuted,
                res.Metrics.PushedCount,
                res.Metrics.PulledCount,
                Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1));
        }

        // 1. Hot idle
        results.Add(await MeasureAsync("hot_idle", () => Task.CompletedTask));

        // 2. Cold/reopen idle
        results.Add(await MeasureAsync("cold_reopen_idle", () => phone.ReopenAsync()));

        // 3. Add 1 entry
        Guid addedId = Guid.Empty;
        results.Add(await MeasureAsync("add_1", async () =>
        {
            var e = await phone.SaveEntryAsync("新增日记", "今天新增了一篇日记，验证五万篇库下只处理脏项。");
            addedId = e.Id;
        }));

        // 4. Edit 1 entry (the newly added one, so its real semanticHash matches SyncState)
        results.Add(await MeasureAsync("edit_1", async () =>
        {
            await phone.SaveEntryAsync("新增日记（已修改）", "修改单篇内容，验证 O(1) 增量路径。", id: addedId);
        }));

        // 5. Soft-delete 1 entry
        results.Add(await MeasureAsync("soft_delete_1", async () =>
        {
            await phone.DiaryRepo.DeleteAsync(addedId);
        }));

        // 6. Add & sync 100 entries
        var batchIds = new List<Guid>(100);
        results.Add(await MeasureAsync("add_and_sync_100", async () =>
        {
            for (var i = 0; i < 100; i++)
            {
                var e = await phone.SaveEntryAsync($"批量 {i}", $"批量条目正文 {i} " + new string('x', 200));
                batchIds.Add(e.Id);
            }
        }));

        // 6b. Truly edit those 100 ALREADY-SYNCED records and verify peer receives exact updated versions with NO extra inserts!
        var countBeforeEdit100 = await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM DiaryEntries;");
        results.Add(await MeasureAsync("edit_100_existing", async () =>
        {
            for (var i = 0; i < batchIds.Count; i++)
            {
                await phone.SaveEntryAsync($"批量 {i}（已修订）", $"修订后的真实正文内容 {i} " + new string('y', 200), id: batchIds[i]);
            }
        }));
        var countAfterEdit100 = await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM DiaryEntries;");
        Assert.Equal(countBeforeEdit100, countAfterEdit100);

        // Verify peer converges on edited contents (spot-check all 100 edited entries).
        var peerEditPull = await peer.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = peer.NoBackupDir, CollectionCache = peerCache }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, peerEditPull.Outcome);
        for (var i = 0; i < batchIds.Count; i++)
        {
            var pe = await peer.DiaryRepo.GetByIdAsync(batchIds[i]);
            Assert.NotNull(pe);
            Assert.Equal($"批量 {i}（已修订）", pe!.Title);
            Assert.StartsWith($"修订后的真实正文内容 {i} ", pe.Content);
        }

        // 7. Peer edits 1 entry -> phone receives incremental delta
        var peerEntry = await peer.SaveEntryAsync("对端新笔记", "来自另一台设备的单篇增量。");
        var peerPush = await peer.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = peer.NoBackupDir }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, peerPush.Outcome);

        results.Add(await MeasureAsync("peer_incremental_receive_1", () => Task.CompletedTask));
        Assert.NotNull(await phone.DiaryRepo.GetByIdAsync(peerEntry.Id));

        return results;
    }

    private static async Task<Dictionary<string, List<string>>> CollectQueryPlansAsync(V4TestDevice phone)
    {
        var plans = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString());
        await conn.OpenAsync();

        var queries = new Dictionary<string, string>
        {
            ["dirty_select"] = "SELECT ObjectType, ObjectId, ChangeKind FROM SyncState WHERE Dirty = 1 ORDER BY ObjectType, ObjectId LIMIT 500;",
            ["candidate_by_key"] = "SELECT * FROM SyncRemoteCandidates WHERE ContextKey = 'x' AND ObjectType = 'entry' AND ObjectId = 'y';",
            ["pending_queue"] = "SELECT * FROM SyncPendingApplies WHERE ContextKey = 'x' AND Status IN ('pending','downloading') ORDER BY SourceDeltaSeq LIMIT 256;",
            ["snapshot_uncovered_count"] = "SELECT COUNT(*) FROM SyncSnapshotUncovered WHERE ContextKey = 'x' AND DeviceId = 'y';",
        };

        foreach (var (name, sql) in queries)
        {
            var lines = new List<string>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                lines.Add(reader.GetString(3));
            }

            plans[name] = lines;
        }

        return plans;
    }

    [Fact]
    public async Task S4D_50k_DailyIncremental_Vs_1k_Baseline()
    {
        // 1k comparison library
        using var server1k = new DiskBackedV4WebDavClient();
        using var phone1k = await V4TestDevice.CreateAsync(server1k);
        var (ids1k, avg1k) = await SeedSyncedLibraryAsync(phone1k, server1k, 1_000, seed: 1001);
        using var peer1k = await V4TestDevice.CreateAsync(server1k, joinFrom: phone1k);
        var metrics1k = await RunDailySuiteAsync(phone1k, peer1k, server1k, ids1k);

        // 50k real encrypted library
        using var server50k = new DiskBackedV4WebDavClient();
        using var phone50k = await V4TestDevice.CreateAsync(server50k);
        var seedSw = Stopwatch.StartNew();
        var (ids50k, avg50k) = await SeedSyncedLibraryAsync(phone50k, server50k, 50_000, seed: 50001);
        seedSw.Stop();
        using var peer50k = await V4TestDevice.CreateAsync(server50k, joinFrom: phone50k);
        var metrics50k = await RunDailySuiteAsync(phone50k, peer50k, server50k, ids50k);
        var plans = await CollectQueryPlansAsync(phone50k);

        // Assert zero full-table scan / zero deserialization invariants on 50k!
        var hotIdle = metrics50k.Single(m => m.Op == "hot_idle");
        var coldIdle = metrics50k.Single(m => m.Op == "cold_reopen_idle");
        var edit1 = metrics50k.Single(m => m.Op == "edit_1");

        Assert.Equal("NoChange", hotIdle.Outcome);
        Assert.Equal(0, hotIdle.DescriptorsDeserialized);
        Assert.Equal(0, hotIdle.FullMerges);
        Assert.Equal("NoChange", coldIdle.Outcome);
        Assert.Equal(0, coldIdle.DescriptorsDeserialized);
        Assert.Equal(0, coldIdle.FullMerges);
        Assert.Equal(0, edit1.FullScanVisited);
        Assert.Equal(1, edit1.DirtyPrepared);

        foreach (var m in metrics50k)
        {
            output.WriteLine($"50k {m.Op,-26}: {m.Outcome,-10} {m.WallMs,5}ms req={m.Requests,2} up={m.BytesUp,7}B dn={m.BytesDown,6}B fullScan={m.FullScanVisited} dirtyPrep={m.DirtyPrepared} descDeser={m.DescriptorsDeserialized} fullMerge={m.FullMerges}");
        }

        S4DArtifacts.WriteJsonAtomic("s4d-50k-daily.json", new
        {
            scenario = "50k_daily_incremental_vs_1k",
            note = "50,000 real encrypted entries seeded as a fixture with consistent baseline (NOT counted as 50k full upload/restore).",
            seed50kMs = seedSw.ElapsedMilliseconds,
            avgUtf8Bytes1k = Math.Round(avg1k, 1),
            avgUtf8Bytes50k = Math.Round(avg50k, 1),
            baseline1k = metrics1k,
            library50k = metrics50k,
            explainQueryPlans = plans,
        });
    }
}
