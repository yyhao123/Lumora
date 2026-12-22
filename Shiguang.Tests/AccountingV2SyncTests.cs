using System.Text.Json;
using Shiguang.Core;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Xunit.Abstractions;

namespace Shiguang.Tests;

/// <summary>
/// P2-B: accounting V2 per-device single-file mirror.
/// Compatibility mode dual-reads/dual-writes (old clients keep
/// working); V2Only publishes only the mirror. Merge semantics
/// are the existing entry-level merge in both modes.
/// </summary>
public sealed class AccountingV2SyncTests(ITestOutputHelper output)
{
    private const string Password = "correct horse battery staple";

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

    private static async Task<(DiaryEncryptionSession Session, MemoryMetaStore Meta)> NewSessionAsync()
    {
        var meta = new MemoryMetaStore();
        var session = new DiaryEncryptionSession(meta);
        await session.SetupAsync(Password, new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        return (session, meta);
    }

    private static async Task<DiaryEncryptionSession> JoinSessionAsync(MemoryMetaStore source)
    {
        var meta = new MemoryMetaStore { Meta = source.Meta };
        var session = new DiaryEncryptionSession(meta);
        await session.InitializeAsync();
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        return session;
    }

    private static AccountingPayloadDto Tx(long minor) => new()
    {
        LedgerId = AccountingService.DefaultLedgerId,
        TxType = AccountingTxType.Expense,
        AmountMinor = minor,
        OccurredOn = "2026-12-22",
        CategoryId = AccountingService.SeedCategoryId("food"),
        AccountId = AccountingService.DefaultAccountId,
    };

    private static async Task<(AccountingService A, MemoryAccountingStore StoreA,
        AccountingService B, MemoryAccountingStore StoreB)> TwoDevicesAsync()
    {
        var (sessionA, meta) = await NewSessionAsync();
        var sessionB = await JoinSessionAsync(meta);
        var storeA = new MemoryAccountingStore();
        var storeB = new MemoryAccountingStore();
        return (new AccountingService(storeA, sessionA), storeA,
            new AccountingService(storeB, sessionB), storeB);
    }

    private static AccountingSyncEngine Engine(
        FakeWebDavServer server, AccountingService service,
        AccountingSyncMode mode = AccountingSyncMode.Compatibility) =>
        new(server, service, mode);

    [Fact]
    public async Task Compatibility_DualWritesMirrorAndBuckets_OldTreeAloneStillReadable()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(1_234));

