using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S4-D-50k Scenario 1: 10,000 realistic mixed Chinese/Markdown entries
/// (average UTF-8 body ~10 KiB), full production upload to disk-backed WebDAV,
/// fresh-device cold restore with ID-by-ID oracle verification, and restart idle check.
/// </summary>
public sealed class ContentSyncV4S4D10kScaleTests(ITestOutputHelper output)
{
    private static readonly string[] ChineseParagraphs =
    [
        "今天早上的阳光透过窗帘照在书桌上，空气里有淡淡的咖啡香气。翻开笔记本，记下这一周读完的技术书摘录与灵感。",
        "下午在公园散步时看到湖面吹起细碎的涟漪，忽然想起之前关于个人知识库的整理方式：不要按月份硬切目录，而应该用稳定的身份和关联标签连接长期记忆。",
        "晚饭后花了一个小时重新梳理项目架构，把最核心的增量清单、正文包和快照恢复拆分成清晰独立的模块，确保未来十年的日记都能稳稳当当同步。",
        "读书笔记：《高效能思考》提到，真正有价值的记录不是堆砌摘抄，而是在每次修改旧文时补充当时的思考背景、验证结果和下一步待办。",
        "雨停了，阳台上的绿植叶片挂着水珠。在本地加密保存这些文字让人非常安心，即使换一台新手机，输入主密码就能完整找回全部内容。",
    ];

    private static string BuildRealisticMarkdownBody(Random rng, int targetUtf8Bytes, int index)
    {
        var sb = new StringBuilder(targetUtf8Bytes + 256);
        sb.Append($"# 知识记录 #{index}\n\n");
        sb.Append($"- 类型：{(index % 3 == 0 ? "项目文档" : index % 2 == 0 ? "读书摘录" : "日常日记")}\n");
        sb.Append($"- 序号：{index:D6}\n\n");

        var currentBytes = Encoding.UTF8.GetByteCount(sb.ToString());
        var section = 1;
        while (currentBytes < targetUtf8Bytes)
        {
            sb.Append($"## 章节 {section++}\n\n");
            var para = ChineseParagraphs[rng.Next(ChineseParagraphs.Length)];
            sb.Append(para).Append(' ').Append($"[ref-{index}-{rng.Next(10000, 99999)}]").Append("\n\n");
            if (section % 3 == 0)
            {
                sb.Append("```text\n");
                sb.Append($"entry={index} nonce={rng.Next():X8} checksum={rng.Next():X8}\n");
                sb.Append("```\n\n");
            }

            currentBytes = Encoding.UTF8.GetByteCount(sb.ToString());
        }

        return sb.ToString();
    }

    private static int PickTargetBodySize(Random rng, int index) =>
        (index % 10) switch
        {
            0 => rng.Next(400, 1200),      // short note
            1 or 2 => rng.Next(2500, 6000), // short-medium
            3 or 4 or 5 or 6 => rng.Next(8000, 12000), // medium
            7 or 8 => rng.Next(12000, 18000), // long
            _ => rng.Next(18000, 26000),   // very long markdown (~10 KiB average overall)
        };

