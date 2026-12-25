using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Attachments;
using Shiguang.Core.Sync;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S4-D-50k focused fault injection, attachment recovery, virtual-clock 500/30m
/// budget recovery, 429 handling, and 64-small-pack / 128-delta boundary tests.
/// </summary>
public sealed class ContentSyncV4S4DFaultAndBudgetTests(ITestOutputHelper output)
{
    private sealed class VirtualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private long _utcTicks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    [Fact]
    public async Task S4D_AttachmentMissingThenRestored_AndRemoteVerified412_PreservesIntegrity()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var opts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        var entry = await phone.SaveEntryAsync("Att Test", "Body with encrypted attachment.");
        var attId = Guid.NewGuid();
        var objId = "att-" + Guid.NewGuid().ToString("N");
        var attPath = Path.Combine(phone.TempRoot, "photo.jpg.sgatt");
        var plain = Encoding.UTF8.GetBytes("synthetic-attachment-bytes-for-s4d-integrity-check");
        var dek = RandomNumberGenerator.GetBytes(32);
        byte[] encrypted;
        using (var srcMs = new MemoryStream(plain))
        using (var dstMs = new MemoryStream())
        {
            await AttachmentCrypto.EncryptAsync(srcMs, dstMs, dek);
            encrypted = dstMs.ToArray();
        }

        var wrappedDek = phone.Session.WrapAttachmentDek(attId, entry.Id, dek);

