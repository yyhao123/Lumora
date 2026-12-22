using System.Text.Json;
using Shiguang.Core;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Xunit.Abstractions;

namespace Shiguang.Tests;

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

    private static AccountingSyncEngine Engine(FakeWebDavServer server, AccountingService service) =>
        new(server, service);

    internal static async Task SeedLegacyAsync(FakeWebDavServer server, AccountingService service)
    {
        var id = await service.DeviceIdAsync();
        server.SeedCollection(AccountingSyncLayout.DevicesDirectory);
        server.SeedCollection(AccountingSyncLayout.DeviceDirectory(id));
        server.SeedFile(AccountingSyncLayout.ManifestPath, JsonSerializer.SerializeToUtf8Bytes(
            new AccountingManifestDto { DeviceId = id, Fingerprint = service.Fingerprint() },
            AccountingJsonContext.Default.AccountingManifestDto));
        foreach (var group in (await service.Store.LoadAllAsync()).GroupBy(e => AccountingSyncLayout.BucketOf(e.Id)))
        {
            var bucket = new AccountingBucketDto
            {
                DeviceId = id, Bucket = group.Key, Generation = group.Max(e => e.LogicalClock),
                Records = group.OrderBy(e => e.Id).ToList(),
            };
            server.SeedFile(AccountingSyncLayout.BucketPath(id, group.Key),
                JsonSerializer.SerializeToUtf8Bytes(bucket, AccountingJsonContext.Default.AccountingBucketDto));
        }
    }

    [Fact]
    public async Task Migration_IncludesOwnAndMirroredBuckets_IndependentLocalConfirmation()
    {
        var server = new FakeWebDavServer();
        var (a, sa, b, sb) = await TwoDevicesAsync();
        await a.LoadAsync();
        await b.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        await server.DeleteAsync(AccountingSyncLayout.V2ManifestPath);
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(200));
        await SeedLegacyAsync(server, a);
        await b.SaveAsync(AccountingRecordKind.Transaction, null, Tx(300));
        await SeedLegacyAsync(server, b);
        var old = server.ReadRaw(AccountingSyncLayout.ManifestPath);
        sb.Rows.Clear();
        var migrated = await Engine(server, b).SyncAsync();
        Assert.True(migrated.DownloadedBuckets > 0);
        Assert.Equal(1, migrated.DownloadedMirrors);
        Assert.Equal(3, (await b.LoadAsync()).Transactions.Count);
        Assert.Equal(old, server.ReadRaw(AccountingSyncLayout.ManifestPath));
        Assert.True((await Engine(server, a).SyncAsync()).DownloadedBuckets > 0);
        Assert.Equal(3, (await a.LoadAsync()).Transactions.Count);
        sa.Kv.Remove(AccountingKvKeys.SyncV2Confirmed);
        Assert.Equal(0, (await Engine(server, a).SyncAsync()).NewConflicts);
        Assert.Equal(3, (await a.LoadAsync()).Transactions.Count);
        var start = server.RequestLog.Count;
        Assert.Equal(0, (await Engine(server, a).SyncAsync()).UploadedMirrors);
        Assert.DoesNotContain(server.RequestLog.Skip(start), r => r.Contains("/v1/"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("bare")]
    [InlineData("W/\"weak\"")]
    [InlineData("\"in valid\"")]
    [InlineData("\"one\",\"two\"")]
    public void UnreliableETags_AreNeverConfirmation(string? tag)
    {
        Assert.False(Shiguang.Core.Sync.WebDavCapabilityProbe.IsStrongETag(tag));
    }

    [Fact]
    public async Task FutureManifest_StopsBeforeListingOrWriting()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await Engine(server, a).SyncAsync();
        var path = AccountingSyncLayout.V2ManifestPath;
        var manifest = JsonSerializer.Deserialize(server.ReadRaw(path)!,
            AccountingJsonContext.Default.AccountingManifestDto)!;
        manifest.SchemaVersion++;
        server.Corrupt(path, JsonSerializer.SerializeToUtf8Bytes(manifest,
            AccountingJsonContext.Default.AccountingManifestDto));
        var start = server.RequestLog.Count;
        await Assert.ThrowsAsync<AccountingSyncSchemaException>(() => Engine(server, b).SyncAsync());
        Assert.Equal(["GET " + path], server.RequestLog.Skip(start));
    }

    [Fact]
    public async Task InterruptedReadback_NoConfirmation_ReimportsAllBuckets()
    {
        var server = new FakeWebDavServer { WeakETags = true };
        var (a, _, b, sb) = await TwoDevicesAsync();
        await a.LoadAsync();
        await b.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(7));
        await SeedLegacyAsync(server, a);
        var own = AccountingSyncLayout.MirrorPath(await b.DeviceIdAsync());
        var meter = new MeasuredDavClient(server)
        {
            Before = (method, path, _) => method == "GET" && path == own
                ? throw new OperationCanceledException() : Task.CompletedTask,
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new AccountingSyncEngine(meter, b).SyncAsync());
        Assert.True(server.Exists(own));
        Assert.False(sb.Kv.ContainsKey(AccountingKvKeys.SyncV2Confirmed));
        Assert.False(sb.Kv.ContainsKey(AccountingKvKeys.SyncV2PublishHash));
        server.Corrupt(own, server.ReadRaw(own)![..100]); // torn PUT before retry
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(8));
        await SeedLegacyAsync(server, a);
        Assert.True((await Engine(server, b).SyncAsync()).DownloadedBuckets > 0);
        Assert.Equal(2, (await b.LoadAsync()).Transactions.Count);
        Assert.Equal(0, (await Engine(server, b).SyncAsync()).DownloadedBuckets);
    }

    [Fact]
    public async Task WeakUnchangedETag_DoesNotHideChangedMirror()
    {
        var server = new FakeWebDavServer { WeakETags = true };
        var (a, _, b, sb) = await TwoDevicesAsync();
        await a.LoadAsync();
        await b.LoadAsync();
        await Engine(server, a).SyncAsync();
        var path = AccountingSyncLayout.MirrorPath(await a.DeviceIdAsync());
        var old = server.ReadRaw(path)!;
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        var changed = server.ReadRaw(path)!;
        server.Corrupt(path, old);
        await Engine(server, b).SyncAsync();
        server.Corrupt(path, changed); // same weak ETag
        Assert.Equal(1, (await Engine(server, b).SyncAsync()).DownloadedMirrors);
        Assert.Single((await b.LoadAsync()).Transactions);
        Assert.DoesNotContain(sb.Kv.Keys, k => k.StartsWith(AccountingKvKeys.SyncV2AckEtagPrefix));
    }

    [Fact]
    public async Task V2Only_FreshLibrary_NoV1Tree_OneGetPerPeer()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(777));

        var published = await Engine(server, a).SyncAsync();
        Assert.Equal(1, published.UploadedMirrors);
        Assert.Equal(0, published.UploadedBuckets);
        Assert.False(server.Exists(AccountingSyncLayout.ManifestPath));
        Assert.True(server.Exists(AccountingSyncLayout.V2ManifestPath));

        await b.LoadAsync();
        var logBefore = server.RequestLog.Count;
        var joined = await Engine(server, b).SyncAsync();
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
        var idle = await Engine(server, b).SyncAsync();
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
        await Engine(server, a).SyncAsync();

        await b.LoadAsync();
        await Engine(server, b).SyncAsync();
        // Without ETags nothing may be skipped on a guess: the
        // peer mirror is fetched again (1 GET, not 32 buckets).
        var again = await Engine(server, b).SyncAsync();
        Assert.Equal(1, again.DownloadedMirrors);
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task V2Only_OldOnlyPeerBucketsStillRead()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(321));
        await SeedLegacyAsync(server, a);
        await b.LoadAsync();
        var joined = await Engine(server, b).SyncAsync();
        Assert.True(joined.DownloadedBuckets > 0);
        Assert.Single((await b.LoadAsync()).Transactions);
        Assert.Equal(0, joined.UploadedBuckets);
        Assert.Equal(1, joined.UploadedMirrors);
    }

    [Fact]
    public async Task ConcurrentEdit_ConflictCopyAfterMigrationAndFresh()
    {
        foreach (var migrate in new[] { false, true })
        {
            var server = new FakeWebDavServer();
            var (a, _, b, _) = await TwoDevicesAsync();
            await a.LoadAsync();
            var tx = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
            if (migrate) await SeedLegacyAsync(server, a);
            await Engine(server, a).SyncAsync();
            await b.LoadAsync();
            await Engine(server, b).SyncAsync();

            // Offline concurrent edits of the same record.
            await a.SaveAsync(AccountingRecordKind.Transaction, tx.Id, Tx(200));
            await b.SaveAsync(AccountingRecordKind.Transaction, tx.Id, Tx(300));
            await Engine(server, a).SyncAsync();
            var merged = await Engine(server, b).SyncAsync();
            Assert.Equal(1, merged.UnresolvedConflicts);
            await Engine(server, a).SyncAsync();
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
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var good = server.ReadRaw(mirrorPath)!;
        var truncated = good[..(good.Length / 2)];
        server.Corrupt(mirrorPath, truncated);

        await b.LoadAsync();
        var result = await Engine(server, b).SyncAsync();
        Assert.True(result.SkippedRemoteRecords > 0);
        Assert.Empty((await b.LoadAsync()).Transactions);
        // Peer's file untouched; no ack recorded for it.
        Assert.Equal(truncated, server.ReadRaw(mirrorPath));
        Assert.DoesNotContain(storeB.Kv.Keys,
            k => k.StartsWith(AccountingKvKeys.SyncV2AckEtagPrefix));

        // Restored mirror merges on the next round.
        server.Corrupt(mirrorPath, good);
        await Engine(server, b).SyncAsync();
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task MirrorIdentityAndFingerprintMismatch_Skipped()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(111));
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var mirror = JsonSerializer.Deserialize(
            server.ReadRaw(mirrorPath)!,
            AccountingJsonContext.Default.AccountingMirrorDto)!;
        mirror.Fingerprint = new string('0', mirror.Fingerprint.Length);
        server.Corrupt(mirrorPath, JsonSerializer.SerializeToUtf8Bytes(
            mirror, AccountingJsonContext.Default.AccountingMirrorDto));

        await b.LoadAsync();
        var result = await Engine(server, b).SyncAsync();
        Assert.True(result.SkippedRemoteRecords > 0);
        Assert.Empty((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task MirrorNewerSchema_StopsAccountingLine()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await Engine(server, a).SyncAsync();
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
            Engine(server, b).SyncAsync());
    }

    [Fact]
    public async Task OwnMirrorDeleted_RepublishedDespiteHash()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, _, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(222));
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        await server.DeleteAsync(mirrorPath);

        var again = await Engine(server, a).SyncAsync();
        Assert.Equal(1, again.UploadedMirrors);
        Assert.True(server.Exists(mirrorPath));
    }

    [Fact]
    public async Task MigrationMirrorPutFails_RetryRecoversWithoutDuplicates()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(444));

        await SeedLegacyAsync(server, a);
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

        Assert.False(server.Exists(AccountingSyncLayout.V2ManifestPath));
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
        await SeedLegacyAsync(server, a);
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
    public async Task FullBuckets_RequestCounts_MigrationAndPureV2()
    {
        // Fixed synthetic sample: enough transactions to occupy
        // (nearly) all 32 buckets.
        var (sessionA, meta) = await NewSessionAsync();
        var a = new AccountingService(new MemoryAccountingStore(), sessionA);
        await a.LoadAsync();
        var missing = Enumerable.Range(0, 32).ToHashSet();
        for (var i = 0; i < 220; i++)
        {
            Guid id;
            do { id = Guid.NewGuid(); } while (missing.Count > 0 && !missing.Remove(AccountingSyncLayout.BucketOf(id)));
            await a.SaveAsync(AccountingRecordKind.Transaction, id, Tx(100 + i));
        }

        async Task<(int Gets, int Puts, int Total)> JoinCountsAsync(bool legacy)
        {
            var server = new FakeWebDavServer { OmitAllETags = true };
            if (legacy) await SeedLegacyAsync(server, a);
            else await Engine(server, a).SyncAsync();
            var b = new AccountingService(new MemoryAccountingStore(), await JoinSessionAsync(meta));
            await b.LoadAsync();
            var meter = new MeasuredDavClient(server);
            var engine = new AccountingSyncEngine(meter, b);
            var before = server.RequestLog.Count;
            meter.Start();
            var joined = await engine.SyncAsync();
            meter.Report(legacy ? "migration" : "pure", output);
            var round = server.RequestLog.Skip(before).ToList();
            Assert.Equal(220, (await b.LoadAsync()).Transactions.Count);
            Assert.Equal(0, joined.UploadedBuckets);
            if (legacy)
            {
                Assert.Equal(32, joined.DownloadedBuckets);
                meter.Start();
                var idle = await engine.SyncAsync();
                meter.Report("post-migration", output);
                Assert.Equal(0, idle.DownloadedBuckets);
                Assert.Equal(0, idle.UploadedMirrors);
            }
            return (round.Count(r => r.StartsWith("GET")), round.Count(r => r.StartsWith("PUT")), round.Count);
        }

        var v1 = await JoinCountsAsync(true);
        var pure = await JoinCountsAsync(false);
        Assert.True(v1.Gets >= 30, $"v1 GETs {v1.Gets}");
        Assert.True(pure.Gets <= 3, $"pure V2 GETs {pure.Gets}");
        Assert.Equal(1, pure.Puts);
        Assert.True(pure.Total < v1.Total / 3,
            $"pure {pure.Total} vs v1 {v1.Total}");
    }
}