    private static async Task<(Dictionary<Guid, (string Title, string ContentSha256)> Ledger, long TotalUtf8Bytes)>
        SeedEntriesEncryptedAsync(V4TestDevice device, int count, int seed)
    {
        var rng = new Random(seed);
        var ledger = new Dictionary<Guid, (string, string)>(count);
        long totalUtf8 = 0;

        string bookId;
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = device.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var bk = conn.CreateCommand();
            bk.CommandText = "SELECT Id FROM DiaryBooks ORDER BY CreatedAt LIMIT 1;";
            bookId = (string)(await bk.ExecuteScalarAsync())!;

            const int txBatch = 500;
            for (var start = 0; start < count; start += txBatch)
            {
                var end = Math.Min(count, start + txBatch);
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
                var pNow = entryCmd.Parameters.Add("$now", SqliteType.Text);
                entryCmd.Parameters.AddWithValue("$dir", DirectoryDefaults.LifeDiaryId.ToString());

                await using var stateCmd = conn.CreateCommand();
                stateCmd.Transaction = tx;
                stateCmd.CommandText = """
                    INSERT INTO SyncState
                        (ObjectType, ObjectId, SemanticHash, LastSyncedHash, ParentHash,
                         EditHlc, DeviceId, Dirty, ChangeKind)
                    VALUES
                        ('entry', $oid, NULL, NULL, NULL, $hlc, '', 1, 'upsert');
                    """;
                var psId = stateCmd.Parameters.Add("$oid", SqliteType.Text);
                var psHlc = stateCmd.Parameters.Add("$hlc", SqliteType.Integer);

                var nowBase = new DateTimeOffset(2024, 1, 1, 8, 0, 0, TimeSpan.Zero);
                for (var i = start; i < end; i++)
                {
                    var id = Guid.NewGuid();
                    var title = $"笔记 {i + 1:D5}";
                    var body = BuildRealisticMarkdownBody(rng, PickTargetBodySize(rng, i), i + 1);
                    var utf8Len = Encoding.UTF8.GetByteCount(body);
                    totalUtf8 += utf8Len;

                    var envelope = device.Session.EncryptContent(id, body);
                    var ts = nowBase.AddMinutes(i * 15).ToString("O");

                    pId.Value = id.ToString();
                    pTitle.Value = title;
                    pContent.Value = envelope;
                    pDate.Value = nowBase.AddDays(i % 1000).ToString("yyyy-MM-dd");
                    pWc.Value = body.Length;
                    pNow.Value = ts;
                    await entryCmd.ExecuteNonQueryAsync();

                    psId.Value = id.ToString("D").ToLowerInvariant();
                    psHlc.Value = (i + 1) * 10L;
                    await stateCmd.ExecuteNonQueryAsync();

                    ledger[id] = (title, SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(body)));
                }

                await tx.CommitAsync();
                if (end % 2000 == 0 || end == count)
                {
                    S4DArtifacts.AppendProgress("10k_10kib", "seed", end, count, 0, 0, 0, 0);
                }
            }
        }

        return (ledger, totalUtf8);
    }

    private sealed class VirtualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _utcTicks = start.UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    private static double EstimateSeconds(long totalRequests, long bytes, double bandwidthMbps, double rttMs, int concurrency = 4)
    {
        var transferSec = (bytes * 8.0) / (bandwidthMbps * 1_000_000.0);
        var latencySec = (totalRequests / (double)Math.Max(1, concurrency)) * (rttMs / 1000.0);
        return Math.Round(transferSec + latencySec, 2);
    }

    [Fact]
    public async Task S4D_10k_Avg10KiB_FullUpload_ColdRestore_AndIdle()
    {
        const int entryCount = 10_000;
        var clock = new VirtualTimeProvider(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
        var gate = new WebDavRequestGate(budget: 500, window: TimeSpan.FromMinutes(30), maxConcurrency: 4, timeProvider: clock);
        using var server = new DiskBackedV4WebDavClient(gate: gate);
        long virtualWaitMinutes = 0;
        server.OnVirtualBudgetWait = _ =>
        {
            virtualWaitMinutes += 30;
            clock.Advance(TimeSpan.FromMinutes(30));
        };

        using var phone = await V4TestDevice.CreateAsync(server);
        var sharedCache = new WebDavCollectionCache(server.ServerBindingFingerprint);
        var opts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            PrepareBatchSize = 500,
            PendingBatchSize = 256,
            ReadConcurrency = 4,
            EnableSnapshots = true,
            CollectionCache = sharedCache,
        };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        // 1. Seed 10,000 real encrypted entries (tracked separately from sync time).
        var seedSw = Stopwatch.StartNew();
        var (ledger, totalUtf8Bytes) = await SeedEntriesEncryptedAsync(phone, entryCount, seed: 20261225);
        seedSw.Stop();
        var avgUtf8 = totalUtf8Bytes / (double)entryCount;
        output.WriteLine($"Seeded {entryCount} entries in {seedSw.ElapsedMilliseconds}ms, avgUtf8={avgUtf8:F0} B, totalUtf8={totalUtf8Bytes:N0} B");

        // 2. Full production upload via ContentSyncEngineV4.
        server.ResetCounters();
        virtualWaitMinutes = 0;
        var upSw = Stopwatch.StartNew();
        var upEngine = phone.CreateEngine(opts);
        var upResult = await upEngine.SyncRoundAsync();
        upSw.Stop();
        var upReqs = server.TotalRequests;
        var upBytes = server.BytesUploaded;
        var upDownBytes = server.BytesDownloaded;
        var upGet = server.GetCount;
        var upPut = server.PutCount;
        var upList = server.ListCount;
        var upMkcol = server.MkcolCount;
        var upHead = server.HeadCount;
        var upWaitMin = virtualWaitMinutes;
        var upCats = server.PutCountsByCategory.ToDictionary(k => k.Key, v => v.Value);
        var storedBytesByCat = server.ComputeStoredBytesByCategory();
        var totalStoredBytes = server.ComputeTotalStoredBytes();
        var peakAfterUpMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);

        S4DArtifacts.AppendProgress("10k_10kib", "upload_done", upResult.Metrics.PushedCount, entryCount,
            upSw.ElapsedMilliseconds, upReqs, upBytes, upDownBytes, $"outcome={upResult.Outcome}");
        output.WriteLine($"UPLOAD: outcome={upResult.Outcome}, ms={upSw.ElapsedMilliseconds}, pushed={upResult.Metrics.PushedCount}, packs={upResult.Metrics.PacksUploaded}, deltas={upResult.Metrics.DeltaBatchesPublished}, reqs={upReqs} (PUT={upPut}, GET={upGet}, LIST={upList}, MKCOL={upMkcol}, HEAD={upHead}), upBytes={upBytes:N0}, downBytes={upDownBytes:N0}, virtualWaitMin={upWaitMin}, ws={peakAfterUpMb}MB");
        Assert.Equal(ContentSyncV4Outcome.Completed, upResult.Outcome);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));

        // 3. Fresh device cold restore from zero.
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);
        server.ResetCounters();
        virtualWaitMinutes = 0;
        var downSw = Stopwatch.StartNew();
        var totalPulled = 0;
        var totalSnapHits = 0;
        var rounds = 0;
        while (rounds < 60)
        {
            rounds++;
            var pr = await pc.CreateEngine(new ContentSyncV4Options
            {
                NoBackupDirectory = pc.NoBackupDir,
                PendingBatchSize = 500,
                ReadConcurrency = 4,
                EnableSnapshots = true,
            }).SyncRoundAsync();
            totalPulled += pr.Metrics.PulledCount;
            totalSnapHits += pr.Metrics.SnapshotHits;
            if (rounds % 5 == 0 || pr.Outcome == ContentSyncV4Outcome.NoChange)
            {
                S4DArtifacts.AppendProgress("10k_10kib", "restore", totalPulled, entryCount,
                    downSw.ElapsedMilliseconds, server.TotalRequests, server.BytesUploaded, server.BytesDownloaded, $"round={rounds}");
            }

            if (pr.Outcome == ContentSyncV4Outcome.NoChange)
            {
                break;
            }

            Assert.True(
                pr.Outcome is ContentSyncV4Outcome.Completed or ContentSyncV4Outcome.PartialCompleted,
                $"Unexpected restore outcome in round {rounds}: {pr.Outcome} ({pr.Diagnostic})");
        }
        downSw.Stop();
        var downReqs = server.TotalRequests;
        var downGet = server.GetCount;
        var downPut = server.PutCount;
        var downList = server.ListCount;
        var downBytes = server.BytesDownloaded;
        var downUpBytes = server.BytesUploaded;
        var downWaitMin = virtualWaitMinutes;
        var downCats = server.GetCountsByCategory.ToDictionary(k => k.Key, v => v.Value);
        var peakAfterDownMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1);

        output.WriteLine($"RESTORE: rounds={rounds}, ms={downSw.ElapsedMilliseconds}, pulled={totalPulled}, snapHits={totalSnapHits}, reqs={downReqs} (GET={downGet}, PUT={downPut}, LIST={downList}), downBytes={downBytes:N0}, virtualWaitMin={downWaitMin}, ws={peakAfterDownMb}MB");
        Assert.Equal(entryCount, totalPulled);

        // 4. ID-by-ID verification against independent expected ledger.
        var restored = await pc.DiaryRepo.ListAsync();
        Assert.Equal(entryCount, restored.Count);
        foreach (var e in restored)
        {
            Assert.True(ledger.TryGetValue(e.Id, out var expected), $"Unexpected entry {e.Id}");
            Assert.Equal(expected.Title, e.Title);
            var actualSha = SyncKeyDerivation.Sha256Hex(Encoding.UTF8.GetBytes(e.Content));
            Assert.Equal(expected.ContentSha256, actualSha);
        }

        // 5. Restart idle check.
        await pc.ReopenAsync();
        server.ResetCounters();
        var idleRes = await pc.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = pc.NoBackupDir }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.NoChange, idleRes.Outcome);
        Assert.Equal(0, idleRes.Metrics.DescriptorsDeserialized);
        Assert.Equal(0, idleRes.Metrics.FullMergesExecuted);
        var idleReqs = server.TotalRequests;
        var idleBytes = server.BytesDownloaded;

        var report = new
        {
            scenario = "10k_avg10KiB",
            entryCount,
            avgUtf8Bytes = Math.Round(avgUtf8, 1),
            totalUtf8Bytes,
            seedMs = seedSw.ElapsedMilliseconds,
            upload = new
            {
                outcome = upResult.Outcome.ToString(),
                wallMs = upSw.ElapsedMilliseconds,
                pushed = upResult.Metrics.PushedCount,
                packsUploaded = upResult.Metrics.PacksUploaded,
                deltaBatches = upResult.Metrics.DeltaBatchesPublished,
                totalRequests = upReqs,
                put = upPut,
                get = upGet,
                list = upList,
                mkcol = upMkcol,
                head = upHead,
                bytesUp = upBytes,
                bytesDown = upDownBytes,
                virtualWaitMinutes = upWaitMin,
                putByCategory = upCats,
                workingSetMb = peakAfterUpMb,
            },
            coldRestore = new
            {
                rounds,
                wallMs = downSw.ElapsedMilliseconds,
                pulled = totalPulled,
                snapshotHits = totalSnapHits,
                totalRequests = downReqs,
                get = downGet,
                put = downPut,
                list = downList,
                bytesDown = downBytes,
                bytesUp = downUpBytes,
                virtualWaitMinutes = downWaitMin,
                getByCategory = downCats,
                workingSetMb = peakAfterDownMb,
                networkEstimates = new
                {
                    wifi10MbpsRtt80msSec = EstimateSeconds(downReqs, downBytes, 10.0, 80.0, 4),
                    fiber50MbpsRtt30msSec = EstimateSeconds(downReqs, downBytes, 50.0, 30.0, 4),
                },
            },
            restartIdle = new
            {
                outcome = idleRes.Outcome.ToString(),
                requests = idleReqs,
                bytesDown = idleBytes,
                descriptorsDeserialized = idleRes.Metrics.DescriptorsDeserialized,
                fullMerges = idleRes.Metrics.FullMergesExecuted,
            },
            remoteStorage = new
            {
                totalStoredBytes,
                storedBytesByCategory = storedBytesByCat,
            },
        };

        S4DArtifacts.WriteJsonAtomic("s4d-10k-10kib.json", report);
        output.WriteLine($"IDLE: reqs={idleReqs}, bytes={idleBytes}, storedTotal={totalStoredBytes:N0} B");
    }
}