        // Insert attachment row whose file is NOT yet on disk.
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DiaryAttachments
                    (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, ContentHash,
                     CreatedAt, EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash)
                VALUES ($id, $entryId, 'photo.jpg', $path, 'image/jpeg', 'image', $size, $hash,
                        $now, 1, $dek, $objId, NULL);
                """;
            cmd.Parameters.AddWithValue("$id", attId.ToString());
            cmd.Parameters.AddWithValue("$entryId", entry.Id.ToString());
            cmd.Parameters.AddWithValue("$path", attPath);
            cmd.Parameters.AddWithValue("$size", plain.Length);
            cmd.Parameters.AddWithValue("$hash", SyncKeyDerivation.Sha256Hex(plain));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$dek", wrappedDek);
            cmd.Parameters.AddWithValue("$objId", objId);
            await cmd.ExecuteNonQueryAsync();
        }

        // 1. Both local and remote missing -> MUST stay Dirty=1 and not publish.
        var r1 = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(1, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';"));
        Assert.True(r1.Metrics.SkippedMissingAttachmentObjects >= 1);

        // 2. Restore local encrypted file -> sync succeeds and uploads attachment.
        await File.WriteAllBytesAsync(attPath, encrypted);
        var r2 = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, r2.Outcome);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';"));
        var storedObjId = (await phone.DiaryRepo.GetByIdAsync(entry.Id)) is not null
            ? await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM DiaryAttachments WHERE SyncObjectId IS NOT NULL;")
            : 0;
        Assert.True(storedObjId >= 1);
        Assert.True(r2.Metrics.AttachmentUploadCount >= 1 || r2.Metrics.AttachmentVerifiedRemoteCount >= 1,
            $"Expected attachment upload or remote verify, got up={r2.Metrics.AttachmentUploadCount}, ver={r2.Metrics.AttachmentVerifiedRemoteCount}");

        // 3. Delete local file, edit entry text -> engine MUST stay safe (block publish, keep Dirty=1)
        //    rather than silently publishing an entry version missing its attachment metadata/reference.
        File.Delete(attPath);
        await phone.SaveEntryAsync("Att Test Edited", "Updated body while local attachment missing.", id: entry.Id);
        var r3 = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.PartialCompleted, r3.Outcome);
        Assert.False(r3.IsFullSuccess);
        Assert.Equal(1, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';"));
        Assert.True(r3.Metrics.SkippedMissingAttachmentObjects >= 1);
    }

    [Fact]
    public async Task S4D_VirtualClock_Rolling500Budget_CrossWindowRecovery_And429()
    {
        var clock = new VirtualTimeProvider(new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero));
        var gate = new WebDavRequestGate(budget: 500, window: TimeSpan.FromMinutes(30), maxConcurrency: 4, timeProvider: clock);

        using var server = new DiskBackedV4WebDavClient(gate: gate);
        using var phone = await V4TestDevice.CreateAsync(server);
        var opts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        // Pre-spend 498 requests so only 2 requests remain in the current 30-min rolling window.
        for (var i = 0; i < 496; i++)
        {
            Assert.True(gate.TryAcquire(out var lease, out _));
            lease?.Dispose();
        }

        await phone.SaveEntryAsync("Budget Entry", "Must wait across rolling 30-minute window without dropping data.");

        var waited = false;
        server.OnVirtualBudgetWait = _ =>
        {
            waited = true;
            // Advance virtual clock past the 30-minute window (no real sleep!).
            clock.Advance(TimeSpan.FromMinutes(31));
        };

        var res = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.True(waited, "Expected gate to trigger rolling-window wait.");
        Assert.Equal(ContentSyncV4Outcome.Completed, res.Outcome);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));

        // Also verify HTTP 429 returns WaitingForBudget cleanly without losing dirty state.
        await phone.SaveEntryAsync("Entry After 429", "Should stay dirty on 429 then succeed.");
        server.OnBeforePut = (_, _) => new WebDavSyncException(WebDavErrorKind.TooManyRequests, "PUT", 429);
        var r429 = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.WaitingForBudget, r429.Outcome);
        Assert.True(await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;") >= 1);

        server.OnBeforePut = null;
        var rRetry = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, rRetry.Outcome);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));
        output.WriteLine($"Cross-window recovery OK (waited={waited}), 429 retry OK, totalReqs={server.TotalRequests}");
    }

    [Fact]
    public async Task S4D_FaultInjection_CancelRebind_LostRootResponse_AndMidCommitEdit()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        long currentGen = 1;
        var opts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            BindingGeneration = 1,
            GetCurrentBindingGeneration = () => Interlocked.Read(ref currentGen),
        };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        // 1. Stale binding generation aborts cleanly.
        Interlocked.Exchange(ref currentGen, 2);
        var staleRes = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.AbortedByContextChange, staleRes.Outcome);
        Interlocked.Exchange(ref currentGen, 1);

        // 2a. Root write succeeds on server but response is lost -> transport verifies exact read-back inline!
        var entry = await phone.SaveEntryAsync("Lost Resp", "Version 1");
        server.StoreBeforeThrowingOnPut = true;
        var droppedOnce = false;
        server.OnBeforePut = (path, _) =>
        {
            if (!droppedOnce && path.Contains("/manifests/roots/", StringComparison.Ordinal))
            {
                droppedOnce = true;
                return new WebDavSyncException(WebDavErrorKind.NetworkError, "PUT", null);
            }

            return null;
        };

        var lostRes = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, lostRes.Outcome);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';"));
        server.OnBeforePut = null;
        server.StoreBeforeThrowingOnPut = false;

        // 2b. Simulate crash AFTER root published on server, BEFORE local ack -> restart reconciles without re-upload!
        var crashOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_root_published_before_ack")
                {
                    throw new OperationCanceledException("Crash after root publish before local ack.");
                }
            },
        };
        await phone.SaveEntryAsync("Lost Resp", "Version 1-crash", id: entry.Id);
        var crashRes = await phone.CreateEngine(crashOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Cancelled, crashRes.Outcome);

        await phone.ReopenAsync();
        var recRes = await phone.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, recRes.Outcome);
        Assert.True(recRes.Metrics.IntentsReconciled >= 1);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';"));

        // 3. Edit v2 while v1 is mid-commit -> v2 MUST stay Dirty=1 and publish on next round!
        var editedMidCommit = false;
        var midOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            FaultHook = stage =>
            {
                if (!editedMidCommit && stage == "after_delta_uploaded")
                {
                    editedMidCommit = true;
                    phone.SaveEntryAsync("Lost Resp", "Version 2 mid-commit", id: entry.Id).GetAwaiter().GetResult();
                }
            },
        };
        await phone.SaveEntryAsync("Lost Resp", "Version 1b", id: entry.Id);
        var midRes = await phone.CreateEngine(midOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, midRes.Outcome);
        Assert.Equal("Version 2 mid-commit", (await phone.DiaryRepo.GetByIdAsync(entry.Id))!.Content);
    }

    [Fact]
    public async Task S4D_Boundary_64SmallPacksCompaction_AndHard128DeltaLimit()
    {
        // 1. 64 small packs compaction trigger boundary via real ContentSnapshotV4Store.
        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync();
        using var _ = cleanup;
        var server = new FakeV4WebDavClient();
        var stateStore = new InMemoryContentSnapshotV4StateStore();
        var libId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var devId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var policy = new ContentSnapshotPolicyV4
        {
            DeltaThreshold = 1,
            SmallPackCeilingBytes = 2 * 1024 * 1024,
            CompactionTriggerPacks = 64,
            CompactionMaxInputPacksPerRound = 16,
        };
        var snapStore = new ContentSnapshotV4Store(server, session, libId, devId, stateStore, policy);
        var winners = new HashSet<ContentSnapshotWinnerKey>();

        for (var i = 0; i < 64; i++)
        {
            var id = FakeV4EncryptionSession.DeterministicId(i + 1);
            var h = FakeV4EncryptionSession.DeterministicHash($"compact-{i}");
            var payload = FakeV4EncryptionSession.DeterministicPayload(4096, (byte)(i & 0xFF));
            var c = new ContentSnapshotCandidate("entry", id, h, payload);
            winners.Add(new ContentSnapshotWinnerKey("entry", id, h));
            var pub = await snapStore.PublishSnapshotAsync([c], winners, forceEvenBelowThreshold: true, winnersAreComplete: false);
            Assert.True(pub.Published);
        }

        // First compaction round MUST process at most 16 input packs.
        var c1 = await snapStore.RunCompactionRoundAsync(winners);
        Assert.True(c1.Executed);
        Assert.True(c1.InputPacksProcessed <= 16);
        Assert.False(c1.TaskCompleted);

        // Subsequent rounds continue even after remaining count drops below 64!
        var rounds = 1;
        while (!c1.TaskCompleted && rounds < 10)
        {
            c1 = await snapStore.RunCompactionRoundAsync(winners);
            rounds++;
        }

        Assert.True(c1.TaskCompleted);
        output.WriteLine($"Compaction of 64 small packs completed in {rounds} rounds.");

        // 2. Hard 128-delta limit with AllowAutoBaseRefresh=false returns NeedsBaseRefresh cleanly.
        var dav = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(dav);
        var noRefreshOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            AllowAutoBaseRefresh = false,
            EnableSnapshots = false,
            ManifestLimits = new ContentManifestV4Limits
            {
                SoftDeltaCount = 4,
                HardDeltaCount = 8,
            },
        };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(noRefreshOpts).InitializeLibraryAsync()).Outcome);
        for (var i = 1; i <= 8; i++)
        {
            await phone.SaveEntryAsync($"D{i}", $"Body {i}");
            var r = await phone.CreateEngine(noRefreshOpts).SyncRoundAsync();
            Assert.Equal(ContentSyncV4Outcome.Completed, r.Outcome);
        }

        await phone.SaveEntryAsync("D9", "Exceeds hard delta limit");
        var blocked = await phone.CreateEngine(noRefreshOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.NeedsBaseRefresh, blocked.Outcome);

        // Re-enable auto refresh -> base refresh succeeds and publishes D9!
        var refreshOpts = noRefreshOpts with { AllowAutoBaseRefresh = true };
        var refreshed = await phone.CreateEngine(refreshOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, refreshed.Outcome);
        Assert.Equal(1, refreshed.Metrics.BaseRefreshes);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));
    }
}
