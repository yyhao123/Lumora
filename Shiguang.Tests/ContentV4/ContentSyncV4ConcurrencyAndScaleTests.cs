using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Sync;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S4-B concurrency barrier evidence, F-01 100k-row SQLite idle &amp; single-edit
/// query plan verification, and 1k real encrypted multi-device sync benchmark.
/// </summary>
public sealed class ContentSyncV4ConcurrencyAndScaleTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ContentSnapshotV4_ContextLockBarrier_BlocksSameContext_CancelAndRetry_OtherContextIndependent()
    {
        var server = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync();
        using var _ = cleanup;

        var libA = Guid.NewGuid().ToString("D");
        var libOther = Guid.NewGuid().ToString("D");
        var devId = Guid.NewGuid().ToString("D");
        var devIdOther = Guid.NewGuid().ToString("D");
        var stateStore = new InMemoryContentSnapshotV4StateStore();

        var enteredPutBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePutBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aLockHeld = 0;

        server.OnBeforePut = (path, _) =>
        {
            if (path.Contains("/bootstrap/packs/", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref aLockHeld, 1, 0) == 0)
            {
                enteredPutBarrier.TrySetResult();
                releasePutBarrier.Task.GetAwaiter().GetResult();
            }

            return null;
        };

        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 1, ProbeMinPulls = 1 };
        var instA = new ContentSnapshotV4Store(server, session, libA, devId, stateStore, policy);
        var instB = new ContentSnapshotV4Store(server, session, libA, devId, stateStore, policy);
        var instOther = new ContentSnapshotV4Store(server, session, libOther, devIdOther, stateStore, policy);

        var candA = new ContentSnapshotCandidate(
            SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(1),
            FakeV4EncryptionSession.DeterministicHash("a"), FakeV4EncryptionSession.DeterministicPayload(512, 1));
        var candB = new ContentSnapshotCandidate(
            SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(2),
            FakeV4EncryptionSession.DeterministicHash("b"), FakeV4EncryptionSession.DeterministicPayload(512, 2));
        var candOther = new ContentSnapshotCandidate(
            SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(3),
            FakeV4EncryptionSession.DeterministicHash("c"), FakeV4EncryptionSession.DeterministicPayload(512, 3));

        // 1. Start A and wait until A is genuinely holding the context lock inside WebDAV PUT.
        var taskA = Task.Run(() => instA.PublishSnapshotAsync(
            [candA],
            new HashSet<ContentSnapshotWinnerKey> { new(candA.ObjectType, candA.ObjectId, candA.SemanticHash) },
            forceEvenBelowThreshold: true,
            winnersAreComplete: false));
        await enteredPutBarrier.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2. Different library context MUST complete immediately while A holds libA's lock.
        var otherRes = await instOther.PublishSnapshotAsync(
            [candOther],
            new HashSet<ContentSnapshotWinnerKey> { new(candOther.ObjectType, candOther.ObjectId, candOther.SemanticHash) },
            forceEvenBelowThreshold: true,
            winnersAreComplete: false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(otherRes.Published);

        // 3. Same context B MUST wait while A holds the lock, then cancel cleanly.
        using var ctsB = new CancellationTokenSource();
        var taskB = Task.Run(() => instB.PublishSnapshotAsync(
            [candB],
            new HashSet<ContentSnapshotWinnerKey> { new(candB.ObjectType, candB.ObjectId, candB.SemanticHash) },
            forceEvenBelowThreshold: true,
            cancellationToken: ctsB.Token,
            winnersAreComplete: false));

        await Task.Delay(50);
        Assert.False(taskB.IsCompleted);

        ctsB.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => taskB.WaitAsync(TimeSpan.FromSeconds(5)));

        // 4. Release A and verify A completes cleanly.
        releasePutBarrier.TrySetResult();
        var resA = await taskA.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(resA.Published);

        // 5. Retry B after A finishes: MUST succeed and preserve BOTH A and B.
        var resB = await instB.PublishSnapshotAsync(
            [candB],
            new HashSet<ContentSnapshotWinnerKey> { new(candB.ObjectType, candB.ObjectId, candB.SemanticHash) },
            forceEvenBelowThreshold: true,
            winnersAreComplete: false);
        Assert.True(resB.Published);
        Assert.Equal(2, resB.Head!.CoveredCount);
        Assert.True(instB.IsCovered(candA.ObjectType, candA.ObjectId, candA.SemanticHash));
        Assert.True(instB.IsCovered(candB.ObjectType, candB.ObjectId, candB.SemanticHash));
    }

    [Fact]
    public async Task ContentSnapshotV4_ExternalHeadReplacementDuringPublish_AndLostResponseReadBackMismatch()
    {
        var server = new FakeV4WebDavClient();
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync();
        using var _ = cleanup;

        var libId = Guid.NewGuid().ToString("D");
        var devId = Guid.NewGuid().ToString("D");
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var policy = new ContentSnapshotPolicyV4 { DeltaThreshold = 1, ProbeMinPulls = 1 };

        var instA = new ContentSnapshotV4Store(server, session, libId, devId, stateStore, policy);
        var instB = new ContentSnapshotV4Store(server, session, libId, devId, stateStore, policy);

        // Seed initial head (rev 1) via instB.
        var c1 = new ContentSnapshotCandidate(
            SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(10),
            FakeV4EncryptionSession.DeterministicHash("x1"), FakeV4EncryptionSession.DeterministicPayload(256, 10));
        Assert.True((await instB.PublishSnapshotAsync(
            [c1], new HashSet<ContentSnapshotWinnerKey> { new(c1.ObjectType, c1.ObjectId, c1.SemanticHash) },
            forceEvenBelowThreshold: true, winnersAreComplete: false)).Published);

        // instA reconciles rev 1.
        Assert.True(await instA.ReconcileOwnHeadAsync());

        // Inject external writer replacing head with rev 2 right before instA's head PUT.
        var headPath = ContentPackV4Paths.SnapHeadPath(devId);
        var headReplaced = false;
        var c2 = new ContentSnapshotCandidate(
            SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(11),
            FakeV4EncryptionSession.DeterministicHash("x2"), FakeV4EncryptionSession.DeterministicPayload(256, 11));
        var c3 = new ContentSnapshotCandidate(
            SyncObjectType.Entry, FakeV4EncryptionSession.DeterministicId(12),
            FakeV4EncryptionSession.DeterministicHash("x3"), FakeV4EncryptionSession.DeterministicPayload(256, 12));

        // Simulate external head change by modifying server file during instA's index chunk PUT.
        var origHeadBytes = server.GetRawFile(headPath)!;
        var origHead = ContentSnapshotV4.TryDeserializeHeadStrict(origHeadBytes)!;
        var forgedRev2 = origHead with { HeadRevision = 2, Hmac = "" };
        var signedRev2 = forgedRev2 with
        {
            Hmac = session.ComputeSyncSemanticHash(
                ContentSnapshotV4.HeadHmacLabel, ContentSnapshotV4.CanonicalHeadBytes(forgedRev2)),
        };

        server.OnBeforePut = (path, _) =>
        {
            if (path.Contains("/bootstrap/indexes/", StringComparison.Ordinal) && !headReplaced)
            {
                headReplaced = true;
                server.SeedFile(headPath, ContentSnapshotV4.SerializeHead(signedRev2));
            }

            return null;
        };

        await Assert.ThrowsAsync<ContentPackException>(() => instA.PublishSnapshotAsync(
            [c3], new HashSet<ContentSnapshotWinnerKey> { new(c3.ObjectType, c3.ObjectId, c3.SemanticHash) },
            forceEvenBelowThreshold: true, winnersAreComplete: false));
        Assert.True(headReplaced);
        server.OnBeforePut = null;

        // Lost response + read-back mismatch must NOT report success.
        var instC = new ContentSnapshotV4Store(server, session, libId, devId, stateStore, policy);
        Assert.True(await instC.ReconcileOwnHeadAsync());
        var rev2Bytes = server.GetRawFile(headPath)!;
        var putAttempted = false;
        server.OnBeforePut = (path, _) =>
        {
            if (path == headPath)
            {
                putAttempted = true;
                return new WebDavSyncException(WebDavErrorKind.NetworkError, "PUT");
            }

            return null;
        };
        server.TransformReadBack = (path, bytes) =>
            path == headPath && putAttempted ? origHeadBytes : bytes; // mismatch only on read-back AFTER PUT!

        await Assert.ThrowsAsync<WebDavSyncException>(() => instC.PublishSnapshotAsync(
            [c2], new HashSet<ContentSnapshotWinnerKey> { new(c2.ObjectType, c2.ObjectId, c2.SemanticHash) },
            forceEvenBelowThreshold: true, winnersAreComplete: false));
        Assert.True(putAttempted);
        server.OnBeforePut = null;
        server.TransformReadBack = null;
        Assert.Equal(rev2Bytes, server.GetRawFile(headPath));
    }

    [Fact]
    public async Task F01_HundredThousandRows_HotAndColdIdle_ZeroDeserialization_AndSingleEditIndexPlan()
    {
        const int rowCount = 100_000;
        var server = new FakeV4WebDavClient();
        using var dev = await V4TestDevice.CreateAsync(server);

        var init = await dev.CreateEngine().InitializeLibraryAsync();
        var libId = init.LibraryId!;
        var ownDevId = await dev.EnsureDeviceIdAsync();
        var remoteDevId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var ctx = SyncV4ContextKey.Compute(server.ServerBindingFingerprint, libId, dev.Session.SyncKeyFingerprint);

        // Seed 100,000 SyncRemoteCandidates + SyncState rows directly (bulk seed marked explicitly).
        output.WriteLine($"[F-01] Bulk seeding {rowCount:N0} metadata rows into real SQLite...");
        var seedSw = Stopwatch.StartNew();
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dev.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            await using var candCmd = conn.CreateCommand();
            candCmd.Transaction = tx;
            candCmd.CommandText = """
                INSERT INTO SyncRemoteCandidates
                    (ContextKey, DeviceId, ObjectType, ObjectId, BaseGen, SourceDeltaSeq,
                     SemanticHash, PublishSeq, EditHlc, Deleted, IsTombstone, LocJson)
                VALUES ($ctx, $dev, 'entry', $id, 1, 1, $h, $seq, 1000, 0, 0, $loc);
                """;
            candCmd.Parameters.AddWithValue("$ctx", ctx);
            candCmd.Parameters.AddWithValue("$dev", remoteDevId);
            var pId = candCmd.Parameters.Add("$id", SqliteType.Text);
            var pH = candCmd.Parameters.Add("$h", SqliteType.Text);
            var pSeq = candCmd.Parameters.Add("$seq", SqliteType.Integer);
            var pLoc = candCmd.Parameters.Add("$loc", SqliteType.Text);
            var dummyLoc = JsonSerializer.Serialize(
                ContentPackV4Loc.ForStandalone(new string('a', 64), 2048),
                SyncJsonContext.Default.ContentPackV4Loc);
            pLoc.Value = dummyLoc;

            for (var i = 0; i < rowCount; i++)
            {
                pId.Value = FakeV4EncryptionSession.DeterministicId(i);
                pH.Value = FakeV4EncryptionSession.DeterministicHash($"100k-{i}");
                pSeq.Value = i + 1;
                await candCmd.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }

        // Seed matching remote root on FakeV4WebDavClient and record as already Observed+Applied.
        var remoteRoot = ContentManifestV4.SignRoot(new ContentRootV4
        {
            LibraryId = libId,
            DeviceId = remoteDevId,
            KeyFingerprint = dev.Session.SyncKeyFingerprint,
            RootRevision = 1,
            MaxPublishSeq = rowCount,
            Deltas = [],
            Hmac = "",
        }, dev.Session);
        var rootBytes = ContentManifestV4.SerializeRoot(remoteRoot);
        var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);
        server.SeedFile(ContentManifestV4Paths.RootPath(remoteDevId), rootBytes);
        await dev.V4Store.UpdateObservedRootAsync(ctx, remoteDevId, 1, rootSha, false);

        seedSw.Stop();
        output.WriteLine($"[F-01] Seeded {rowCount:N0} rows in {seedSw.ElapsedMilliseconds} ms.");

        // Hot idle check.
        dev.V4Store.ResetQueryCount();
        var hotSw = Stopwatch.StartNew();
        var hotIdle = await dev.CreateEngine().SyncRoundAsync();
        hotSw.Stop();
        var hotQueries = dev.V4Store.QueryCount;
        Assert.Equal(ContentSyncV4Outcome.NoChange, hotIdle.Outcome);
        Assert.Equal(0, hotIdle.Metrics.DescriptorsDeserialized);
        Assert.Equal(0, hotIdle.Metrics.FullMergesExecuted);
        output.WriteLine($"[F-01] Hot idle: {hotSw.ElapsedMilliseconds} ms, queries={hotQueries}, descDeser=0, fullMerges=0");

        // Close & reopen DB -> cold idle check.
        await dev.ReopenAsync();
        dev.V4Store.ResetQueryCount();
        var coldSw = Stopwatch.StartNew();
        var coldIdle = await dev.CreateEngine().SyncRoundAsync();
        coldSw.Stop();
        var coldQueries = dev.V4Store.QueryCount;
        Assert.Equal(ContentSyncV4Outcome.NoChange, coldIdle.Outcome);
        Assert.Equal(0, coldIdle.Metrics.DescriptorsDeserialized);
        Assert.Equal(0, coldIdle.Metrics.FullMergesExecuted);
        output.WriteLine($"[F-01] Cold idle after reopen: {coldSw.ElapsedMilliseconds} ms, queries={coldQueries}, descDeser=0, fullMerges=0");

        // Verify EXPLAIN QUERY PLAN for single-key candidate lookup uses index (no SCAN SyncRemoteCandidates).
        string queryPlan = "";
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dev.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT * FROM SyncRemoteCandidates
                WHERE ContextKey = $ctx AND ObjectType = 'entry' AND ObjectId = $id;
                """;
            cmd.Parameters.AddWithValue("$ctx", ctx);
            cmd.Parameters.AddWithValue("$id", FakeV4EncryptionSession.DeterministicId(42));
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                queryPlan += reader.GetString(3) + " | ";
            }
        }

        Assert.DoesNotContain("SCAN SyncRemoteCandidates", queryPlan, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SEARCH", queryPlan, StringComparison.OrdinalIgnoreCase);
        output.WriteLine($"[F-01] Query plan: {queryPlan}");
    }

    [Fact]
    public async Task ThousandEncryptedEntries_MultiDeviceSyncAndRestartRecovery_WritesTelemetry()
    {
        const int entryCount = 1_000;
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);

        var phoneEng = phone.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            PendingBatchSize = 500,
        });
        await phoneEng.InitializeLibraryAsync();

        var ids = new List<Guid>(entryCount);
        var seedSw = Stopwatch.StartNew();
        for (var i = 0; i < entryCount; i++)
        {
            var e = await phone.SaveEntryAsync($"Note {i}", $"Encrypted diary content #{i}: " + new string('x', 120));
            ids.Add(e.Id);
            if ((i + 1) % 250 == 0)
            {
                output.WriteLine($"[1k] Seeded {i + 1}/{entryCount} entries ({seedSw.ElapsedMilliseconds} ms)");
            }
        }

        server.ResetCounters();
        var pushSw = Stopwatch.StartNew();
        var pushRes = await phoneEng.SyncRoundAsync();
        pushSw.Stop();
        var pushGets = server.GetCount;
        var pushPuts = server.PutCount;
        var pushUpBytes = server.BytesUploaded;
        var pushDownBytes = server.BytesDownloaded;
        Assert.Equal(ContentSyncV4Outcome.Completed, pushRes.Outcome);
        Assert.True(pushRes.Metrics.PushedCount >= entryCount);
        output.WriteLine($"[1k] Phone push: {pushSw.ElapsedMilliseconds} ms, GET={pushGets}, PUT={pushPuts}, UP={pushUpBytes:N0} B");

        // PC cold restores all 1,000 entries across multiple batches if needed.
        server.ResetCounters();
        var pcEng = pc.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = pc.NoBackupDir,
            PendingBatchSize = 500,
        });
        var pullSw = Stopwatch.StartNew();
        ContentSyncV4Result pullRes;
        var rounds = 0;
        do
        {
            pullRes = await pcEng.SyncRoundAsync();
            rounds++;
            output.WriteLine($"[1k] PC pull round {rounds}: {pullRes.Outcome}, pulled={pullRes.Metrics.PulledCount}");
        } while (pullRes.Outcome is ContentSyncV4Outcome.Completed or ContentSyncV4Outcome.PartialCompleted && rounds < 10);

        pullSw.Stop();
        var pullGets = server.GetCount;
        var pullPuts = server.PutCount;
        var pullDownBytes = server.BytesDownloaded;

        // Reopen PC and verify all entries exist & decrypt cleanly.
        await pc.ReopenAsync();
        var phoneLive = await phone.DiaryRepo.ListAsync();
        var pcLive = await pc.DiaryRepo.ListAsync();
        Assert.Equal(phoneLive.Count, pcLive.Count);
        Assert.True(pcLive.Count >= entryCount);

        var idleRes = await pc.CreateEngine().SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.NoChange, idleRes.Outcome);
        Assert.Equal(0, idleRes.Metrics.DescriptorsDeserialized);

        // Save telemetry artifact under artifacts/s4c/.
        var artifactDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "s4c"));
        Directory.CreateDirectory(artifactDir);
        var artifactPath = Path.Combine(artifactDir, $"s4c-1k-sync-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.json");
        var report = new
        {
            entryCount,
            pushMs = pushSw.ElapsedMilliseconds,
            pushGets,
            pushPuts,
            pushUpBytes,
            pushDownBytes,
            pullMs = pullSw.ElapsedMilliseconds,
            pullRounds = rounds,
            pullGets,
            pullPuts,
            pullDownBytes,
            idleOutcome = idleRes.Outcome.ToString(),
            idleDescriptorsDeserialized = idleRes.Metrics.DescriptorsDeserialized,
            managedMemoryBytes = GC.GetTotalMemory(forceFullCollection: false),
        };
        await File.WriteAllTextAsync(artifactPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        output.WriteLine($"[1k] Telemetry saved to {artifactPath}");
    }
}
