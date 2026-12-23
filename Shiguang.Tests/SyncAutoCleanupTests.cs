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
                SchemaVersion = 2,
                LegacySource = false,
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

        // Unconfirmed migration cannot authenticate the bad
        // record: the failure surfaces, and records a backoff.
        await Assert.ThrowsAsync<AccountingSyncManifestException>(
            () => engine.SyncAsync());

        var before = server.RequestCount;
        var second = await engine.SyncAsync();
        Assert.Equal(1, second.SkippedRemoteRecords);
        Assert.NotNull(second.ScanBackoffUntil);
        // Backoff round: manifest GET + mirror listing only.
        Assert.True(server.RequestCount - before <= 2,
            $"backoff round spent {server.RequestCount - before} requests");

        now = now.AddMinutes(31);
        var beforeThird = server.RequestCount;
        await Assert.ThrowsAsync<AccountingSyncManifestException>(
            () => engine.SyncAsync());
        Assert.True(server.RequestCount - beforeThird > 2,
            "expired backoff must rescan");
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

            var round = await engine.SyncAsync(SyncTrigger.Manual);
            Assert.True(round.GcDeleted <= 5,
                $"GC deleted {round.GcDeleted} in one round, budget is 5");
            Assert.True(round.GcDeleted > 0, "GC should still make progress");

            // Manual rounds keep draining the backlog in batches.
            var total = round.GcDeleted;
            for (var i = 0; i < 6 && total < 12; i++)
            {
                var next = await engine.SyncAsync(SyncTrigger.Manual);
                Assert.True(next.GcDeleted <= 5);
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
}
