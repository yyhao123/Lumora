using System.Text.Json;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// 2026-12-22 request-budget pass: an old-library rejoin plus a
/// few edits exhausted the 500/30 min self-limit. These tests
/// pin the automatic cleanup behaviour: rate-window restore
/// never double-counts, accounting rescans back off while
/// skipped records block confirmation, and server GC deletes
/// in bounded batches instead of all at once.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncAutoCleanupTests
{
    private const string Password = "correct horse battery staple";

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void Gate_RestoreSameWindowTwice_DoesNotDoubleCount()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        var gate = new WebDavRequestGate(budget: 10, timeProvider: time);
        var persisted = new[]
        {
            time.Now.AddMinutes(-5),
            time.Now.AddMinutes(-5), // legitimate same-ms duplicate
            time.Now.AddMinutes(-1),
        };

        gate.RestoreTimestamps(persisted);
        Assert.Equal(3, gate.RequestsInWindow);

        // Engine rebuilt on reconfigure restores the same window
        // into the same singleton gate.
        gate.RestoreTimestamps(persisted);
        Assert.Equal(3, gate.RequestsInWindow);

        // A later persisted window with one more spend adds one.
        gate.RestoreTimestamps(persisted.Append(time.Now));
        Assert.Equal(4, gate.RequestsInWindow);
    }

    [Fact]
    public void Gate_SubMillisecondSpends_RestoreIntoSameGate_DoesNotDoubleCount()
    {
        // Runtime clock ticks are sub-millisecond; the persisted
        // window is Unix milliseconds. Restoring the persisted
        // copy into the same shared gate (engine rebuilt on
        // reconfigure) must recognise its own spends.
        var time = new FakeTime(
            new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)
                .AddTicks(9_999));
        var gate = new WebDavRequestGate(budget: 500, timeProvider: time);
        for (var i = 0; i < 250; i++)
        {
            Assert.True(gate.TryAcquire(out var lease, out _));
            lease!.Dispose();
            time.Now = time.Now.AddTicks(15_001); // 1.5001 ms steps
        }

        Assert.Equal(250, gate.RequestsInWindow);
        var persisted = gate.SnapshotTimestamps()
            .Select(t => DateTimeOffset.FromUnixTimeMilliseconds(
                t.ToUnixTimeMilliseconds()))
            .ToList();
        gate.RestoreTimestamps(persisted);
        Assert.Equal(250, gate.RequestsInWindow);
        // Repeated restores (several engine rebuilds) stay exact.
        gate.RestoreTimestamps(persisted);
        gate.RestoreTimestamps(gate.SnapshotTimestamps());
        Assert.Equal(250, gate.RequestsInWindow);

        // A fresh gate (process restart) restores the same count.
        var restarted = new WebDavRequestGate(budget: 500, timeProvider: time);
        restarted.RestoreTimestamps(persisted);
        Assert.Equal(250, restarted.RequestsInWindow);
    }

    [Fact]
    public void Gate_SameMillisecondSpends_KeepMultiplicityAcrossRestore()
    {
        var time = new FakeTime(
            new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)
                .AddTicks(1_234));
        var gate = new WebDavRequestGate(budget: 10, timeProvider: time);
        // Three spends inside one millisecond (concurrency cap
        // still applies to in-flight leases, not to the count).
        for (var i = 0; i < 3; i++)
        {
            Assert.True(gate.TryAcquire(out var lease, out _));
            lease!.Dispose();
            time.Now = time.Now.AddTicks(1_111);
        }

        Assert.Equal(3, gate.RequestsInWindow);
        var persisted = gate.SnapshotTimestamps()
            .Select(t => t.ToUnixTimeMilliseconds()).ToList();
        Assert.All(persisted, ms => Assert.Equal(persisted[0], ms));
        gate.RestoreTimestamps(persisted.Select(
            DateTimeOffset.FromUnixTimeMilliseconds));
        Assert.Equal(3, gate.RequestsInWindow);

        // One more spend in the same millisecond, persisted and
        // restored, adds exactly one.
        Assert.True(gate.TryAcquire(out var fourth, out _));
        fourth!.Dispose();
        gate.RestoreTimestamps(gate.SnapshotTimestamps()
            .Select(t => DateTimeOffset.FromUnixTimeMilliseconds(
                t.ToUnixTimeMilliseconds())));
        Assert.Equal(4, gate.RequestsInWindow);
    }

    [Fact]
    public async Task Gate_BudgetRecovery_OnlyWhileExhausted()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        var gate = new WebDavRequestGate(budget: 2, timeProvider: time);
        Assert.Null(gate.NextBudgetRecoveryAt);

        using var first = await gate.AcquireAsync();
        Assert.Null(gate.NextBudgetRecoveryAt);
        time.Now = time.Now.AddMinutes(3);
        using var second = await gate.AcquireAsync();

        Assert.Equal(2, gate.Budget);
        Assert.Equal(
            new DateTimeOffset(2026, 12, 22, 10, 30, 0, TimeSpan.Zero),
            gate.NextBudgetRecoveryAt);
    }

    private sealed class MemoryMetaStore : IDiaryEncryptionMetaStore
    {
        public DiaryEncryptionMetaRecord? Meta { get; set; }
        public Task<DiaryEncryptionMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Meta);
        public Task SaveMetaAsync(DiaryEncryptionMetaRecord meta, CancellationToken cancellationToken = default)
        {
            Meta = meta;
            return Task.CompletedTask;
        }
        public Task DeleteMetaAsync(CancellationToken cancellationToken = default)
        {
            Meta = null;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryAccountingStore : IAccountingStore
    {
        public Dictionary<Guid, AccountingEnvelopeDto> Rows { get; } = [];
        public Dictionary<string, string> Kv { get; } = [];
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>(
                Rows.Values.Select(r => r.Clone()).ToList());
        public Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken cancellationToken = default)
        {
            Rows[envelope.Id] = envelope.Clone();
            return Task.CompletedTask;
        }
        public Task<string?> GetKvAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Kv.GetValueOrDefault(key));
        public Task SetKvAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            Kv[key] = value;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Accounting_SkippedRemote_BacksOffRescan()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync(Password, new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();

        var server = new FakeWebDavServer();
        var peerId = Guid.NewGuid().ToString("N");
        server.SeedCollection(AccountingSyncLayout.V2Directory);
        server.SeedCollection(AccountingSyncLayout.V2DevicesDirectory);
        server.SeedFile(AccountingSyncLayout.V2ManifestPath,
            JsonSerializer.SerializeToUtf8Bytes(new AccountingManifestDto
            {
                Format = AccountingSyncLayout.V2ManifestFormat,
                DeviceId = peerId,
                Fingerprint = service.Fingerprint(),
                // Schema 3 is the only accepted manifest
                // schema; schema 2 stops the line outright
                // (pinned in AccountingV2SyncTests), so the
                // backoff behaviour is exercised at schema 3.
                SchemaVersion = AccountingSyncLayout.MirrorSchemaVersion,
            }, AccountingJsonContext.Default.AccountingManifestDto));
        // Peer mirror with one undecryptable (but well-shaped)
        // record: skipped, never acked, blocks confirmation.
        var badRecord = new AccountingEnvelopeDto
        {
            Id = Guid.NewGuid(),
            Kind = AccountingRecordKind.Transaction,
            VersionId = Guid.NewGuid().ToString("N"),
            Ancestors = [],
            LogicalClock = 1,
            DeviceId = peerId,
            Deleted = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            Cipher = Convert.ToBase64String(new byte[64]),
        };
        var mirror = new AccountingMirrorDto
        {
            DeviceId = peerId,
            Fingerprint = service.Fingerprint(),
            Generation = 1,
            RecordCount = 1,
            Records = [badRecord],
        };
        mirror.ContentHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(
                    mirror.Records,
                    AccountingJsonContext.Default.ListAccountingEnvelopeDto)));
        server.SeedFile(AccountingSyncLayout.MirrorPath(peerId),
            JsonSerializer.SerializeToUtf8Bytes(
                mirror, AccountingJsonContext.Default.AccountingMirrorDto));

        var now = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var engine = new AccountingSyncEngine(server, service, () => now);

        // Schema-3 library, unconfirmed device: the bad record
        // cannot authenticate, so it is skipped (never acked,
        // never merged), confirmation does not land, nothing
        // is published over it, and a backoff appointment is
        // recorded instead of rescanning on every trigger.
        var first = await engine.SyncAsync();
        Assert.Equal(1, first.SkippedRemoteRecords);
        Assert.Equal(0, first.UploadedMirrors);
        Assert.Equal(now + AccountingSyncEngine.ScanBackoffInterval,
            first.ScanBackoffUntil);

        var before = server.RequestCount;
        var second = await engine.SyncAsync();
        Assert.Equal(1, second.SkippedRemoteRecords);
        // Deferred round keeps the original expiry.
        Assert.Equal(first.ScanBackoffUntil, second.ScanBackoffUntil);
        // Backoff round: manifest GET + mirror listing only.
        Assert.True(server.RequestCount - before <= 2,
            $"backoff round spent {server.RequestCount - before} requests");

        now = now.AddMinutes(31);
        var beforeThird = server.RequestCount;
        var third = await engine.SyncAsync();
        Assert.Equal(1, third.SkippedRemoteRecords);
        Assert.True(server.RequestCount - beforeThird > 2,
            "expired backoff must rescan");
        // The scheduled retry re-read and still failed, so a
        // fresh appointment is set one interval out.
        Assert.Equal(now + AccountingSyncEngine.ScanBackoffInterval,
            third.ScanBackoffUntil);
    }

    [Fact]
    public async Task Gc_SupersededBacklog_DeletesInBoundedBatches()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            diary.EncryptionSession = session;
            var store = new SqliteSyncStore(storage);
            var server = new FakeWebDavServer();
            var engine = new SyncEngine(store, session, server, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                DiarySnapshotEnabled = false,
                GcDeleteBudgetPerRound = 5,
                // Drain rounds below are no-change manual rounds;
                // zero interval makes GC due each round (the
                // interval itself is pinned by its own test).
                GcReferenceRecheckInterval = TimeSpan.Zero,
            });
            await session.SetupAsync(Password, new VaultKdfParameters(
                MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
                Salt: new byte[VaultKdfParameters.SaltSizeBytes]));

            var entries = new List<DiaryEntry>();
            for (var i = 0; i < 12; i++)
            {
                var entry = new DiaryEntry
                {
                    Title = $"日记{i}",
                    Content = $"<p>正文{i}</p>",
                    DiaryDate = new DateOnly(2026, 12, 14),
                };
                await diary.SaveAsync(entry);
                entries.Add(entry);
            }

            var init = await engine.InitializeLibraryAsync();
            Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
                $"init: {init.Outcome} {init.Detail}");

            foreach (var entry in entries)
            {
                entry.Content += "<p>改</p>";
                await diary.SaveAsync(entry);
            }

            var deletesBefore = server.RequestLog.Count(
                r => r.StartsWith("DELETE "));
            var round = await engine.SyncAsync(SyncTrigger.Manual);
            // Budget 5 counts actual GC requests: the reference
            // recheck (manifest GET) leaves 4 DELETEs.
            Assert.True(round.GcDeleted <= 4,
                $"GC deleted {round.GcDeleted} in one round, budget is 5 requests");
            Assert.True(round.GcDeleted > 0, "GC should still make progress");
            Assert.True(server.RequestLog.Count(
                    r => r.StartsWith("DELETE ")) - deletesBefore <= 4);

            // Later rounds keep draining the backlog in batches.
            var total = round.GcDeleted;
            for (var i = 0; i < 6 && total < 12; i++)
            {
                var next = await engine.SyncAsync(SyncTrigger.Manual);
                Assert.True(next.GcDeleted <= 4);
                total += next.GcDeleted;
            }

            Assert.Equal(12, total);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { /* best effort */ }
        }
    }
    private sealed record GcDevice(
        string DirectoryPath,
        SqliteDiaryRepository Diary,
        DiaryEncryptionSession Session,
        SqliteSyncStore Store,
        SyncEngine Engine,
        DiaryEntry Keep) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(DirectoryPath, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private static async Task<GcDevice> CreateGcDeviceAsync(
        FakeWebDavServer server, int gcBudget, TimeSpan recheckInterval,
        FakeTime? time = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var engine = new SyncEngine(store, session, server, new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            DiarySnapshotEnabled = false,
            GcDeleteBudgetPerRound = gcBudget,
            GcReferenceRecheckInterval = recheckInterval,
            TimeProvider = time ?? TimeProvider.System,
        });
        await session.SetupAsync(Password, new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        var keep = new DiaryEntry
        {
            Title = "保留",
            Content = "<p>正文</p>",
            DiaryDate = new DateOnly(2026, 12, 14),
        };
        await diary.SaveAsync(keep);
        var init = await engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        // Isolate the seeded candidates from the ancestor sweep.
        await store.SetMetaAsync("ancestorGcSweepV1", "1");
        return new GcDevice(directory, diary, session, store, engine, keep);
    }

    private static string FakeHash(int i) => i.ToString("x").PadLeft(64, '0');

    private static async Task SeedPendingGcAsync(
        SqliteSyncStore store, Guid entryId, int count, int offset = 0)
    {
        var map = new Dictionary<string, string>
        {
            [$"entry|{entryId:D}"] = string.Join(
                ",", Enumerable.Range(offset, count).Select(FakeHash)),
        };
        await store.SetMetaAsync(
            SyncMetaKeys.PendingGcHashes, JsonSerializer.Serialize(map));
    }

    private static async Task<int> PendingGcCountAsync(SqliteSyncStore store)
    {
        var raw = await store.GetMetaAsync(SyncMetaKeys.PendingGcHashes);
        if (string.IsNullOrEmpty(raw))
        {
            return 0;
        }

        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(raw)!;
        return map.Values.Sum(v => v.Split(
            ',', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Gc_NotFoundCandidates_CountAgainstActualRequestBudget()
    {
        var server = new FakeWebDavServer();
        using var device = await CreateGcDeviceAsync(server, gcBudget: 5, TimeSpan.Zero);
        await SeedPendingGcAsync(device.Store, device.Keep.Id, 12);

        // Budget 5 actual GC requests = 1 reference recheck
        // (manifest GET) + 4 DELETEs, even though every DELETE
        // answers 404. Unreached candidates stay queued.
        foreach (var expectedRemaining in new[] { 8, 4, 0 })
        {
            var deletesBefore = server.RequestLog.Count(
                r => r.StartsWith("DELETE "));
            var round = await device.Engine.SyncAsync(SyncTrigger.Manual);
            Assert.Equal(0, round.GcDeleted); // all 404
            Assert.Equal(4, server.RequestLog.Count(
                r => r.StartsWith("DELETE ")) - deletesBefore);
            Assert.Equal(expectedRemaining, await PendingGcCountAsync(device.Store));
        }
    }

    [Fact]
    public async Task Gc_MixedTombstoneDirectoryPendingAndBlob_ActualRequestsCappedPerRound()
    {
        var server = new FakeWebDavServer();
        using var device = await CreateGcDeviceAsync(server, gcBudget: 5, TimeSpan.Zero);

        // A tombstoned entry whose directory still holds files.
        var dead = new DiaryEntry
        {
            Title = "删掉",
            Content = "<p>gone</p>",
            DiaryDate = new DateOnly(2026, 12, 14),
        };
        await device.Diary.SaveAsync(dead);
        await device.Engine.SyncAsync(SyncTrigger.Manual);
        // Permanent delete only acts on a recycled entry: on a
        // live entry it is a no-op and raises no tombstone, so
        // the directory sweep below would never be queued.
        await device.Diary.DeleteAsync(dead.Id);
        await device.Diary.DeletePermanentlyAsync(dead.Id);
        await device.Engine.SyncAsync(SyncTrigger.Manual);
        var deadDirectory = $"{SyncLayout.EntriesDirectory}/{dead.Id:D}";
        server.SeedCollection(deadDirectory);
        for (var i = 0; i < 3; i++)
        {
            server.SeedFile($"{deadDirectory}/{FakeHash(100 + i)}.json", [1, 2, 3]);
        }

        await SeedPendingGcAsync(device.Store, device.Keep.Id, 4, offset: 200);
        await device.Store.QueueGcBlobCandidatesAsync(
            ["legacy:" + FakeHash(300), "legacy:" + FakeHash(301)]);

        // The dead directory holds 4 files: the entry's real
        // version file (the delete round cannot sweep it yet —
        // the tombstone was not in the remote manifest at that
        // round's start) plus the 3 seeded ones.
        // Round 1: recheck GET + directory PROPFIND + 3 file
        // DELETEs = 5; the last file, the directory DELETE,
        // pending hashes and blob candidates all wait.
        // Round 2: recheck + PROPFIND + last file DELETE +
        // directory DELETE + 1 pending 404 DELETE = 5.
        // Round 3: recheck + PROPFIND 404 (directory gone) + 3
        // pending DELETEs = 5.
        // Round 4: recheck + PROPFIND 404 + 2 blob DELETEs = 4.
        var expectedDeletes = new[] { 3, 3, 3, 2 };
        for (var roundIndex = 0; roundIndex < expectedDeletes.Length; roundIndex++)
        {
            var logBefore = server.RequestLog.Count;
            await device.Engine.SyncAsync(SyncTrigger.Manual);
            var roundLog = server.RequestLog.Skip(logBefore).ToList();
            Assert.Equal(expectedDeletes[roundIndex],
                roundLog.Count(r => r.StartsWith("DELETE ")));
            Assert.Equal(1, roundLog.Count(
                r => r == $"PROPFIND {deadDirectory}"));
            // Whole round: 1 manifest GET for the round itself
            // plus at most the 5-request GC budget.
            Assert.True(roundLog.Count <= 6,
                $"round {roundIndex} spent {roundLog.Count} requests: "
                + string.Join("; ", roundLog));
            if (roundIndex == 0)
            {
                Assert.True(server.Exists(deadDirectory),
                    "directory DELETE must wait for budget");
                Assert.Equal(4, await PendingGcCountAsync(device.Store));
                Assert.Equal(2, (await device.Store.GetGcBlobCandidatesAsync()).Count);
            }
        }

        Assert.False(server.Exists(deadDirectory));
        Assert.Equal(0, await PendingGcCountAsync(device.Store));
        Assert.Empty(await device.Store.GetGcBlobCandidatesAsync());
    }

    [Fact]
    public async Task Gc_ManualNoChangeRound_ObeysReferenceRecheckInterval()
    {
        var time = new FakeTime(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero));
        var server = new FakeWebDavServer();
        using var device = await CreateGcDeviceAsync(
            server, gcBudget: 20, TimeSpan.FromDays(1), time);

        // A round that moves data rechecks immediately and
        // stamps the recheck time.
        device.Keep.Content += "<p>改</p>";
        await device.Diary.SaveAsync(device.Keep);
        await device.Engine.SyncAsync(SyncTrigger.Manual);
        await SeedPendingGcAsync(device.Store, device.Keep.Id, 3, offset: 400);

        // Manual sync with no change inside the interval: no
        // GC recheck, no DELETEs, candidates retained.
        var deletesBefore = server.RequestLog.Count(r => r.StartsWith("DELETE "));
        await device.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(deletesBefore,
            server.RequestLog.Count(r => r.StartsWith("DELETE ")));
        Assert.Equal(3, await PendingGcCountAsync(device.Store));

        // After the interval the same manual round drains them.
        time.Now = time.Now.AddDays(1);
        await device.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(deletesBefore + 3,
            server.RequestLog.Count(r => r.StartsWith("DELETE ")));
        Assert.Equal(0, await PendingGcCountAsync(device.Store));
    }

}
