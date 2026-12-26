using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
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
/// 记账 MVP: envelope encryption, seeding, analytics口径, recycle
/// bin, merge properties and two-device bucket sync.
/// </summary>
public sealed class AccountingTests
{
    private const string Password = "correct horse battery staple";

    private sealed class FakeMarkdownRenderer : IMarkdownRenderService
    {
        public string RenderPreview(string markdown) => markdown;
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

        /// <summary>Test hook: return true to fail/delay an upsert (ack + gate tests).</summary>
        public Func<AccountingEnvelopeDto, Task<bool>>? UpsertHook { get; set; }

        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>(
                Rows.Values.Select(r => r.Clone()).ToList());

        public async Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken cancellationToken = default)
        {
            if (UpsertHook is not null && await UpsertHook(envelope))
            {
                throw new InvalidOperationException("Injected upsert failure.");
            }

            Rows[envelope.Id] = envelope.Clone();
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

    private static AccountingEnvelopeDto Header(Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Kind = AccountingRecordKind.Transaction,
        VersionId = "v1",
        ParentVersionId = "v0",
        Ancestors = ["v0"],
        LogicalClock = 7,
        DeviceId = "device-a",
        Deleted = false,
        UpdatedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void Crypto_RoundTrips_AndBindsWholeEnvelopeHeader()
    {
        var diaryKey = RandomNumberGenerator.GetBytes(32);
        var envelope = Header();
        envelope.Cipher = AccountingCrypto.Encrypt(
            diaryKey, envelope, Encoding.UTF8.GetBytes("{\"amount\":1234}"));
        Assert.Equal(
            "{\"amount\":1234}",
            Encoding.UTF8.GetString(AccountingCrypto.Decrypt(diaryKey, envelope)));
        Assert.ThrowsAny<CryptographicException>(() =>
            AccountingCrypto.Decrypt(RandomNumberGenerator.GetBytes(32), envelope));

        // Every header field is authenticated: flipping any one
        // (tombstone resurrection, fake ancestry, clock/device
        // spoofing, transplant) breaks decryption.
        foreach (var mutate in new Action<AccountingEnvelopeDto>[]
        {
            e => e.Id = Guid.NewGuid(),
            e => e.Kind = AccountingRecordKind.Account,
            e => e.Deleted = true,
            e => e.VersionId = "v2",
            e => e.ParentVersionId = "other",
            e => e.Ancestors = ["v0", "forged"],
            e => e.LogicalClock = 99,
            e => e.DeviceId = "device-b",
        })
        {
            var tampered = envelope.Clone();
            mutate(tampered);
            Assert.ThrowsAny<CryptographicException>(() =>
                AccountingCrypto.Decrypt(diaryKey, tampered));
        }

        // UpdatedAt is excluded (seed AAD must agree across devices).
        var retimed = envelope.Clone();
        retimed.UpdatedAt = DateTimeOffset.Now;
        Assert.Equal(
            "{\"amount\":1234}",
            Encoding.UTF8.GetString(AccountingCrypto.Decrypt(diaryKey, retimed)));

        // HKDF domain separation from the diary content key, and
        // the fingerprint lives in its own sub-domain.
        Assert.NotEqual(
            DiaryCrypto.DeriveContentKey(diaryKey),
            AccountingCrypto.DeriveKey(diaryKey));
        Assert.Equal("shiguang-accounting-v1", AccountingCrypto.HkdfInfo);
        Assert.Equal(
            "shiguang-accounting-v1/fingerprint",
            AccountingCrypto.FingerprintHkdfInfo);
        Assert.Equal(
            AccountingCrypto.Fingerprint(diaryKey),
            AccountingCrypto.Fingerprint(diaryKey));
        Assert.NotEqual(
            AccountingCrypto.Fingerprint(diaryKey),
            AccountingCrypto.Fingerprint(RandomNumberGenerator.GetBytes(32)));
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
    [InlineData("¥")]
    [InlineData("12a")]
    public void AmountExpression_RejectsInvalid(string expression) =>
        Assert.Null(AccountingAmount.EvaluateExpression(expression));

    [Theory]
    // Phone-IME tolerance: full-width digits/punctuation, the
    // yen sign, spaces and grouping commas all parse the same.
    [InlineData("156275", 15627500)]
    [InlineData("156275.50", 15627550)]
    [InlineData("156,275", 15627500)]
    [InlineData("156，275", 15627500)]
    [InlineData("１５６２７５", 15627500)]
    [InlineData("１５６２７５．５０", 15627550)]
    [InlineData("¥156,275", 15627500)]
    [InlineData("￥156275", 15627500)]
    [InlineData(" 156 275 ", 15627500)]
    [InlineData("　156275　", 15627500)]
    [InlineData("１２．５＋３", 1550)]
    public void AmountExpression_ToleratesImeForms(string expression, long expected) =>
        Assert.Equal(expected, AccountingAmount.EvaluateExpression(expression));

    [Fact]
    public void AmountFormat_GroupSeparatorIsCommaInAnyCulture()
    {
        // Regression: on a device locale whose group separator is
        // '.', total assets rendered ¥191.123 for ¥191,123.
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture =
                System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("191,123.00", AccountingAmount.Format(19_112_300));
            Assert.Equal("156,275.50", AccountingAmount.Format(15_627_550));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }


    [Fact]
    public async Task AiAccountingAdd_PostsDirectly_WithReceiptFields()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        var tools = new Shiguang.Core.Ai.BuiltinAccountingTools(service);

        var (receipt, error) = await tools.AddAsync(
            "{\"amount\":35.5,\"type\":\"expense\",\"category\":\"餐饮\",\"note\":\"午饭\"}");
        Assert.Null(error);
        Assert.NotNull(receipt);
        Assert.False(receipt!.IsIncome);
        Assert.Equal(3550, receipt.AmountMinor);
        Assert.Equal("餐饮", receipt.CategoryName);
        Assert.Equal("现金", receipt.AccountName);

        // Direct post: already a live transaction, no confirm step.
        var snapshot = await service.LoadAsync();
        var tx = Assert.Single(snapshot.Transactions);
        Assert.Equal(receipt.TransactionId, tx.Id);
        Assert.Equal(3550, tx.Payload.AmountMinor);
        Assert.Equal("午饭", tx.Payload.Note);
        Assert.Equal(
            AccountingService.SeedCategoryId("food"), tx.Payload.CategoryId);

        // Income + unknown category falls back to 其他收入, receipt
        // shows the actual category used.
        var (income, incomeError) = await tools.AddAsync(
            "{\"amount\":10000,\"type\":\"income\",\"category\":\"不存在的分类\"}");
        Assert.Null(incomeError);
        Assert.Equal("其他收入", income!.CategoryName);
        Assert.Equal(2, (await service.LoadAsync()).Transactions.Count);

        // Invalid amount/type post nothing.
        var (bad, badError) = await tools.AddAsync(
            "{\"amount\":0,\"type\":\"expense\",\"category\":\"餐饮\"}");
        Assert.Null(bad);
        Assert.NotNull(badError);
        Assert.Equal(2, (await service.LoadAsync()).Transactions.Count);
    }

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

        var lunch = await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 3_000, note: "午饭"));
        await service.CreateRefundAsync(lunch.Id, 500, occurredOn: "2026-12-17", note: "退款");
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
        Assert.Equal(23L, (long)(await command.ExecuteScalarAsync())!);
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
        Assert.True(firstSync.UploadedMirrors > 0);
        Assert.Contains(server.RequestLog,
            entry => entry.Contains("shiguang-sync/accounting/v2"));

