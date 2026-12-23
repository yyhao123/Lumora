using System.Security.Cryptography;
using System.Text;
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
        public int UpsertCount { get; set; }

        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>(
                Rows.Values.Select(r => r.Clone()).ToList());

        public Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken cancellationToken = default)
        {
            UpsertCount++;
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

    private static async Task<(AccountingService A, MemoryAccountingStore StoreA,
        AccountingService B, MemoryAccountingStore StoreB,
        AccountingService C, MemoryAccountingStore StoreC)> ThreeDevicesAsync()
    {
        var (sessionA, meta) = await NewSessionAsync();
        var storeA = new MemoryAccountingStore();
        var storeB = new MemoryAccountingStore();
        var storeC = new MemoryAccountingStore();
        return (new AccountingService(storeA, sessionA), storeA,
            new AccountingService(storeB, await JoinSessionAsync(meta)), storeB,
            new AccountingService(storeC, await JoinSessionAsync(meta)), storeC);
    }

    // Pre-V2 residue as literal paths/bytes: production code has
    // no V1 symbols left, and a round must neither read nor
    // reclaim these files.
    private const string V1ManifestPath = "shiguang-sync/accounting/v1/manifest.json";
    private const string V1BucketPath =
        "shiguang-sync/accounting/v1/devices/0123456789abcdef0123456789abcdef/bucket-00.json";

    private static void SeedV1Residue(FakeWebDavServer server)
    {
        server.SeedCollection("shiguang-sync/accounting/v1");
        server.SeedCollection("shiguang-sync/accounting/v1/devices");
        server.SeedCollection(
            "shiguang-sync/accounting/v1/devices/0123456789abcdef0123456789abcdef");
        server.SeedFile(V1ManifestPath, Encoding.UTF8.GetBytes(
            "{\"format\":\"shiguang-accounting-sync/v1\",\"schemaVersion\":1,"
            + "\"deviceId\":\"0123456789abcdef0123456789abcdef\"}"));
        server.SeedFile(V1BucketPath, Encoding.UTF8.GetBytes(
            "{\"format\":\"shiguang-accounting-bucket/v1\",\"records\":[]}"));
    }

    private static void AssertNoV1Access(
        FakeWebDavServer server, int logFrom, byte[]? manifestBefore, byte[]? bucketBefore)
    {
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r.Contains("/accounting/v1/"));
        Assert.Equal(manifestBefore, server.ReadRaw(V1ManifestPath));
        Assert.Equal(bucketBefore, server.ReadRaw(V1BucketPath));
    }

    // Same-length corruption: flip one hex char of contentHash.
    // Listing signature (no/weak ETag + length) is unchanged, so
    // only an actual re-read can tell bad from repaired.
    private static byte[] FlipContentHash(byte[] mirrorBytes)
    {
        var text = Encoding.UTF8.GetString(mirrorBytes);
        var at = text.IndexOf("\"contentHash\":\"", StringComparison.Ordinal);
        Assert.True(at >= 0);
        var chars = text.ToCharArray();
        var i = at + "\"contentHash\":\"".Length;
        chars[i] = chars[i] == '0' ? '1' : '0';
        var flipped = Encoding.UTF8.GetBytes(new string(chars));
        Assert.Equal(mirrorBytes.Length, flipped.Length);
        return flipped;
    }

    [Fact]
    public async Task LegacySourceManifest_EmptyDeviceJoinsV2_NoV1Access()
    {
        // The migration-era library: schema-3 manifest carrying
        // legacySource=true, complete per-device mirrors, and
        // pre-V2 residue still on the server. An empty device
        // joins straight from V2 — entries, tombstone and the
        // deterministic conflict copy — without anyone editing
        // the manifest and without touching the residue.
        var server = new FakeWebDavServer();
        var (a, storeA, b, _, c, storeC) = await ThreeDevicesAsync();
        await a.LoadAsync();
        var keep = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        var doomed = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(200));
        var contested = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(300));
        await Engine(server, a).SyncAsync();
        await b.LoadAsync();
        await Engine(server, b).SyncAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, contested.Id, Tx(301));
        await b.SaveAsync(AccountingRecordKind.Transaction, contested.Id, Tx(302));
        await Engine(server, a).SyncAsync();
        var conflictRound = await Engine(server, b).SyncAsync();
        Assert.Equal(1, conflictRound.UnresolvedConflicts);
        await a.DeleteAsync(doomed.Id); // tombstone
        await Engine(server, a).SyncAsync();

        // Rewrite the manifest as the migration-era build left
        // it, and seed the pre-V2 residue beside the V2 tree.
        var deviceA = storeA.Kv[AccountingKvKeys.DeviceId];
        var legacyManifest = Encoding.UTF8.GetBytes(
            "{\"legacySource\":true,\"format\":\"shiguang-accounting-sync/v2\","
            + "\"schemaVersion\":3,\"fingerprint\":\"" + a.Fingerprint() + "\","
            + "\"updatedAt\":\"2026-12-22T00:00:00+00:00\",\"deviceId\":\""
            + deviceA + "\"}");
        server.Corrupt(AccountingSyncLayout.V2ManifestPath, legacyManifest);
        SeedV1Residue(server);
        var v1Manifest = server.ReadRaw(V1ManifestPath);
        var v1Bucket = server.ReadRaw(V1BucketPath);

        await c.LoadAsync();
        var logFrom = server.RequestLog.Count;
        var joined = await Engine(server, c).SyncAsync();
        Assert.Equal(0, joined.SkippedRemoteRecords);
        Assert.True(joined.DownloadedMirrors >= 2);
        Assert.Equal(1, joined.UploadedMirrors);
        var snapshot = await c.LoadAsync();
        Assert.Equal(2, snapshot.Transactions.Count);
        Assert.Contains(snapshot.Transactions, t => t.Id == keep.Id
            && t.Payload.AmountMinor == 100);
        Assert.DoesNotContain(snapshot.Transactions, t => t.Id == doomed.Id);
        Assert.True(storeC.Rows[doomed.Id].Deleted, "tombstone must join");
        var conflict = Assert.Single(snapshot.UnresolvedConflicts);
        Assert.Equal(contested.Id, conflict.Payload.ConflictEntryId);
        // Manifest untouched (legacySource still true), residue
        // untouched, and not one request touched the V1 tree.
        Assert.Equal(legacyManifest, server.ReadRaw(AccountingSyncLayout.V2ManifestPath));
        AssertNoV1Access(server, logFrom, v1Manifest, v1Bucket);

        // Ordinary + idle rounds likewise never probe V1.
        logFrom = server.RequestLog.Count;
        await Engine(server, a).SyncAsync();
        await Engine(server, c).SyncAsync();
        var idle = await Engine(server, c).SyncAsync();
        Assert.Equal(0, idle.UploadedMirrors);
        AssertNoV1Access(server, logFrom, v1Manifest, v1Bucket);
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
    public async Task InterruptedReadback_NoConfirmation_RepublishesAfterTornPut()
    {
        var server = new FakeWebDavServer { WeakETags = true };
        var (a, _, b, sb) = await TwoDevicesAsync();
        await a.LoadAsync();
        await b.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(7));
        await Engine(server, a).SyncAsync();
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
        await Engine(server, a).SyncAsync();
        // Pending flag standing: own truncated mirror is ignored
        // and republished from the merged local ledger; the peer
        // mirror is re-read whole.
        var retry = await Engine(server, b).SyncAsync();
        Assert.Equal(0, retry.SkippedRemoteRecords);
        Assert.Equal(2, (await b.LoadAsync()).Transactions.Count);
        // Weak ETags: peer mirror re-reads, but nothing re-uploads.
        Assert.Equal(0, (await Engine(server, b).SyncAsync()).UploadedMirrors);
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
        Assert.False(server.Exists(V1ManifestPath));
        Assert.True(server.Exists(AccountingSyncLayout.V2ManifestPath));

        await b.LoadAsync();
        var logBefore = server.RequestLog.Count;
        var joined = await Engine(server, b).SyncAsync();
        Assert.Equal(1, joined.DownloadedMirrors);
        Assert.Single((await b.LoadAsync()).Transactions);
        Assert.DoesNotContain(server.RequestLog.Skip(logBefore),
            r => r.Contains("/accounting/v1/"));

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
    public async Task MergePersist_WritesOnlyChangedRecords()
    {
        // 2026-12-23 exit freeze: merge-persist used to re-upsert
        // every winner/conflict each round (a SQLite connection +
        // fsync apiece) while holding the accounting gate. An
        // idle round must write nothing; one remote edit must
        // write just that record.
        var server = new FakeWebDavServer();
        var (a, _, b, storeB) = await TwoDevicesAsync();
        await a.LoadAsync();
        var tx = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        await b.LoadAsync();
        await Engine(server, b).SyncAsync();
        Assert.Single((await b.LoadAsync()).Transactions);

        storeB.UpsertCount = 0;
        await Engine(server, b).SyncAsync();
        Assert.Equal(0, storeB.UpsertCount);

        await a.SaveAsync(AccountingRecordKind.Transaction, tx.Id, Tx(200));
        await Engine(server, a).SyncAsync();
        storeB.UpsertCount = 0;
        await Engine(server, b).SyncAsync();
        Assert.Equal(1, storeB.UpsertCount);
        Assert.Equal(200, (await b.LoadAsync()).Transactions[0].Payload.AmountMinor);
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
    public async Task V1ResidueOnly_NotRead_FreshV2FromLocalLedger()
    {
        // A library that only ever had the pre-V2 tree is out of
        // migration scope: the residue is not probed or read, a
        // fresh V2 tree is initialized from the local ledger,
        // and the residue is left exactly as found.
        var server = new FakeWebDavServer();
        SeedV1Residue(server);
        var v1Manifest = server.ReadRaw(V1ManifestPath);
        var v1Bucket = server.ReadRaw(V1BucketPath);
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(321));
        var logFrom = server.RequestLog.Count;
        var published = await Engine(server, a).SyncAsync();
        Assert.Equal(1, published.UploadedMirrors);
        Assert.True(server.Exists(AccountingSyncLayout.V2ManifestPath));
        await b.LoadAsync();
        var joined = await Engine(server, b).SyncAsync();
        Assert.Equal(1, joined.DownloadedMirrors);
        Assert.Single((await b.LoadAsync()).Transactions);
        AssertNoV1Access(server, logFrom, v1Manifest, v1Bucket);
    }

    [Fact]
    public async Task ConcurrentEdit_ConflictCopyConverges()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        var tx = await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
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
    public async Task MirrorPutFails_RetryRecoversWithoutDuplicates()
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

        // Manifest lands before the mirror PUT, so the retry
        // runs against a known scope with the pending flag up.
        Assert.True(server.Exists(AccountingSyncLayout.V2ManifestPath));
        failMirror = false;
        var retry = await new AccountingSyncEngine(meter, a).SyncAsync();
        Assert.Equal(1, retry.UploadedMirrors);
        await b.LoadAsync();
        var joined = await Engine(server, b).SyncAsync();
        Assert.Equal(0, joined.NewConflicts);
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task PureV2_RequestCounts_JoinAndIdle()
    {
        var (sessionA, meta) = await NewSessionAsync();
        var a = new AccountingService(new MemoryAccountingStore(), sessionA);
        await a.LoadAsync();
        for (var i = 0; i < 220; i++)
        {
            await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100 + i));
        }

        var server = new FakeWebDavServer { OmitAllETags = true };
        SeedV1Residue(server);
        var v1Manifest = server.ReadRaw(V1ManifestPath);
        var v1Bucket = server.ReadRaw(V1BucketPath);
        await Engine(server, a).SyncAsync();
        var b = new AccountingService(new MemoryAccountingStore(), await JoinSessionAsync(meta));
        await b.LoadAsync();
        var meter = new MeasuredDavClient(server);
        var engine = new AccountingSyncEngine(meter, b);
        var before = server.RequestLog.Count;
        meter.Start();
        var joined = await engine.SyncAsync();
        meter.Report("pure", output);
        var round = server.RequestLog.Skip(before).ToList();
        Assert.Equal(220, (await b.LoadAsync()).Transactions.Count);
        Assert.Equal(1, joined.UploadedMirrors);
        Assert.True(round.Count(r => r.StartsWith("GET")) <= 3,
            string.Join(", ", round));
        Assert.Equal(1, round.Count(r => r.StartsWith("PUT")));
        AssertNoV1Access(server, before, v1Manifest, v1Bucket);

        meter.Start();
        var idle = await engine.SyncAsync();
        meter.Report("idle", output);
        Assert.Equal(0, idle.UploadedMirrors);
    }

    [Fact]
    public async Task Backoff_ConfirmedDevice_DeferredRoundsNeverExtend_ExpiryRereads()
    {
        // Spec 3b: a bad peer mirror sets a 30-minute retry
        // appointment; the 20-minute trigger cadence must not
        // keep pushing it out while the mirror goes unread.
        // No ETags at all and a same-length repair: the listing
        // signature cannot tell bad from fixed, so only the
        // expiry re-read can recover.
        var server = new FakeWebDavServer { OmitAllETags = true };
        var (a, storeA, b, storeB) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        await b.LoadAsync();
        await Engine(server, b).SyncAsync(); // B confirmed

        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(200));
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var good = server.ReadRaw(mirrorPath)!;
        server.Corrupt(mirrorPath, FlipContentHash(good));

        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var now = t0;
        var engineB = new AccountingSyncEngine(server, b, () => now);

        var first = await engineB.SyncAsync();
        Assert.True(first.SkippedRemoteRecords > 0);
        Assert.Equal(t0.AddMinutes(30), first.ScanBackoffUntil);
        Assert.Single((await b.LoadAsync()).Transactions);

        // +20m trigger: deferred by signature, mirror NOT
        // re-read, expiry unchanged (this used to extend to
        // +50m, then +70m, ... forever).
        now = t0.AddMinutes(20);
        var logFrom = server.RequestLog.Count;
        var deferred = await engineB.SyncAsync();
        Assert.True(deferred.SkippedRemoteRecords > 0);
        Assert.Equal(t0.AddMinutes(30), deferred.ScanBackoffUntil);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);
        Assert.Single((await b.LoadAsync()).Transactions);

        // Same-length repair before expiry is indistinguishable
        // by listing: still deferred, expiry still original.
        server.Corrupt(mirrorPath, good);
        now = t0.AddMinutes(25);
        logFrom = server.RequestLog.Count;
        var stillDeferred = await engineB.SyncAsync();
        Assert.Equal(t0.AddMinutes(30), stillDeferred.ScanBackoffUntil);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);
        Assert.Single((await b.LoadAsync()).Transactions);

        // Past expiry the mirror is re-read despite the
        // unchanged signature, and the repair merges.
        now = t0.AddMinutes(31);
        logFrom = server.RequestLog.Count;
        var recovered = await engineB.SyncAsync();
        Assert.Equal(0, recovered.SkippedRemoteRecords);
        Assert.Null(recovered.ScanBackoffUntil);
        Assert.Contains(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);
        Assert.Equal(2, (await b.LoadAsync()).Transactions.Count);
        Assert.Equal("", storeB.Kv[AccountingKvKeys.SyncV2ScanBackoffUntil]);
    }

    [Fact]
    public async Task Backoff_ExpiryRereadStillBad_SetsNewAppointment_ThenDefers()
    {
        var server = new FakeWebDavServer { OmitAllETags = true };
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        await b.LoadAsync();
        await Engine(server, b).SyncAsync();

        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(200));
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var good = server.ReadRaw(mirrorPath)!;
        server.Corrupt(mirrorPath, FlipContentHash(good));

        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var now = t0;
        var engineB = new AccountingSyncEngine(server, b, () => now);
        Assert.Equal(t0.AddMinutes(30),
            (await engineB.SyncAsync()).ScanBackoffUntil);

        now = t0.AddMinutes(20);
        Assert.Equal(t0.AddMinutes(30),
            (await engineB.SyncAsync()).ScanBackoffUntil);

        // Scheduled retry actually re-reads and still fails:
        // only now does a new appointment get set.
        now = t0.AddMinutes(31);
        var logFrom = server.RequestLog.Count;
        var retry = await engineB.SyncAsync();
        Assert.True(retry.SkippedRemoteRecords > 0);
        Assert.Equal(t0.AddMinutes(61), retry.ScanBackoffUntil);
        Assert.Contains(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);

        now = t0.AddMinutes(51);
        logFrom = server.RequestLog.Count;
        var deferred = await engineB.SyncAsync();
        Assert.Equal(t0.AddMinutes(61), deferred.ScanBackoffUntil);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);

        server.Corrupt(mirrorPath, good);
        now = t0.AddMinutes(62);
        var recovered = await engineB.SyncAsync();
        Assert.Equal(0, recovered.SkippedRemoteRecords);
        Assert.Equal(2, (await b.LoadAsync()).Transactions.Count);
    }

    [Fact]
    public async Task Backoff_UnconfirmedJoin_DeferredRoundsNeverExtend()
    {
        var server = new FakeWebDavServer { OmitAllETags = true };
        var (a, storeA, b, storeB) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var good = server.ReadRaw(mirrorPath)!;
        server.Corrupt(mirrorPath, FlipContentHash(good));

        await b.LoadAsync();
        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var now = t0;
        var engineB = new AccountingSyncEngine(server, b, () => now);

        var first = await engineB.SyncAsync();
        Assert.True(first.SkippedRemoteRecords > 0);
        Assert.Equal(t0.AddMinutes(30), first.ScanBackoffUntil);
        Assert.Empty((await b.LoadAsync()).Transactions);
        // Joining device does not publish/confirm over a bad mirror.
        Assert.False(server.Exists(AccountingSyncLayout.MirrorPath(
            storeB.Kv[AccountingKvKeys.DeviceId])));

        now = t0.AddMinutes(20);
        var logFrom = server.RequestLog.Count;
        var deferred = await engineB.SyncAsync();
        Assert.Equal(t0.AddMinutes(30), deferred.ScanBackoffUntil);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);

        server.Corrupt(mirrorPath, good); // same-length repair
        now = t0.AddMinutes(31);
        var joined = await engineB.SyncAsync();
        Assert.Equal(0, joined.SkippedRemoteRecords);
        Assert.Single((await b.LoadAsync()).Transactions);
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(
            storeB.Kv[AccountingKvKeys.DeviceId])));
    }

    [Fact]
    public async Task Backoff_UndecryptableRecord_DefersThatMirrorOnly()
    {
        // Merge-level skip: mirror parses and hashes fine, one
        // record will not decrypt. That mirror's signature is
        // deferred; expiry re-reads it.
        var server = new FakeWebDavServer { OmitAllETags = true };
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        await b.LoadAsync();
        await Engine(server, b).SyncAsync();

        var deviceA = storeA.Kv[AccountingKvKeys.DeviceId];
        var mirrorPath = AccountingSyncLayout.MirrorPath(deviceA);
        var good = server.ReadRaw(mirrorPath)!;
        var badRecord = new AccountingEnvelopeDto
        {
            Id = Guid.NewGuid(),
            Kind = AccountingRecordKind.Transaction,
            VersionId = Guid.NewGuid().ToString("N"),
            Ancestors = [],
            LogicalClock = 99,
            DeviceId = deviceA,
            Deleted = false,
            UpdatedAt = DateTimeOffset.UtcNow,
            Cipher = Convert.ToBase64String(new byte[64]),
        };
        var badMirror = new AccountingMirrorDto
        {
            DeviceId = deviceA,
            Fingerprint = a.Fingerprint(),
            Generation = 99,
            RecordCount = 1,
            Records = [badRecord],
        };
        badMirror.ContentHash = Convert.ToHexString(SHA256.HashData(
            JsonSerializer.SerializeToUtf8Bytes(
                badMirror.Records,
                AccountingJsonContext.Default.ListAccountingEnvelopeDto)));
        var badBytes = JsonSerializer.SerializeToUtf8Bytes(
            badMirror, AccountingJsonContext.Default.AccountingMirrorDto);
        server.Corrupt(mirrorPath, badBytes);

        var t0 = new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
        var now = t0;
        var engineB = new AccountingSyncEngine(server, b, () => now);
        var first = await engineB.SyncAsync();
        Assert.True(first.SkippedRemoteRecords > 0);
        Assert.Equal(t0.AddMinutes(30), first.ScanBackoffUntil);

        now = t0.AddMinutes(20);
        var logFrom = server.RequestLog.Count;
        var deferred = await engineB.SyncAsync();
        Assert.Equal(t0.AddMinutes(30), deferred.ScanBackoffUntil);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r == "GET " + mirrorPath);

        // Restore the good mirror; expiry re-read merges clean.
        server.Corrupt(mirrorPath, good);
        now = t0.AddMinutes(31);
        var recovered = await engineB.SyncAsync();
        Assert.Equal(0, recovered.SkippedRemoteRecords);
        Assert.Single((await b.LoadAsync()).Transactions);
    }

    [Theory]
    [InlineData(2)] // known-old dual-read era manifest
    [InlineData(1)]
    [InlineData(99)] // newer than this build
    public async Task ManifestSchemaNotCurrent_ExplicitDiagnostic(int schema)
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await Engine(server, a).SyncAsync();
        var manifest = JsonSerializer.Deserialize(
            server.ReadRaw(AccountingSyncLayout.V2ManifestPath)!,
            AccountingJsonContext.Default.AccountingManifestDto)!;
        manifest.SchemaVersion = schema;
        server.Corrupt(AccountingSyncLayout.V2ManifestPath,
            JsonSerializer.SerializeToUtf8Bytes(manifest,
                AccountingJsonContext.Default.AccountingManifestDto));
        await b.LoadAsync();
        var logFrom = server.RequestLog.Count;
        var ex = await Assert.ThrowsAsync<AccountingSyncSchemaException>(
            () => Engine(server, b).SyncAsync());
        Assert.Equal(schema, ex.RemoteSchemaVersion);
        // Gate first: manifest GET only, no listing, no writes.
        Assert.Equal(
            ["GET " + AccountingSyncLayout.V2ManifestPath],
            server.RequestLog.Skip(logFrom));
    }

    [Fact]
    public async Task ManifestUnknownFormat_ExplicitDiagnostic()
    {
        var server = new FakeWebDavServer();
        var (a, _, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await Engine(server, a).SyncAsync();
        server.Corrupt(AccountingSyncLayout.V2ManifestPath, Encoding.UTF8.GetBytes(
            "{\"format\":\"shiguang-accounting-sync/v1\",\"schemaVersion\":1,"
            + "\"deviceId\":\"x\",\"fingerprint\":\"y\"}"));
        await b.LoadAsync();
        var logFrom = server.RequestLog.Count;
        await Assert.ThrowsAsync<AccountingSyncManifestException>(
            () => Engine(server, b).SyncAsync());
        Assert.Equal(
            ["GET " + AccountingSyncLayout.V2ManifestPath],
            server.RequestLog.Skip(logFrom));
    }

    [Fact]
    public async Task MirrorsWithoutManifest_DiagnosedNotRecreated()
    {
        var server = new FakeWebDavServer();
        var (a, storeA, b, _) = await TwoDevicesAsync();
        await a.LoadAsync();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        await Engine(server, a).SyncAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(
            storeA.Kv[AccountingKvKeys.DeviceId]);
        var mirrorBefore = server.ReadRaw(mirrorPath);
        await server.DeleteAsync(AccountingSyncLayout.V2ManifestPath);
        SeedV1Residue(server);
        var v1Manifest = server.ReadRaw(V1ManifestPath);
        var v1Bucket = server.ReadRaw(V1BucketPath);

        await b.LoadAsync();
        var logFrom = server.RequestLog.Count;
        await Assert.ThrowsAsync<AccountingSyncManifestException>(
            () => Engine(server, b).SyncAsync());
        Assert.False(server.Exists(AccountingSyncLayout.V2ManifestPath));
        Assert.Equal(mirrorBefore, server.ReadRaw(mirrorPath));
        Assert.Empty((await b.LoadAsync()).Transactions);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r.StartsWith("PUT") || r.StartsWith("MKCOL"));
        AssertNoV1Access(server, logFrom, v1Manifest, v1Bucket);
    }
}