        var result = await Engine(server, a).SyncAsync();
        Assert.Equal(1, result.UploadedMirrors);
        Assert.True(result.UploadedBuckets > 0);
        var deviceA = storeA.Kv[AccountingKvKeys.DeviceId];
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(deviceA)));

        // Simulate an old client: it only ever sees the V1 tree.
        // Delete the mirror; B must still converge from buckets,
        // and B's compatibility round republishes its own mirror.
        await server.DeleteAsync(AccountingSyncLayout.MirrorPath(deviceA));
        await b.LoadAsync();
        var joined = await Engine(server, b).SyncAsync();
        Assert.Equal(0, joined.DownloadedMirrors);
        Assert.Single((await b.LoadAsync()).Transactions);
        Assert.Equal(1, joined.UploadedMirrors);
    }

    [Fact]
    public async Task Compatibility_DuplicateMirrorAndBuckets_NoConflicts()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(500));
        await Engine(server, a).SyncAsync();

        await b.LoadAsync();
        var joined = await Engine(server, b).SyncAsync();
        Assert.True(joined.DownloadedMirrors == 1,
            string.Join(", ", server.RequestLog));
        Assert.True(joined.DownloadedBuckets > 0);
        Assert.Equal(0, joined.NewConflicts);
        Assert.Single((await b.LoadAsync()).Transactions);

        // Repeat sync is idempotent.
        var again = await Engine(server, b).SyncAsync();
        Assert.Equal(0, again.NewConflicts);
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task V2Only_FreshLibrary_NoV1Tree_OneGetPerPeer()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(777));

        var published = await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();
        Assert.Equal(1, published.UploadedMirrors);
        Assert.Equal(0, published.UploadedBuckets);
        Assert.False(server.Exists(AccountingSyncLayout.ManifestPath));
        Assert.True(server.Exists(AccountingSyncLayout.V2ManifestPath));

        await b.LoadAsync();
        var logBefore = server.RequestLog.Count;
        var joined = await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.Equal(1, joined.DownloadedMirrors);
        Assert.Equal(0, joined.DownloadedBuckets);
        Assert.Single((await b.LoadAsync()).Transactions);
        var round = server.RequestLog.Skip(logBefore).ToList();
        Assert.DoesNotContain(round, r => r.Contains("/accounting/v1/")
            && !r.EndsWith("v1/manifest.json"));

        // No-change round: manifest GET + mirror listing + own
        // mirror existence from the listing; peer mirror acked by
        // ETag, nothing re-uploaded.
        logBefore = server.RequestLog.Count;
        var idle = await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.Equal(0, idle.DownloadedMirrors);
        Assert.Equal(0, idle.UploadedMirrors);
        Assert.True(server.RequestLog.Count - logBefore <= 4,
            string.Join(", ", server.RequestLog.Skip(logBefore)));
    }

    [Fact]
    public async Task V2Only_NoETags_StillReadsMirrorEveryRound()
    {
        var server = new FakeWebDavServer { OmitAllETags = true };
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();

        await b.LoadAsync();
        await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        // Without ETags nothing may be skipped on a guess: the
        // peer mirror is fetched again (1 GET, not 32 buckets).
        var again = await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.Equal(1, again.DownloadedMirrors);
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task V2Only_OldOnlyPeerBucketsStillRead()
    {
        // A publishes compatibility (buckets + mirror), then its
        // mirror is removed: A looks like an old-only device.
        // B in V2Only must still read A's buckets.
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(321));
        await Engine(server, a).SyncAsync();
        await server.DeleteAsync(
            AccountingSyncLayout.MirrorPath(storeA.Kv[AccountingKvKeys.DeviceId]));

        await b.LoadAsync();
        var joined = await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.True(joined.DownloadedBuckets > 0);
        Assert.Single((await b.LoadAsync()).Transactions);
        Assert.Equal(0, joined.UploadedBuckets);
        Assert.Equal(1, joined.UploadedMirrors);
    }

    [Fact]
    public async Task ConcurrentEdit_ConflictCopyInBothModes()
    {
        foreach (var mode in new[]
                 { AccountingSyncMode.Compatibility, AccountingSyncMode.V2Only })
        {
            var server = new FakeWebDavServer();
            var (a, _, b, _) = await TwoDevicesAsync();
            await a.LoadAsync();
            var tx = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
            await Engine(server, a, mode).SyncAsync();
            await b.LoadAsync();
            await Engine(server, b, mode).SyncAsync();

            // Offline concurrent edits of the same record.
            await a.SaveAsync(AccountingRecordKind.Transaction, tx.Id, Tx(200));
            await b.SaveAsync(AccountingRecordKind.Transaction, tx.Id, Tx(300));
            await Engine(server, a, mode).SyncAsync();
            var merged = await Engine(server, b, mode).SyncAsync();
            Assert.Equal(1, merged.UnresolvedConflicts);
            await Engine(server, a, mode).SyncAsync();
            var snapshotA = await a.LoadAsync();
            var snapshotB = await b.LoadAsync();
            Assert.Single(snapshotA.Transactions);
            Assert.Equal(
                snapshotA.Transactions[0].Payload.AmountMinor,
                snapshotB.Transactions[0].Payload.AmountMinor);
            Assert.Single(snapshotA.UnresolvedConflicts);
        }
    }

    [Fact]
    public async Task CorruptMirror_SkippedNotAckedNotOverwritten()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, storeB) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(999));
        await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var good = server.ReadRaw(mirrorPath)!;
        var truncated = good[..(good.Length / 2)];
        server.Corrupt(mirrorPath, truncated);

        await b.LoadAsync();
        var result = await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.True(result.SkippedRemoteRecords > 0);
        Assert.Empty((await b.LoadAsync()).Transactions);
        // Peer's file untouched; no ack recorded for it.
        Assert.Equal(truncated, server.ReadRaw(mirrorPath));
        Assert.DoesNotContain(storeB.Kv.Keys,
            k => k.StartsWith(AccountingKvKeys.SyncV2AckEtagPrefix));

        // Restored mirror merges on the next round.
        server.Corrupt(mirrorPath, good);
        await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task MirrorIdentityAndFingerprintMismatch_Skipped()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(111));
        await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var mirror = JsonSerializer.Deserialize(
            server.ReadRaw(mirrorPath)!,
            AccountingJsonContext.Default.AccountingMirrorDto)!;
        mirror.Fingerprint = new string('0', mirror.Fingerprint.Length);
        server.Corrupt(mirrorPath, JsonSerializer.SerializeToUtf8Bytes(
            mirror, AccountingJsonContext.Default.AccountingMirrorDto));

        await b.LoadAsync();
        var result = await Engine(server, b, AccountingSyncMode.V2Only).SyncAsync();
        Assert.True(result.SkippedRemoteRecords > 0);
        Assert.Empty((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task MirrorNewerSchema_StopsAccountingLine()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var mirror = JsonSerializer.Deserialize(
            server.ReadRaw(mirrorPath)!,
            AccountingJsonContext.Default.AccountingMirrorDto)!;
        mirror.SchemaVersion = 99;
        server.Corrupt(mirrorPath, JsonSerializer.SerializeToUtf8Bytes(
            mirror, AccountingJsonContext.Default.AccountingMirrorDto));

        await b.LoadAsync();
        await Assert.ThrowsAsync<AccountingSyncSchemaException>(() =>
            Engine(server, b, AccountingSyncMode.V2Only).SyncAsync());
    }

    [Fact]
    public async Task OwnMirrorDeleted_RepublishedDespiteHash()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, _, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(222));
        await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        await server.DeleteAsync(mirrorPath);

        var again = await Engine(server, a, AccountingSyncMode.V2Only).SyncAsync();
        Assert.Equal(1, again.UploadedMirrors);
        Assert.True(server.Exists(mirrorPath));
    }

    [Fact]
    public async Task DualWriteMirrorPutFails_RetryRecoversWithoutDuplicates()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(444));

        var meter = new MeasuredDavClient(server);
        var failMirror = true;
        meter.Before = (method, path, _) =>
        {
            if (failMirror && method == "PUT"
                && path.Contains(AccountingSyncLayout.V2DevicesDirectory))
            {
                throw new Shiguang.Core.Sync.WebDavSyncException(
                    Shiguang.Core.Sync.WebDavErrorKind.ServerError, method, 503);
            }

            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<Shiguang.Core.Sync.WebDavSyncException>(() =>
            new AccountingSyncEngine(meter, a).SyncAsync());

        // V1 buckets landed before the mirror failed; retry sends
        // only the mirror and B converges with no conflicts.
        failMirror = false;
        var retry = await new AccountingSyncEngine(meter, a).SyncAsync();
        Assert.Equal(0, retry.UploadedBuckets);
        Assert.Equal(1, retry.UploadedMirrors);
        await b.LoadAsync();
        var joined = await Engine(server, b).SyncAsync();
        Assert.Equal(0, joined.NewConflicts);
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task Inventory_DedupesMirrorAndBuckets_DeleteRemovesBoth()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, storeB) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(555));
        await Engine(server, a).SyncAsync();
        await b.LoadAsync();
        await Engine(server, b).SyncAsync();
        var deviceA = storeA.Kv[AccountingKvKeys.DeviceId];
        var deviceB = storeB.Kv[AccountingKvKeys.DeviceId];

        var inventory = await SyncDeviceInventory.ListAsync(
            server, null, deviceB, null);
        var accounting = inventory
            .Where(d => d.Line == SyncDeviceLine.Accounting).ToList();
        Assert.Equal(2, accounting.Count);
        var orphan = Assert.Single(accounting, d => d.DeviceId == deviceA);
        Assert.True(orphan.CanDelete);
        Assert.True(orphan.FileCount > 1);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncDeviceInventory.DeleteAsync(
                server, SyncDeviceLine.Accounting, deviceB, deviceB));
        await SyncDeviceInventory.DeleteAsync(
            server, SyncDeviceLine.Accounting, deviceA, deviceB);
        Assert.False(server.Exists(AccountingSyncLayout.MirrorPath(deviceA)));
        Assert.False(server.Exists(AccountingSyncLayout.DeviceDirectory(deviceA)));
    }

    [Fact]
    public async Task FullBuckets_RequestCounts_V1CompatPureV2()
    {
        // Fixed synthetic sample: enough transactions to occupy
        // (nearly) all 32 buckets.
        var (sessionA, meta) = await NewSessionAsync();
        var a = new AccountingService(new MemoryAccountingStore(), sessionA);
        await a.LoadAsync();
        for (var i = 0; i < 220; i++)
        {
            await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100 + i));
        }

        async Task<(int Gets, int Puts, int Total)> JoinCountsAsync(
            string label, AccountingSyncMode publishMode,
            AccountingSyncMode joinMode, bool deleteMirror)
        {
            var server = new FakeWebDavServer();
            await Engine(server, a, publishMode).SyncAsync();
            var buckets = 0;
            long bucketBytes = 0;
            try
            {
                foreach (var device in await server.ListAsync(
                             AccountingSyncLayout.DevicesDirectory))
                {
                    var files = await server.ListAsync(
                        AccountingSyncLayout.DeviceDirectory(device.Name));
                    buckets += files.Count;
                    bucketBytes += files.Sum(f => f.ContentLength ?? 0);
                }
            }
            catch (Shiguang.Core.Sync.WebDavSyncException)
            {
                // Pure V2: no V1 tree at all.
            }

            if (deleteMirror)
            {
                foreach (var entry in await server.ListAsync(
                             AccountingSyncLayout.V2DevicesDirectory))
                {
                    await server.DeleteAsync(
                        $"{AccountingSyncLayout.V2DevicesDirectory}/{entry.Name}");
                }
            }

            var b = new AccountingService(
                new MemoryAccountingStore(), await JoinSessionAsync(meta));
            await b.LoadAsync();
            var before = server.RequestLog.Count;
            var joined = await Engine(server, b, joinMode).SyncAsync();
            var round = server.RequestLog.Skip(before).ToList();
            var gets = round.Count(r => r.StartsWith("GET"));
            var puts = round.Count(r => r.StartsWith("PUT"));
            output.WriteLine(
                $"{label}: bucketsOnServer={buckets} join GET={gets} PUT={puts} " +
                $"total={round.Count} downloadedBuckets={joined.DownloadedBuckets} " +
                $"downloadedMirrors={joined.DownloadedMirrors} " +
                $"uploadedBuckets={joined.UploadedBuckets} " +
                $"uploadedMirrors={joined.UploadedMirrors} " +
                $"bucketBytes={bucketBytes}");
            Assert.Equal(220, (await b.LoadAsync()).Transactions.Count);
            return (gets, puts, round.Count);
        }

        // V1-only view of a compatibility library (mirror removed,
        // joining device in V2Only still reads old-only buckets but
        // publishes one mirror): download cost is the bucket cost.
        var v1 = await JoinCountsAsync("v1-buckets",
            AccountingSyncMode.Compatibility, AccountingSyncMode.V2Only,
            deleteMirror: true);
        var compat = await JoinCountsAsync("compat-dual",
            AccountingSyncMode.Compatibility, AccountingSyncMode.Compatibility,
            deleteMirror: false);
        var pure = await JoinCountsAsync("pure-v2",
            AccountingSyncMode.V2Only, AccountingSyncMode.V2Only,
            deleteMirror: false);

        Assert.True(v1.Gets >= 30, $"v1 GETs {v1.Gets}");
        Assert.True(pure.Gets <= 3, $"pure V2 GETs {pure.Gets}");
        Assert.Equal(1, pure.Puts);
        Assert.True(pure.Total < v1.Total / 3,
            $"pure {pure.Total} vs v1 {v1.Total}");
        Assert.True(compat.Total >= v1.Total);
    }
}