        await engineB.SyncAsync();
        var snapshotB = await serviceB.LoadAsync();
        Assert.Equal(1_000, analytics.MonthSummary(snapshotB, "2026-12").ExpenseMinor);

        // Incremental: nothing changed, nothing uploads.
        var idle = await engineA.SyncAsync();
        Assert.Equal(0, idle.UploadedMirrors);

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
    public async Task Sync_DeviceDirectoriesHiddenAsFiles_StillConverges()
    {
        // Regression 2026-12-19: on 坚果云 the device directories
        // listed as non-collections, so each device filtered the
        // other out and reported a successful 0 up / 0 down
        // round while the ledgers never met (PC ¥18, phone ¥10).
        var server = new FakeWebDavServer { HideCollectionFlag = true, OmitGetETag = true };
        var (sessionA, meta) = await NewSessionAsync();
        var sessionB = await JoinSessionAsync(meta);
        var serviceA = new AccountingService(new MemoryAccountingStore(), sessionA);
        var serviceB = new AccountingService(new MemoryAccountingStore(), sessionB);
        var engineA = new AccountingSyncEngine(server, serviceA);
        var engineB = new AccountingSyncEngine(server, serviceB);
        var analytics = new AccountingAnalyticsService();

        await serviceA.LoadAsync();
        await serviceA.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 1_800, note: "pc"));
        await serviceB.LoadAsync();
        await serviceB.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 1_000, note: "phone"));

        var upA = await engineA.SyncAsync();
        Assert.True(upA.UploadedMirrors > 0);
        var downB = await engineB.SyncAsync();
        Assert.True(downB.DownloadedMirrors > 0);
        var downA = await engineA.SyncAsync();
        Assert.True(downA.DownloadedMirrors > 0);

        var snapshotA = await serviceA.LoadAsync();
        var snapshotB = await serviceB.LoadAsync();
        Assert.Equal(2_800, analytics.MonthSummary(snapshotA, "2026-12").ExpenseMinor);
        Assert.Equal(2_800, analytics.MonthSummary(snapshotB, "2026-12").ExpenseMinor);
    }

    [Fact]
    public async Task Sync_SchemaGate_StopsAccountingLineOnly()
    {
        var server = new FakeWebDavServer();
        server.SeedCollection("shiguang-sync");
        server.SeedCollection("shiguang-sync/accounting");
        server.SeedCollection("shiguang-sync/accounting/v2");
        await server.PutAsync(
            AccountingSyncLayout.V2ManifestPath,
            Encoding.UTF8.GetBytes(
                "{\"format\":\"shiguang-accounting-sync/v2\",\"schemaVersion\":99,\"deviceId\":\"future\"}"),
            WebDavWriteCondition.None);

        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        var engine = new AccountingSyncEngine(server, service);
        var logFrom = server.RequestLog.Count;
        var ex = await Assert.ThrowsAsync<AccountingSyncSchemaException>(
            () => engine.SyncAsync());
        Assert.Equal(99, ex.RemoteSchemaVersion);
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r.Contains("/accounting/v1/"));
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

    // ---- PR #57 review must-fix / should-fix coverage -------------

    [Fact]
    public async Task Load_SkipsUndecryptableRows_CountsAndKeepsLedger()
    {
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        var good = await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        var tampered = await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 2_000));

        // Header tamper (tombstone flip) breaks the AAD; a foreign
        // book's envelope cannot decrypt at all. Neither may brick
        // the ledger.
        store.Rows[tampered.Id].Deleted = true;
        var (foreignSession, _) = await NewSessionAsync();
        var foreignStore = new MemoryAccountingStore();
        var foreign = new AccountingService(foreignStore, foreignSession);
        await foreign.LoadAsync();
        var foreignTx = await foreign.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 3_000));
        store.Rows[foreignTx.Id] = foreignStore.Rows[foreignTx.Id];

        var snapshot = await service.LoadAsync();
        Assert.Equal(2, snapshot.UndecryptableCount);
        Assert.Single(snapshot.Transactions);
        Assert.Equal(good.Id, snapshot.Transactions[0].Id);
        Assert.Single(snapshot.Accounts);
        Assert.Equal(12, snapshot.Categories.Count);
    }

    [Theory]
    [InlineData("123456789012345678901234567890123")] // > 32 chars
    [InlineData("999999999999999999999999")]
    [InlineData("1000000000")] // above the amount cap
    [InlineData("999999999+999999999")]
    [InlineData("79228162514264337593543950335+1")]
    public void AmountExpression_BoundsReturnNull(string expression) =>
        Assert.Null(AccountingAmount.EvaluateExpression(expression));

    [Fact]
    public void AmountExpression_AtCapAndFormatExtremes()
    {
        Assert.Equal(
            AccountingAmount.MaxAmountMinor,
            AccountingAmount.EvaluateExpression("999999999.99"));
        Assert.Equal("-92,233,720,368,547,758.08", AccountingAmount.Format(long.MinValue));
        Assert.StartsWith("-", AccountingAmount.FormatPlain(long.MinValue));
    }

    [Fact]
    public async Task Refund_RulesEnforced()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await service.LoadAsync();
        var original = await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 3_000));

        // Negative expense without a refund link, negative income.
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, -100)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Income, -100)));

        // Partial refunds accumulate against the cap.
        await service.CreateRefundAsync(original.Id, 2_000, occurredOn: "2026-12-17");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreateRefundAsync(original.Id, 1_001, occurredOn: "2026-12-17"));
        await service.CreateRefundAsync(original.Id, 1_000, occurredOn: "2026-12-17");

        // Shrinking the original below the refunded total, and
        // recycling an original that has refunds, are both refused.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(
            AccountingRecordKind.Transaction, original.Id,
            Tx(AccountingTxType.Expense, 2_999)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecycleTransactionAsync(original.Id));

        var snapshot = await service.LoadAsync();
        Assert.Equal(
            0,
            new AccountingAnalyticsService().MonthSummary(snapshot, "2026-12").ExpenseMinor);
    }

    [Fact]
    public async Task Delete_ReferenceGuards()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await service.LoadAsync();

        // Last account.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteAsync(AccountingService.DefaultAccountId));

        var bank = await service.SaveAsync(AccountingRecordKind.Account, null,
            new AccountingPayloadDto
            {
                Name = "银行卡",
                LedgerId = AccountingService.DefaultLedgerId,
            });
        await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 500));

        // Referenced account + category.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteAsync(AccountingService.DefaultAccountId));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteAsync(AccountingService.SeedCategoryId("food")));

        // Unreferenced account/category delete fine.
        await service.DeleteAsync(bank.Id);
        await service.DeleteAsync(AccountingService.SeedCategoryId("transport"));
        var snapshot = await service.LoadAsync();
        Assert.Single(snapshot.Accounts);
        Assert.DoesNotContain(
            snapshot.Categories, c => c.Payload.SemanticCode == "transport");

        // Last category of a kind.
        foreach (var code in new[] { "salary", "bonus", "investment" })
        {
            await service.DeleteAsync(AccountingService.SeedCategoryId(code));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeleteAsync(AccountingService.SeedCategoryId("other_income")));
    }

    [Fact]
    public async Task Csv_FormulaInjectionNeutralized()
    {
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await service.LoadAsync();
        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 100, note: "@SUM(A1:A9)", merchant: "=2+5"));
        await service.SaveAsync(AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 200, note: "-cmd", merchant: "+cmd"));
        var csv = AccountingService.ExportCsv(
            await service.LoadAsync(), r => r.Payload.SemanticCode);
        Assert.Contains("'=2+5", csv);
        Assert.Contains("'@SUM(A1:A9)", csv);
        Assert.Contains("'-cmd", csv);
        Assert.Contains("'+cmd", csv);
    }

    [Fact]
    public async Task LastUsed_EncryptedKv_LegacyPlaintextIgnored()
    {
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        var categoryId = AccountingService.SeedCategoryId("food");
        await service.SetLastCategoryIdAsync(categoryId);
        await service.SetLastAccountIdAsync(AccountingService.DefaultAccountId);
        Assert.Equal(categoryId, await service.GetLastCategoryIdAsync());
        Assert.Equal(
            AccountingService.DefaultAccountId, await service.GetLastAccountIdAsync());
        Assert.DoesNotContain(
            categoryId.ToString(), store.Kv[AccountingKvKeys.LastCategoryId]);
        Assert.DoesNotContain(
            AccountingService.DefaultAccountId.ToString(),
            store.Kv[AccountingKvKeys.LastAccountId]);

        // 1.0.43 plaintext value: ignored, not trusted.
        store.Kv[AccountingKvKeys.LastCategoryId] = categoryId.ToString();
        Assert.Null(await service.GetLastCategoryIdAsync());
    }

    private static async Task<(AccountingService A, AccountingService B,
        AccountingSyncEngine EngineA, AccountingSyncEngine EngineB)>
        TwoDevicesAsync(FakeWebDavServer server)
    {
        var (sessionA, meta) = await NewSessionAsync();
        var sessionB = await JoinSessionAsync(meta);
        var a = new AccountingService(new MemoryAccountingStore(), sessionA);
        var b = new AccountingService(new MemoryAccountingStore(), sessionB);
        return (a, b, new AccountingSyncEngine(server, a), new AccountingSyncEngine(server, b));
    }

    [Fact]
    public async Task Sync_FingerprintGate_ForeignBookHardRejectedBeforeMerge()
    {
        var server = new FakeWebDavServer();
        var (serviceA, _, engineA, _) = await TwoDevicesAsync(server);
        await serviceA.LoadAsync();
        await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await engineA.SyncAsync();
        var manifestBefore = server.ReadRaw(AccountingSyncLayout.V2ManifestPath);

        // A different diary book pointing at the same WebDAV folder.
        var (foreignSession, _) = await NewSessionAsync();
        var foreign = new AccountingService(new MemoryAccountingStore(), foreignSession);
        await foreign.LoadAsync();
        var logBefore = server.RequestLog.Count;
        await Assert.ThrowsAsync<AccountingSyncFingerprintException>(() =>
            new AccountingSyncEngine(server, foreign).SyncAsync());

        // Gate ran first: one manifest GET, no MKCOL/PUT, no merge.
        var round = server.RequestLog.Skip(logBefore).ToList();
        Assert.Single(round);
        Assert.StartsWith("GET", round[0]);
        Assert.Equal(manifestBefore, server.ReadRaw(AccountingSyncLayout.V2ManifestPath));
        Assert.Empty((await foreign.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task Sync_V2ManifestWithoutFingerprint_Rejected()
    {
        var server = new FakeWebDavServer();
        // Pre-V2 residue beside it must not be consulted either.
        server.SeedCollection("shiguang-sync/accounting/v1");
        server.SeedFile(
            "shiguang-sync/accounting/v1/manifest.json",
            Encoding.UTF8.GetBytes(
                "{\"format\":\"shiguang-accounting-sync/v1\",\"schemaVersion\":1,\"deviceId\":\"old\"}"));
        server.SeedCollection("shiguang-sync/accounting/v2");
        server.SeedFile(
            AccountingSyncLayout.V2ManifestPath,
            Encoding.UTF8.GetBytes(
                "{\"format\":\"shiguang-accounting-sync/v2\",\"schemaVersion\":3,\"deviceId\":\"old\"}"));
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        var logFrom = server.RequestLog.Count;
        await Assert.ThrowsAsync<AccountingSyncFingerprintException>(() =>
            new AccountingSyncEngine(server, service).SyncAsync());
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r.Contains("/accounting/v1/"));
    }

    [Theory]
    [InlineData("{\"format\":\"other\",\"schemaVersion\":3,\"deviceId\":\"x\",\"fingerprint\":\"y\"}",
        typeof(AccountingSyncManifestException))]
    [InlineData("{\"format\":\"shiguang-accounting-sync/v1\",\"schemaVersion\":1,\"deviceId\":\"x\",\"fingerprint\":\"y\"}",
        typeof(AccountingSyncManifestException))]
    [InlineData("not json", typeof(AccountingSyncManifestException))]
    [InlineData("{\"format\":\"shiguang-accounting-sync/v2\",\"schemaVersion\":0,\"deviceId\":\"x\",\"fingerprint\":\"y\"}",
        typeof(AccountingSyncSchemaException))]
    [InlineData("{\"format\":\"shiguang-accounting-sync/v2\",\"schemaVersion\":2,\"deviceId\":\"x\",\"fingerprint\":\"y\"}",
        typeof(AccountingSyncSchemaException))]
    public async Task Sync_ManifestShapeValidated(string manifestJson, Type expected)
    {
        var server = new FakeWebDavServer();
        server.SeedCollection("shiguang-sync/accounting/v2");
        server.SeedFile(
            AccountingSyncLayout.V2ManifestPath, Encoding.UTF8.GetBytes(manifestJson));
        var (session, _) = await NewSessionAsync();
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await Assert.ThrowsAsync(
            expected, () => new AccountingSyncEngine(server, service).SyncAsync());
    }

    [Theory]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task DeviceDirectory_OnlyMissingParentRebuildsOnce(int status)
    {
        var server = new FakeWebDavServer();
        var (a, b, engine, _) = await TwoDevicesAsync(server);
        await a.LoadAsync();
        await engine.SyncAsync();
        var before = server.RequestCount;
        var attempts = 0;
        var meter = new MeasuredDavClient(server);
        meter.Before = (method, path, _) =>
        {
            if (method == "PUT" && path.StartsWith(AccountingSyncLayout.V2DevicesDirectory + "/")
                && ++attempts == 1)
            {
                throw new WebDavSyncException(WebDavSyncException.ClassifyStatus(status), method, status);
            }
            return Task.CompletedTask;
        };
        var joining = new AccountingSyncEngine(meter, b);
        if (status is 404 or 409)
        {
            Assert.True((await joining.SyncAsync()).UploadedMirrors > 0);
            Assert.Equal(2, attempts);
            Assert.Single(server.RequestLog.Skip(before), r => r == "MKCOL " + SyncLayout.Root);
        }
        else
        {
            var error = await Assert.ThrowsAsync<WebDavSyncException>(() => joining.SyncAsync());
            Assert.Equal(status, error.StatusCode);
            Assert.Equal(1, attempts);
            Assert.DoesNotContain(server.RequestLog.Skip(before), r => r.StartsWith("MKCOL") || r.StartsWith("PUT"));
        }
        Assert.Equal(0, meter.Active);
    }

    [Fact]
    public async Task Sync_IdleRound_TwoRequests_NoMkcolNoPut()
    {
        var server = new FakeWebDavServer();
        var (serviceA, _, engineA, _) = await TwoDevicesAsync(server);
        await serviceA.LoadAsync();
        await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await engineA.SyncAsync();

        var before = server.RequestLog.Count;
        var idle = await engineA.SyncAsync();
        var round = server.RequestLog.Skip(before).ToList();
        Assert.Equal(0, idle.UploadedMirrors);
        Assert.Equal(0, idle.DownloadedMirrors);
        Assert.Equal(2, round.Count);
        Assert.DoesNotContain(round, r => r.StartsWith("MKCOL"));
        Assert.DoesNotContain(round, r => r.StartsWith("PUT"));
    }

    [Fact]
    public async Task Sync_JianguoyunTier_OmitGetETag_AcksFromPropfind()
    {
        // 坚果云档： GET has no ETag, conditional writes ignored.
        var server = new FakeWebDavServer
        {
            OmitGetETag = true,
            IgnoreIfNoneMatch = true,
            IgnoreIfMatch = true,
        };
        var (serviceA, serviceB, engineA, engineB) = await TwoDevicesAsync(server);
        await serviceA.LoadAsync();
        await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await engineA.SyncAsync();
        var joined = await engineB.SyncAsync();
        Assert.True(joined.DownloadedMirrors > 0);
        Assert.Equal(
            1_000,
            new AccountingAnalyticsService()
                .MonthSummary(await serviceB.LoadAsync(), "2026-12").ExpenseMinor);

        var before = server.RequestLog.Count;
        var idle = await engineB.SyncAsync();
        var round = server.RequestLog.Skip(before).ToList();
        Assert.Equal(0, idle.DownloadedMirrors);
        Assert.Equal(0, idle.UploadedMirrors);
        Assert.DoesNotContain(round, r => r.StartsWith("MKCOL"));
        Assert.DoesNotContain(round, r => r.StartsWith("PUT"));
        Assert.DoesNotContain(round, r => r.Contains("bucket-"));
        Assert.Equal(2, round.Count);
    }

    [Fact]
    public async Task Sync_Publish_MirrorVanishedServerSide_Reuploads()
    {
        var server = new FakeWebDavServer();
        var (serviceA, _, engineA, _) = await TwoDevicesAsync(server);
        await serviceA.LoadAsync();
        var tx = await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await engineA.SyncAsync();
        var deviceId = await serviceA.DeviceIdAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(deviceId);
        Assert.True(server.Exists(mirrorPath));

        await server.DeleteAsync(mirrorPath);
        var round = await engineA.SyncAsync();
        Assert.True(round.UploadedMirrors >= 1);
        Assert.True(server.Exists(mirrorPath));
    }

    [Fact]
    public async Task Sync_AckOnlyAfterMergePersist_CrashRedownloads()
    {
        var server = new FakeWebDavServer();
        var (sessionA, meta) = await NewSessionAsync();
        var sessionB = await JoinSessionAsync(meta);
        var serviceA = new AccountingService(new MemoryAccountingStore(), sessionA);
        var storeB = new MemoryAccountingStore();
        var serviceB = new AccountingService(storeB, sessionB);
        await serviceA.LoadAsync();
        var tx = await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await new AccountingSyncEngine(server, serviceA).SyncAsync();

        // Merge persist fails: no ETag may be acked, so the next
        // round re-downloads instead of losing the merge.
        storeB.UpsertHook = envelope =>
            Task.FromResult(envelope.Id == tx.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new AccountingSyncEngine(server, serviceB).SyncAsync());
        Assert.DoesNotContain(
            storeB.Kv.Keys, k => k.StartsWith(AccountingKvKeys.SyncV2AckEtagPrefix));

        storeB.UpsertHook = null;
        var recovered = await new AccountingSyncEngine(server, serviceB).SyncAsync();
        Assert.True(recovered.DownloadedMirrors > 0);
        Assert.Single((await serviceB.LoadAsync()).Transactions);
    }

    [Fact]
    public async Task Sync_MirrorsWithoutManifest_DiagnosedNotRecreated()
    {
        // Mirrors whose manifest gate is gone are not a valid
        // V2 library: explicit diagnostic, no manifest recreated
        // over unverified content, no pre-V2 probing.
        var server = new FakeWebDavServer();
        var (serviceA, serviceB, engineA, engineB) = await TwoDevicesAsync(server);
        await serviceA.LoadAsync();
        await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await engineA.SyncAsync();

        await server.DeleteAsync(AccountingSyncLayout.V2ManifestPath);
        server.SeedCollection("shiguang-sync/accounting/v1/devices");
        var logFrom = server.RequestLog.Count;
        await Assert.ThrowsAsync<AccountingSyncManifestException>(() => engineB.SyncAsync());
        Assert.False(server.Exists(AccountingSyncLayout.V2ManifestPath));
        Assert.DoesNotContain(server.RequestLog.Skip(logFrom),
            r => r.Contains("/accounting/v1/") || r.StartsWith("PUT"));
        var snapshot = await serviceB.LoadAsync();
        Assert.Empty(snapshot.Transactions);
        Assert.Equal(0, snapshot.UndecryptableCount);
    }

    [Fact]
    public async Task Sync_KeepWinnerResolutionPropagates()
    {
        var server = new FakeWebDavServer();
        var (serviceA, serviceB, engineA, engineB) = await TwoDevicesAsync(server);
        var analytics = new AccountingAnalyticsService();
        await serviceA.LoadAsync();
        var tx = await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await engineA.SyncAsync();
        await engineB.SyncAsync();

        await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, tx.Id, Tx(AccountingTxType.Expense, 2_000));
        await serviceB.SaveAsync(
            AccountingRecordKind.Transaction, tx.Id, Tx(AccountingTxType.Expense, 3_000));
        await engineA.SyncAsync();
        await engineB.SyncAsync();
        await engineA.SyncAsync();
        var conflictB = (await serviceB.LoadAsync()).UnresolvedConflicts;
        Assert.Single(conflictB);
        var winnerAmount = analytics
            .MonthSummary(await serviceB.LoadAsync(), "2026-12").ExpenseMinor;

        await serviceB.ResolveConflictAsync(conflictB[0].Id, keepLoser: false);
        await engineB.SyncAsync();
        await engineA.SyncAsync();

        Assert.Empty((await serviceA.LoadAsync()).UnresolvedConflicts);
        Assert.Empty((await serviceB.LoadAsync()).UnresolvedConflicts);
        Assert.Equal(
            winnerAmount,
            analytics.MonthSummary(await serviceA.LoadAsync(), "2026-12").ExpenseMinor);
    }

    [Fact]
    public async Task Gate_LocalWriteWaitsForMergePersist()
    {
        var server = new FakeWebDavServer();
        var (sessionA, meta) = await NewSessionAsync();
        var sessionB = await JoinSessionAsync(meta);
        var serviceA = new AccountingService(new MemoryAccountingStore(), sessionA);
        var storeB = new MemoryAccountingStore();
        var serviceB = new AccountingService(storeB, sessionB);
        await serviceA.LoadAsync();
        var tx = await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        await new AccountingSyncEngine(server, serviceA).SyncAsync();
        await serviceB.LoadAsync();

        // Hold the merge persist open; a local write must wait for
        // the gate instead of racing the merge upserts.
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var held = 0;
        storeB.UpsertHook = async envelope =>
        {
            if (envelope.Id == tx.Id && Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.SetResult();
                await release.Task;
            }

            return false;
        };
        var syncTask = new AccountingSyncEngine(server, serviceB).SyncAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var saveTask = serviceB.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 500));
        var winner = await Task.WhenAny(saveTask, Task.Delay(300));
        Assert.NotSame(saveTask, winner);
        release.SetResult();
        await syncTask;
        await saveTask;
        storeB.UpsertHook = null;
        Assert.Equal(2, (await serviceB.LoadAsync()).Transactions.Count);
    }

    private sealed class StubCustody : Shiguang.Core.Sync.IWebDavCredentialCustodyService
    {
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<Shiguang.Core.Sync.WebDavCredentialStoreResult> StoreAsync(
            Shiguang.Core.Sync.WebDavCredentials credentials,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Shiguang.Core.Sync.WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new Shiguang.Core.Sync.WebDavCredentialRetrieveResult(
                Shiguang.Core.Sync.WebDavCredentialRetrieveOutcome.Retrieved,
                new Shiguang.Core.Sync.WebDavCredentials("https://dav.example", "u", "p")));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    [Fact]
    public async Task DayCard_ReadingPage_TotalItemsHiddenToggle_AndEmptyDayNull()
    {
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        var today = DateOnly.FromDateTime(DateTime.Now);
        await service.SaveAsync(
            AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 2_800, date: today.ToString("yyyy-MM-dd"), merchant: "牛肉面"));
        await service.SaveAsync(
            AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 2_100, date: today.ToString("yyyy-MM-dd"), merchant: "咖啡"));

        var viewModel = new AccountingViewModel(service);
        var card = await viewModel.DayCardAsync(today);
        Assert.NotNull(card);
        Assert.Equal("¥49.00", card.TotalText);
        Assert.Equal(2, card.Items.Count);
        Assert.False(card.AmountsHidden);

        // No entries that day -> no card on the reading page.
        Assert.Null(await viewModel.DayCardAsync(today.AddDays(-1)));

        // Global hide switch seeds the card masked; eye toggle reveals.
        await store.SetKvAsync(AccountingKvKeys.HideAmounts, "1");
        var hiddenCard = await viewModel.DayCardAsync(today);
        Assert.NotNull(hiddenCard);
        Assert.True(hiddenCard.AmountsHidden);
        var reading = ReadingViewModel.Create(
            new DiaryEntry { DiaryDate = today, Title = "t", Content = "x" },
            new FakeDocumentService(), new FakeMarkdownRenderer(),
            Shiguang.App.Theming.EditorPalette.Dark, "LXGW WenKai", 17);
        reading.SetDayCard(hiddenCard);
        Assert.True(reading.HasDayCard);
        Assert.DoesNotContain("49.00", reading.DayCardTotalText);
        reading.ToggleDayCardAmountsCommand.Execute(null);
        Assert.Equal("¥49.00", reading.DayCardTotalText);
        reading.SetDayCard(null);
        Assert.False(reading.HasDayCard);
    }

    [Fact]
    public async Task ViewModel_ClearForLockZeroesEveryField_AndRefundDisplay()
    {
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var expense = await service.SaveAsync(
            AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 3_000, date: today, merchant: "secret-shop"));
        await service.CreateRefundAsync(expense.Id, 500, occurredOn: today);

        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync();
        var items = viewModel.Groups.SelectMany(g => g.Items).ToList();
        Assert.Contains(items, i => i.AmountText == "-30.00" && i.CanRefund);
        Assert.Contains(items, i => i.AmountText == "+5.00" && i.IsRefund);
        Assert.DoesNotContain(items, i => i.AmountText.Contains("--"));

        // 这一天 card respects 隐藏金额.
        await store.SetKvAsync(AccountingKvKeys.HideAmounts, "1");
        var card = await viewModel.DayCardTextAsync(DateOnly.FromDateTime(DateTime.Now));
        Assert.NotNull(card);
        Assert.DoesNotContain("25.00", card);
        Assert.Contains("••••", card);

        viewModel.AmountExpression = "123.45";
        viewModel.QuickNote = "secret-note";
        viewModel.QuickMerchant = "secret-shop";
        viewModel.BudgetInput = "999";
        viewModel.NewAccountName = "secret-account";
        viewModel.NewAccountInitial = "888";
        viewModel.SearchText = "secret";
        viewModel.SyncStatusText = "secret-status";
        viewModel.BudgetPercent = 42;
        Assert.NotNull(viewModel.QuickAccount);

        session.Lock();
        viewModel.ClearForLock();
        Assert.True(viewModel.IsLocked);
        Assert.Equal(string.Empty, viewModel.AmountExpression);
        Assert.Equal(string.Empty, viewModel.QuickNote);
        Assert.Equal(string.Empty, viewModel.QuickMerchant);
        Assert.Equal(string.Empty, viewModel.BudgetInput);
        Assert.Equal(string.Empty, viewModel.NewAccountName);
        Assert.Equal(string.Empty, viewModel.NewAccountInitial);
        Assert.Equal(string.Empty, viewModel.SearchText);
        Assert.Equal(string.Empty, viewModel.SyncStatusText);
        Assert.Equal(string.Empty, viewModel.MonthExpenseText);
        Assert.Equal(0, viewModel.BudgetPercent);
        Assert.Null(viewModel.QuickAccount);
        Assert.Null(viewModel.QuickToAccount);
        Assert.Empty(viewModel.Groups);
        Assert.Empty(viewModel.Accounts);
        Assert.Empty(viewModel.Conflicts);
    }

    [Fact]
    public async Task ViewModel_ConflictShowsWinnerAndLoserSideBySide()
    {
        var server = new FakeWebDavServer();
        var (serviceA, serviceB, engineA, engineB) = await TwoDevicesAsync(server);
        await serviceA.LoadAsync();
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        var tx = await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, null,
            Tx(AccountingTxType.Expense, 1_000, date: today, note: "orig"));
        await engineA.SyncAsync();
        await engineB.SyncAsync();
        await serviceA.SaveAsync(
            AccountingRecordKind.Transaction, tx.Id,
            Tx(AccountingTxType.Expense, 2_000, date: today, note: "from-a"));
        await serviceB.SaveAsync(
            AccountingRecordKind.Transaction, tx.Id,
            Tx(AccountingTxType.Expense, 3_000, date: today, note: "from-b"));
        await engineA.SyncAsync();
        await engineB.SyncAsync();

        var viewModel = new AccountingViewModel(serviceB);
        await viewModel.PrepareAsync();
        var conflict = Assert.Single(viewModel.Conflicts);
        Assert.False(string.IsNullOrWhiteSpace(conflict.WinnerText));
        Assert.False(string.IsNullOrWhiteSpace(conflict.LoserText));
        Assert.NotEqual(conflict.WinnerText, conflict.LoserText);
        var both = conflict.WinnerText + "|" + conflict.LoserText;
        Assert.Contains("20.00", both);
        Assert.Contains("30.00", both);
    }

    [Fact]
    public async Task ViewModel_OpenPageAutoSyncsOneRound()
    {
        var server = new FakeWebDavServer();
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        var coordinator = new Shiguang.App.Services.AccountingSyncCoordinator(
            service,
            new StubCustody(),
            _ => Task.FromResult(false),
            (_, _) => server);
        var viewModel = new AccountingViewModel(service, sync: coordinator);

        await viewModel.PrepareAsync();
        Assert.NotNull(viewModel.PendingAutoSync);
        await viewModel.PendingAutoSync!;
        Assert.True(server.Exists(AccountingSyncLayout.V2ManifestPath));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.SyncStatusText));
    }

    [Fact]
    public async Task Sync_UndecryptableLocalRow_NotMergedOrPublished()
    {
        var server = new FakeWebDavServer();
        var (session, _) = await NewSessionAsync();
        var store = new MemoryAccountingStore();
        var service = new AccountingService(store, session);
        await service.LoadAsync();
        var tx = await service.SaveAsync(
            AccountingRecordKind.Transaction, null, Tx(AccountingTxType.Expense, 1_000));
        store.Rows[tx.Id].Deleted = true; // AAD tamper
        var result = await new AccountingSyncEngine(server, service).SyncAsync();
        var deviceId = await service.DeviceIdAsync();
        var mirrorPath = AccountingSyncLayout.MirrorPath(deviceId);
        var raw = server.ReadRaw(mirrorPath);
        if (raw is not null)
        {
            Assert.DoesNotContain(tx.Id.ToString(), Encoding.UTF8.GetString(raw));
        }

        Assert.Equal(1, (await service.LoadAsync()).UndecryptableCount);
        Assert.True(result.MergedRecords >= 14); // seeds still merge/publish
    }
}
