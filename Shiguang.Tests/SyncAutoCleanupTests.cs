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
[Collection("SyncSerial")]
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
}
