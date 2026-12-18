using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// 记账 MVP: envelope encryption, seeding, analytics口径, recycle
/// bin, merge properties and two-device bucket sync.
/// </summary>
public sealed class AccountingTests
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

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private static async Task<(DiaryEncryptionSession Session, MemoryMetaStore Meta)> NewSessionAsync()
    {
        var meta = new MemoryMetaStore();
        var session = new DiaryEncryptionSession(meta);
        await session.SetupAsync(Password, FastParameters());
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

    private static AccountingPayloadDto Tx(
        AccountingTxType type, long minor, string date = "2026-12-17",
        Guid? category = null, Guid? account = null, Guid? toAccount = null,
        string note = "", string merchant = "") => new()
    {
        LedgerId = AccountingService.DefaultLedgerId,
        TxType = type,
        AmountMinor = minor,
        OccurredOn = date,
        CategoryId = category ?? AccountingService.SeedCategoryId("food"),
        AccountId = account ?? AccountingService.DefaultAccountId,
        ToAccountId = toAccount,
        Note = note,
        Merchant = merchant,
    };

    [Fact]
    public void Crypto_RoundTrips_AndBindsRecordId()
    {
        var diaryKey = RandomNumberGenerator.GetBytes(32);
        var id = Guid.NewGuid();
        var cipher = AccountingCrypto.Encrypt(diaryKey, id, Encoding.UTF8.GetBytes("{\"amount\":1234}"));
        Assert.Equal(
            "{\"amount\":1234}",
            Encoding.UTF8.GetString(AccountingCrypto.Decrypt(diaryKey, id, cipher)));
        Assert.ThrowsAny<CryptographicException>(() =>
            AccountingCrypto.Decrypt(diaryKey, Guid.NewGuid(), cipher));
        Assert.ThrowsAny<CryptographicException>(() =>
            AccountingCrypto.Decrypt(RandomNumberGenerator.GetBytes(32), id, cipher));
        // HKDF domain separation from the diary content key.
        Assert.NotEqual(
            DiaryCrypto.DeriveContentKey(diaryKey),
            AccountingCrypto.DeriveKey(diaryKey));
        Assert.Equal("shiguang-accounting-v1", AccountingCrypto.HkdfInfo);
    }

    [Fact]
    public void DeterministicId_IsStableUuidV5()
    {
        var a = AccountingDeterministicId.For("category:food");
        Assert.Equal(a, AccountingDeterministicId.For("category:food"));
        Assert.NotEqual(a, AccountingDeterministicId.For("category:transport"));
        Assert.Equal('5', a.ToString()[14]);
    }

    [Theory]
    [InlineData("12.5", 1250)]
    [InlineData("12.5+3", 1550)]
    [InlineData("20-0.5", 1950)]
    [InlineData("10000", 1000000)]
    [InlineData("1.005", 101)]
    [InlineData("7+", 700)]
    public void AmountExpression_EvaluatesExactly(string expression, long expected) =>
        Assert.Equal(expected, AccountingAmount.EvaluateExpression(expression));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.2.3")]
    public void AmountExpression_RejectsInvalid(string expression) =>
        Assert.Null(AccountingAmount.EvaluateExpression(expression));

    [Fact]
    public async Task Seed_CreatesLedgerAccountAnd8Plus4Categories_Idempotently()
    {
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);

        var snapshot = await service.LoadAsync();
        Assert.Single(snapshot.Ledgers);
        Assert.Single(snapshot.Accounts);
        Assert.Equal(8, snapshot.Categories.Count(c => c.Payload.CategoryKind == AccountingCategoryKind.Expense));
        Assert.Equal(4, snapshot.Categories.Count(c => c.Payload.CategoryKind == AccountingCategoryKind.Income));
        Assert.Contains(snapshot.Categories, c => c.Id == AccountingService.SeedCategoryId("food"));

        var again = await service.LoadAsync();
        Assert.Equal(snapshot.Records.Count, again.Records.Count);

        // A deleted seed stays deleted (tombstone blocks reseeding).
        await service.DeleteAsync(AccountingService.SeedCategoryId("food"));
        var afterDelete = await service.LoadAsync();
        Assert.DoesNotContain(afterDelete.Categories, c => c.Payload.SemanticCode == "food");
    }

    [Fact]
    public async Task Analytics_TransferExcluded_RefundNets_BalanceAndBudget()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        var analytics = new AccountingAnalyticsService();
        await service.LoadAsync();

        var bank = await service.SaveAsync(AccountingRecordKind.Account, null, new AccountingPayloadDto
        {
            Name = "银行卡",
            LedgerId = AccountingService.DefaultLedgerId,
            InitialBalanceMinor = 100_000,
        });

        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 3_000, note: "午饭"));
        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, -500, note: "退款"));
        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Income, 500_000,
                category: AccountingService.SeedCategoryId("salary"),
                account: bank.Id));
        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Transfer, 20_000,
                account: bank.Id, toAccount: AccountingService.DefaultAccountId));
        await service.SetBudgetAsync(AccountingService.DefaultLedgerId, "2026-12", 10_000);

        var snapshot = await service.LoadAsync();
        var month = analytics.MonthSummary(snapshot, "2026-12");
        Assert.Equal(2_500, month.ExpenseMinor);
        Assert.Equal(500_000, month.IncomeMinor);
        Assert.Equal(4, month.TransactionCount);

        var ranking = analytics.CategoryRanking(snapshot, "2026-12");
        Assert.Single(ranking);
        Assert.Equal(2_500, ranking[0].ExpenseMinor);

        // Cash: 0 - 2500 (net expense) + 20000 transfer in.
        Assert.Equal(17_500, analytics.AccountBalance(snapshot, AccountingService.DefaultAccountId));
        // Bank: 100000 + 500000 - 20000.
        Assert.Equal(580_000, analytics.AccountBalance(snapshot, bank.Id));

        var budget = analytics.BudgetProgress(snapshot, "2026-12");
        Assert.NotNull(budget);
        Assert.Equal(7_500, budget!.RemainingMinor);
        Assert.False(budget.IsOver);

        Assert.Equal(6, analytics.Trend(snapshot, "2026-12", 6).Count);
        Assert.Equal(12, analytics.Year(snapshot, 2026).Count);
        var day = analytics.DaySummary(snapshot, "2026-12-17");
        Assert.Equal(2_500, day.ExpenseMinor);
        Assert.Equal(500_000, day.IncomeMinor);
    }

    [Fact]
    public async Task Recycle_ExcludedFromStats_Restores_AndPurgesAfter30Days()
    {
        var (session, _) = await NewSessionAsync();
        var now = new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
        var service = new AccountingService(
            new MemoryAccountingStore(), session, () => now);
        var analytics = new AccountingAnalyticsService();
        await service.LoadAsync();
        var tx = await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_200));

        await service.RecycleTransactionAsync(tx.Id);
        var recycled = await service.LoadAsync();
        Assert.Equal(0, analytics.MonthSummary(recycled, "2026-12").ExpenseMinor);
        Assert.Single(recycled.RecycledTransactions);

        await service.RestoreTransactionAsync(tx.Id);
        Assert.Equal(1_200,
            analytics.MonthSummary(await service.LoadAsync(), "2026-12").ExpenseMinor);

        await service.RecycleTransactionAsync(tx.Id);
        now = now.AddDays(31);
        var purged = await service.LoadAsync();
        Assert.Empty(purged.RecycledTransactions);
        Assert.Contains(purged.Records, r => r.Id == tx.Id && r.Envelope.Deleted);
    }

    [Fact]
    public async Task Locked_LoadThrows_AndViewModelShowsZeroAmounts()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await service.LoadAsync();
        await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 9_900));

        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync();
        Assert.Contains("99.00", viewModel.MonthExpenseText);

        session.Lock();
        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(() => service.LoadAsync());
        await viewModel.PrepareAsync();
        Assert.True(viewModel.IsLocked);
        Assert.Equal(string.Empty, viewModel.MonthExpenseText);
        Assert.Empty(viewModel.Groups);
        Assert.Equal(
            FuX.Core.Aot.Localization.LocalizationService.Instance
                .GetString("Accounting.ProfileSubtitleLocked"),
            await viewModel.ProfileSubtitleAsync());
        Assert.Null(await viewModel.DayCardTextAsync(new DateOnly(2026, 12, 17)));
    }

    [Fact]
    public async Task Envelope_ContainsNoPlaintextAmountOrNote()
    {
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        var tx = await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 123_456, note: "secret-note", merchant: "secret-shop"));
        var envelope = store.Rows[tx.Id];
        Assert.DoesNotContain("secret", envelope.Cipher);
        Assert.DoesNotContain("123456", envelope.Cipher);
        Assert.DoesNotContain("2026-12-17", envelope.Cipher);
    }

    [Fact]
    public async Task SqliteStore_SchemaV18_RoundTrips()
    {
        var directory = Path.Combine(Path.GetTempPath(), "shiguang-acct-" + Guid.NewGuid().ToString("N"));
        var databasePath = Path.Combine(directory, "test.db");
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(
            new SqliteAccountingStore(new StorageOptions(databasePath)), session);
        await service.LoadAsync();
        await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 4_200));
        var snapshot = await service.LoadAsync();
        Assert.Single(snapshot.Transactions);

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(18L, (long)(await command.ExecuteScalarAsync())!);
        command.CommandText =
            "SELECT name FROM pragma_table_info('AccountingRecords');";
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        Assert.Contains("Cipher", columns);
        Assert.DoesNotContain("AmountMinor", columns);
        Assert.DoesNotContain("OccurredOn", columns);
    }

    private static AccountingEnvelopeDto Version(
        Guid id, string version, long clock, string device,
        bool deleted = false, params string[] ancestors) => new()
    {
        Id = id,
        Kind = AccountingRecordKind.Transaction,
        VersionId = version,
        Ancestors = ancestors.ToList(),
        LogicalClock = clock,
        DeviceId = device,
        Deleted = deleted,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Cipher = "x",
    };

    [Fact]
    public void Merge_FastForwardHasNoConflict_ConcurrentLoserInboxed()
    {
        var id = Guid.NewGuid();
        var v1 = Version(id, "v1", 1, "a");
        var v2 = Version(id, "v2", 2, "a", ancestors: ["v1"]);
        var sequential = AccountingSyncMerge.Merge([v1, v2]);
        Assert.Equal("v2", sequential.Winners[id].VersionId);
        Assert.Empty(sequential.Losers);

        var concurrent = Version(id, "v2b", 2, "b", ancestors: ["v1"]);
        var merged = AccountingSyncMerge.Merge([v1, v2, concurrent]);
        Assert.Single(merged.Losers);
        // Commutative + idempotent.
        var reversed = AccountingSyncMerge.Merge([concurrent, v2, v1, v2, concurrent]);
        Assert.Equal(merged.Winners[id].VersionId, reversed.Winners[id].VersionId);
        Assert.Equal(merged.Losers[0].Loser.VersionId, reversed.Losers[0].Loser.VersionId);
    }

    [Fact]
    public void Merge_DeleteVsEditKeepsEdit_BothDeletedAgrees()
    {
        var id = Guid.NewGuid();
        var edit = Version(id, "edit", 5, "a", ancestors: ["v1"]);
        var delete = Version(id, "del", 9, "b", deleted: true, ancestors: ["v1"]);
        var merged = AccountingSyncMerge.Merge([edit, delete]);
        Assert.Equal("edit", merged.Winners[id].VersionId);
        Assert.Single(merged.Losers);
        Assert.True(merged.Losers[0].Loser.Deleted);

        var bothDeleted = AccountingSyncMerge.Merge(
            [delete, Version(id, "del2", 10, "a", deleted: true, ancestors: ["v1"])]);
        Assert.Empty(bothDeleted.Losers);
    }

    [Fact]
    public void Merge_PropertyRandomVersions_ConvergesRegardlessOfOrder()
    {
        var random = new Random(20261217);
        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToList();
        var versions = new List<AccountingEnvelopeDto>();
        foreach (var id in ids)
        {
            var ancestors = new List<string>();
            for (var i = 0; i < 6; i++)
            {
                var version = Guid.NewGuid().ToString("N");
                versions.Add(Version(
                    id, version, i, random.Next(2) == 0 ? "a" : "b",
                    deleted: random.Next(5) == 0,
                    ancestors: random.Next(2) == 0 ? ancestors.ToArray() : []));
                ancestors.Add(version);
            }
        }

        var first = AccountingSyncMerge.Merge(versions);
        var shuffled = versions.OrderBy(_ => random.Next()).Concat(versions).ToList();
        var second = AccountingSyncMerge.Merge(shuffled);
        foreach (var id in ids)
        {
            Assert.Equal(first.Winners[id].VersionId, second.Winners[id].VersionId);
        }

        Assert.Equal(
            first.Losers.Select(l => l.Loser.VersionId).OrderBy(v => v),
            second.Losers.Select(l => l.Loser.VersionId).OrderBy(v => v));
    }

    [Fact]
    public async Task Sync_TwoDevices_BucketsConflictInboxAndResolution()
    {
        var server = new FakeWebDavServer();
        var (sessionA, meta) = await NewSessionAsync();
        var sessionB = await JoinSessionAsync(meta);
        var serviceA = new AccountingService(new MemoryAccountingStore(), sessionA);
        var serviceB = new AccountingService(new MemoryAccountingStore(), sessionB);
        var engineA = new AccountingSyncEngine(server, serviceA);
        var engineB = new AccountingSyncEngine(server, serviceB);
        var analytics = new AccountingAnalyticsService();

        await serviceA.LoadAsync();
        var tx = await serviceA.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 1_000, note: "orig"));
        var firstSync = await engineA.SyncAsync();
        Assert.True(firstSync.UploadedBuckets > 0);
        Assert.Contains(server.RequestLog,
            entry => entry.Contains("shiguang-sync/accounting/v1"));

        await engineB.SyncAsync();
        var snapshotB = await serviceB.LoadAsync();
        Assert.Equal(1_000, analytics.MonthSummary(snapshotB, "2026-12").ExpenseMinor);

        // Incremental: nothing changed, nothing uploads.
        var idle = await engineA.SyncAsync();
        Assert.Equal(0, idle.UploadedBuckets);

        // Concurrent edits of the same row on both devices.
        var payloadA = Tx(AccountingTxType.Expense, 2_000, note: "from-a");
        var payloadB = Tx(AccountingTxType.Expense, 3_000, note: "from-b");
        await serviceA.SaveAsync(AccountingRecordKind.Transaction, tx.Id, payloadA);
        await serviceB.SaveAsync(AccountingRecordKind.Transaction, tx.Id, payloadB);
        await engineA.SyncAsync();
        var conflictSync = await engineB.SyncAsync();
        Assert.Equal(1, conflictSync.UnresolvedConflicts);
        await engineA.SyncAsync();

        var snapshotA = await serviceA.LoadAsync();
        snapshotB = await serviceB.LoadAsync();
        Assert.Single(snapshotA.UnresolvedConflicts);
        Assert.Single(snapshotB.UnresolvedConflicts);
        // Exactly one version counts — never both, never neither.
        var countedA = analytics.MonthSummary(snapshotA, "2026-12").ExpenseMinor;
        var countedB = analytics.MonthSummary(snapshotB, "2026-12").ExpenseMinor;
        Assert.Equal(countedA, countedB);
        Assert.Contains(countedA, new long[] { 2_000, 3_000 });

        // Resolve keep-loser on B; it propagates and auto-clears on A.
        var conflict = snapshotB.UnresolvedConflicts[0];
        await serviceB.ResolveConflictAsync(conflict.Id, keepLoser: true);
        await engineB.SyncAsync();
        await engineA.SyncAsync();
        snapshotA = await serviceA.LoadAsync();
        snapshotB = await serviceB.LoadAsync();
        Assert.Empty(snapshotA.UnresolvedConflicts);
        Assert.Empty(snapshotB.UnresolvedConflicts);
        var finalA = analytics.MonthSummary(snapshotA, "2026-12").ExpenseMinor;
        Assert.Equal(finalA, analytics.MonthSummary(snapshotB, "2026-12").ExpenseMinor);
        Assert.Equal(countedA == 2_000 ? 3_000 : 2_000, finalA);
    }

    [Fact]
    public async Task Sync_SchemaGate_StopsAccountingLineOnly()
    {
        var server = new FakeWebDavServer();
        server.SeedCollection("shiguang-sync");
        server.SeedCollection("shiguang-sync/accounting");
        server.SeedCollection("shiguang-sync/accounting/v1");
        await server.PutAsync(
            AccountingSyncLayout.ManifestPath,
            Encoding.UTF8.GetBytes(
                "{\"format\":\"shiguang-accounting-sync/v1\",\"schemaVersion\":99,\"deviceId\":\"future\"}"),
            WebDavWriteCondition.None);

        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        var engine = new AccountingSyncEngine(server, service);
        var ex = await Assert.ThrowsAsync<AccountingSyncSchemaException>(
            () => engine.SyncAsync());
        Assert.Equal(99, ex.RemoteSchemaVersion);
    }

    [Fact]
    public async Task CsvExport_EscapesAndSearchFinds()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await service.LoadAsync();
        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 1_234, note: "a,\"b\"", merchant: "shop"));
        var snapshot = await service.LoadAsync();

        var csv = AccountingService.ExportCsv(snapshot, record => record.Payload.SemanticCode);
        Assert.Contains("2026-12-17,expense,food,cash,,12.34,CNY,shop,\"a,\"\"b\"\"\"", csv);

        var found = AccountingService.Search(snapshot, "shop", r => r.Payload.SemanticCode);
        Assert.Single(found);
        Assert.Empty(AccountingService.Search(snapshot, "nope", r => r.Payload.SemanticCode));
    }
}
