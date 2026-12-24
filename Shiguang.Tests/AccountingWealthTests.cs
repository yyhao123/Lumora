using System.Text.Json;
using Shiguang.App.ViewModels;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// 存钱目标 (independent jar, never deducts an account) + asset
/// overview (manual balances) on the existing encrypted envelope /
/// V2 mirror: new record kinds merge like any other, and an old
/// client that does not know the kinds preserves their envelopes
/// untouched (numeric kind + opaque cipher), so no schema bump and
/// no data loss on mixed versions.
/// </summary>
public sealed class AccountingWealthTests
{
    private sealed class MemoryMetaStore : IDiaryEncryptionMetaStore
    {
        public DiaryEncryptionMetaRecord? Meta { get; set; }
        public Task<DiaryEncryptionMetaRecord?> GetMetaAsync(CancellationToken ct = default) =>
            Task.FromResult(Meta);
        public Task SaveMetaAsync(DiaryEncryptionMetaRecord meta, CancellationToken ct = default)
        {
            Meta = meta;
            return Task.CompletedTask;
        }
        public Task DeleteMetaAsync(CancellationToken ct = default)
        {
            Meta = null;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryStore : IAccountingStore
    {
        public Dictionary<Guid, AccountingEnvelopeDto> Rows { get; } = [];
        public Dictionary<string, string> Kv { get; } = [];
        public int LoadAllCount;
        public int UpsertCount;
        public TaskCompletionSource? UpsertGate;
        public TaskCompletionSource? LoadAllGate;
        public TaskCompletionSource? LoadAllEntered;
        public bool ThrowOnUpsert;
        public async Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken ct = default)
        {
            LoadAllCount++;
            LoadAllEntered?.TrySetResult();
            if (LoadAllGate is { } gate)
            {
                await gate.Task;
            }

            return Rows.Values.Select(r => r.Clone()).ToList();
        }
        public async Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken ct = default)
        {
            UpsertCount++;
            if (ThrowOnUpsert)
            {
                throw new InvalidOperationException("disk full (test)");
            }

            if (UpsertGate is { } gate)
            {
                await gate.Task;
            }

            Rows[envelope.Id] = envelope.Clone();
        }
        public Task<string?> GetKvAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Kv.GetValueOrDefault(key));
        public Task SetKvAsync(string key, string value, CancellationToken ct = default)
        {
            Kv[key] = value;
            return Task.CompletedTask;
        }
    }

    private static async Task<AccountingService> NewServiceAsync(
        MemoryStore store, Func<DateTimeOffset>? clock = null)
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        return new AccountingService(store, session, clock);
    }

    [Fact]
    public async Task Goal_DepositWithdraw_ProgressAndEta()
    {
        var service = await NewServiceAsync(new MemoryStore());
        var goal = await service.SaveSavingsGoalAsync(
            null, "换新手机", 600_000, 245_000, 50_000, null);
        await service.AdjustSavingsGoalAsync(goal.Id, 50_000);
        var snapshot = await service.LoadAsync();
        var saved = Assert.Single(snapshot.SavingsGoals);
        Assert.Equal(295_000, saved.Payload.SavedAmountMinor);

        var progress = AccountingWealth.Progress(
            saved.Payload, new DateOnly(2026, 12, 24));
        Assert.Equal(305_000, progress.RemainingMinor);
        Assert.Equal(7, progress.MonthsToGo);
        Assert.Equal("2027-07", progress.EtaMonth);
        Assert.False(progress.IsCompleted);

        // Withdraw clamps at zero; depositing past the target completes.
        await service.AdjustSavingsGoalAsync(goal.Id, -999_999);
        snapshot = await service.LoadAsync();
        Assert.Equal(0, Assert.Single(snapshot.SavingsGoals).Payload.SavedAmountMinor);
        await service.AdjustSavingsGoalAsync(goal.Id, 600_000);
        snapshot = await service.LoadAsync();
        Assert.True(AccountingWealth.Progress(
            Assert.Single(snapshot.SavingsGoals).Payload,
            new DateOnly(2026, 12, 24)).IsCompleted);

        // The jar never touches accounts or transactions.
        Assert.Empty(snapshot.Transactions);
        Assert.All(snapshot.Accounts, a => Assert.Equal(0, a.Payload.InitialBalanceMinor));
    }

    [Fact]
    public async Task Assets_SeededBuckets_UpdateBalance_OverviewAndTrend()
    {
        var now = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.FromHours(8));
        var service = await NewServiceAsync(new MemoryStore(), () => now);
        var snapshot = await service.LoadAsync();
        Assert.Equal(
            ["asset_cash", "asset_bank", "asset_fund", "asset_stock", "asset_other"],
            snapshot.AssetCategories.Select(c => c.Payload.SemanticCode).ToArray());

        var bank = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_bank");
        var stock = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_stock");
        await service.UpdateAssetBalanceAsync(bank.Id, 5_000_000);
        await service.UpdateAssetBalanceAsync(stock.Id, 1_000_000);

        now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(8));
        await service.UpdateAssetBalanceAsync(stock.Id, 1_128_000);
        var custom = await service.AddAssetCategoryAsync("公积金");
        await service.UpdateAssetBalanceAsync(custom.Id, 2_000_000);

        snapshot = await service.LoadAsync();
        var overview = AccountingWealth.Overview(snapshot, new DateOnly(2026, 12, 24));
        Assert.Equal(8_128_000, overview.TotalMinor);
        Assert.True(overview.HasMonthBaseline);
        // Baseline = end of November (bank 50,000 + stock 10,000).
        Assert.Equal(8_128_000 - 6_000_000, overview.MonthChangeMinor);
        Assert.Equal(6, overview.Trend.Count);
        Assert.Equal(6_000_000, overview.Trend[^2].TotalMinor);
        Assert.Equal(8_128_000, overview.Trend[^1].TotalMinor);
        var bankLine = overview.Lines.Single(l => l.Category.Id == bank.Id);
        Assert.Equal(5_000_000.0 / 8_128_000, bankLine.ShareFraction, 6);
        Assert.NotNull(overview.LastUpdatedAt);

        // Same-day re-update overwrites the day's point, no fork.
        await service.UpdateAssetBalanceAsync(stock.Id, 1_200_000);
        snapshot = await service.LoadAsync();
        Assert.Equal(
            2, snapshot.AssetBalances.Count(b => b.Payload.AssetCategoryId == stock.Id));
    }

    [Fact]
    public async Task AssetUpdate_DoubleConfirmWhileSaving_SavesOnceNoFailureToast()
    {
        // Device report 2026-12-24: input "34548.00" (valid),
        // save lagged, user tapped again and got a bogus
        // "save failed" toast over the updated balance.
        // Round 2: confirm is optimistic — the drawer closes and
        // the total updates in the tap frame, persist runs behind
        // a serial queue; a repeat tap hits the closed sheet.
        var store = new MemoryStore();
        var service = await NewServiceAsync(store);
        await service.LoadAsync();
        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync(autoSync: false);
        var fund = viewModel.AssetItems[2]; // seeded order: cash, bank, fund, stock, other
        viewModel.OpenAssetUpdateCommand.Execute(fund);
        Assert.True(viewModel.IsAssetUpdateOpen);
        viewModel.AssetBalanceInput = "34548.00";
        Assert.True(viewModel.CanConfirmAssetUpdate);
        Assert.Equal(string.Empty, viewModel.AssetUpdateErrorText);

        var upsertsBefore = store.UpsertCount;
        store.UpsertGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var click = System.Diagnostics.Stopwatch.StartNew();
        var first = viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        // Drawer already closed + optimistic total, while the
        // persist is still gated shut: tap-to-close must not wait
        // for IO (the ~1s video lag), even on a slow device.
        Assert.False(viewModel.IsAssetUpdateOpen);
        Assert.Contains("34,548", viewModel.TotalAssetsText);
        Assert.True(click.ElapsedMilliseconds < 500,
            $"click-to-close took {click.ElapsedMilliseconds}ms");
        // Second tap on the closed sheet + one after it lands.
        var second = viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsAssetUpdateSaving);
        store.UpsertGate.SetResult();
        await Task.WhenAll(first, second);
        await viewModel.PendingAssetSaves;
        await viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);

        Assert.False(viewModel.IsAssetUpdateOpen);
        Assert.False(viewModel.IsAssetUpdateSaving);
        Assert.Equal(string.Empty, viewModel.ToastText);
        // Exactly the category + today's history point, once.
        Assert.Equal(upsertsBefore + 2, store.UpsertCount);
        Assert.Contains("34,548", viewModel.TotalAssetsText);
        var snapshot = await service.LoadAsync();
        Assert.Equal(3_454_800, snapshot.AssetCategories
            .Single(c => c.Id == fund.Id).Payload.BalanceMinor);
    }

    [Fact]
    public async Task AssetUpdate_SyncGateHeld_DrawerStillClosesImmediately()
    {
        // "Sometimes fast, sometimes slow": a sync merge / full
        // load holding the service gate must not delay the tap.
        // Simulate by parking a LoadAsync inside the store (it
        // holds the gate), then confirm an asset save.
        var store = new MemoryStore();
        var service = await NewServiceAsync(store);
        await service.LoadAsync();
        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync(autoSync: false);
        var stock = viewModel.AssetItems[3];
        viewModel.OpenAssetUpdateCommand.Execute(stock);
        viewModel.AssetBalanceInput = "156275";

        store.LoadAllEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        store.LoadAllGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var gateHolder = service.LoadAsync(); // parks holding the gate
        await store.LoadAllEntered.Task;

        var click = System.Diagnostics.Stopwatch.StartNew();
        var persist = viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsAssetUpdateOpen);
        Assert.Contains("156,275", viewModel.TotalAssetsText);
        Assert.True(click.ElapsedMilliseconds < 500,
            $"click-to-close under gate contention took {click.ElapsedMilliseconds}ms");
        Assert.False(persist.IsCompleted); // persist waits behind the gate

        store.LoadAllGate.SetResult();
        await gateHolder;
        await persist;
        await viewModel.PendingAssetSaves;
        Assert.Equal(string.Empty, viewModel.ToastText);
        var snapshot = await service.LoadAsync();
        Assert.Equal(15_627_500, snapshot.AssetCategories
            .Single(c => c.Id == stock.Id).Payload.BalanceMinor);
    }

    [Fact]
    public async Task AssetUpdate_PersistFails_RollsBackWithReasonToast()
    {
        var store = new MemoryStore();
        var service = await NewServiceAsync(store);
        await service.LoadAsync();
        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync(autoSync: false);
        var cash = viewModel.AssetItems[0];
        viewModel.OpenAssetUpdateCommand.Execute(cash);
        viewModel.AssetBalanceInput = "300";
        await viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        await viewModel.PendingAssetSaves;
        Assert.Contains("300", viewModel.TotalAssetsText);

        store.ThrowOnUpsert = true;
        viewModel.OpenAssetUpdateCommand.Execute(viewModel.AssetItems[0]);
        viewModel.AssetBalanceInput = "999";
        await viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        await viewModel.PendingAssetSaves;

        // Optimistic 999 rolled back to the persisted 300, with
        // the concrete reason — never a silent divergence.
        Assert.Contains("300", viewModel.TotalAssetsText);
        Assert.DoesNotContain("999", viewModel.TotalAssetsText);
        Assert.Contains("disk full (test)", viewModel.ToastText);
        var snapshot = await service.LoadAsync();
        Assert.Equal(30_000, snapshot.AssetCategories
            .Single(c => c.Id == cash.Id).Payload.BalanceMinor);
    }

    [Fact]
    public async Task AssetUpdate_RapidResaveSameBucket_SerialQueueLastWins()
    {
        var store = new MemoryStore();
        var service = await NewServiceAsync(store);
        await service.LoadAsync();
        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync(autoSync: false);
        var fund = viewModel.AssetItems[2];

        store.UpsertGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        viewModel.OpenAssetUpdateCommand.Execute(fund);
        viewModel.AssetBalanceInput = "100";
        var first = viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        // Reopen while the first persist is still queued/gated:
        // input shows the optimistic value, second save queues
        // behind the first instead of racing it.
        viewModel.OpenAssetUpdateCommand.Execute(viewModel.AssetItems[2]);
        Assert.True(viewModel.IsAssetUpdateOpen);
        Assert.Equal("100.00", viewModel.AssetBalanceInput);
        viewModel.AssetBalanceInput = "200";
        var second = viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        Assert.Contains("200", viewModel.TotalAssetsText);

        store.UpsertGate.SetResult();
        await Task.WhenAll(first, second);
        await viewModel.PendingAssetSaves;
        Assert.Equal(string.Empty, viewModel.ToastText);
        Assert.Contains("200", viewModel.TotalAssetsText);
        var snapshot = await service.LoadAsync();
        Assert.Equal(20_000, snapshot.AssetCategories
            .Single(c => c.Id == fund.Id).Payload.BalanceMinor);
    }

    [Fact]
    public async Task AssetUpdate_InvalidInput_ShowsHintAndDisablesSave()
    {
        var store = new MemoryStore();
        var service = await NewServiceAsync(store);
        await service.LoadAsync();
        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync(autoSync: false);
        viewModel.OpenAssetUpdateCommand.Execute(viewModel.AssetItems[0]);
        viewModel.AssetBalanceInput = "12a3";
        Assert.False(viewModel.CanConfirmAssetUpdate);
        Assert.Contains("156275", viewModel.AssetUpdateErrorText);
        var upsertsBefore = store.UpsertCount;
        await viewModel.ConfirmAssetUpdateCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsAssetUpdateOpen);
        Assert.Equal(upsertsBefore, store.UpsertCount);
        Assert.Equal(string.Empty, viewModel.ToastText);

        // Full-width / yen / grouping forms are accepted.
        viewModel.AssetBalanceInput = "¥１５６，２７５";
        Assert.True(viewModel.CanConfirmAssetUpdate);
        Assert.Equal(string.Empty, viewModel.AssetUpdateErrorText);
    }

    [Fact]
    public void UnknownKinds_SurviveMergeAndOldPayloadShape()
    {
        // An old client sees kind 6/7/8 as unnamed enum numbers and
        // payload fields it does not know; the envelope (and cipher)
        // must round-trip and merge untouched.
        var goal = new AccountingEnvelopeDto
        {
            Id = Guid.NewGuid(),
            Kind = (AccountingRecordKind)6,
            VersionId = "v1",
            LogicalClock = 9,
            DeviceId = "new-device",
            Cipher = "opaque",
        };
        var json = JsonSerializer.Serialize(
            goal, AccountingJsonContext.Default.AccountingEnvelopeDto);
        var roundTripped = JsonSerializer.Deserialize(
            json, AccountingJsonContext.Default.AccountingEnvelopeDto)!;
        Assert.Equal(6, (int)roundTripped.Kind);
        Assert.Equal("opaque", roundTripped.Cipher);

        var merged = AccountingSyncMerge.Merge([roundTripped]);
        Assert.Equal("opaque", merged.Winners[goal.Id].Cipher);
        Assert.Empty(merged.Losers);

        // Kind 9 (存取记录) gets the same unknown-kind preservation.
        var entry = new AccountingEnvelopeDto
        {
            Id = Guid.NewGuid(),
            Kind = (AccountingRecordKind)9,
            VersionId = "v1",
            LogicalClock = 10,
            DeviceId = "new-device",
            Cipher = "opaque-entry",
        };
        var entryMerged = AccountingSyncMerge.Merge([entry]);
        Assert.Equal("opaque-entry", entryMerged.Winners[entry.Id].Cipher);

        // Concurrent goal edits conflict like any record (inbox, not silent loss).
        var other = goal.Clone();
        other.VersionId = "v2";
        other.DeviceId = "other-device";
        other.Cipher = "opaque-2";
        var conflicted = AccountingSyncMerge.Merge([goal, other]);
        Assert.Single(conflicted.Losers);
    }

    [Fact]
    public async Task GoalHistory_OpeningDepositWithdrawAdjustment_SumsToSaved()
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.FromHours(8));
        var service = await NewServiceAsync(new MemoryStore(), () => now);
        // Initial saved typed at creation books as 期初已存, not a deposit.
        var goal = await service.SaveSavingsGoalAsync(
            null, "换新手机", 600_000, 195_000, 50_000, null);
        await service.AdjustSavingsGoalAsync(goal.Id, 50_000);
        // Withdrawal past the jar total books only the actual amount.
        await service.AdjustSavingsGoalAsync(goal.Id, -999_999);
        var snapshot = await service.LoadAsync();
        Assert.Equal(0, Assert.Single(snapshot.SavingsGoals).Payload.SavedAmountMinor);
        var entries = snapshot.SavingsGoalEntriesFor(goal.Id);
        Assert.Equal(
            ["withdraw", "deposit", "opening"],
            entries.Select(e => e.Payload.SemanticCode).ToArray());
        Assert.Equal(-245_000, entries[0].Payload.GoalEntryDeltaMinor);
        Assert.Equal(0, entries[0].Payload.GoalBalanceAfterMinor);
        Assert.Equal("2026-12-24", entries[0].Payload.OccurredOn);
        Assert.Equal(0, entries.Sum(e => e.Payload.GoalEntryDeltaMinor));

        // Editing the saved total by hand books a 手动调整 entry.
        await service.SaveSavingsGoalAsync(
            goal.Id, "换新手机", 600_000, 120_000, 50_000, null);
        snapshot = await service.LoadAsync();
        entries = snapshot.SavingsGoalEntriesFor(goal.Id);
        Assert.Equal("adjustment", entries[0].Payload.SemanticCode);
        Assert.Equal(120_000, entries[0].Payload.GoalEntryDeltaMinor);
        Assert.Equal(
            Assert.Single(snapshot.SavingsGoals).Payload.SavedAmountMinor,
            entries.Sum(e => e.Payload.GoalEntryDeltaMinor));

        // A no-op withdrawal on an empty jar writes no entry.
        var empty = await service.SaveSavingsGoalAsync(
            null, "空罐", 100_000, 0, 0, null);
        await service.AdjustSavingsGoalAsync(empty.Id, -10_000);
        snapshot = await service.LoadAsync();
        Assert.Empty(snapshot.SavingsGoalEntriesFor(empty.Id));
    }

    [Fact]
    public async Task GoalHistory_LegacyAndOldClientEdits_ReconcileHonestly()
    {
        var service = await NewServiceAsync(new MemoryStore());
        var snapshot = await service.LoadAsync();
        // Legacy goal: saved total exists, no entries (pre-存取记录 build).
        var legacy = await service.SaveAsync(
            AccountingRecordKind.SavingsGoal, null, new AccountingPayloadDto
            {
                Name = "旧目标",
                LedgerId = snapshot.DefaultLedger!.Id,
                TargetAmountMinor = 200_000,
                SavedAmountMinor = 80_000,
            });
        await service.AdjustSavingsGoalAsync(legacy.Id, 20_000);
        snapshot = await service.LoadAsync();
        var entries = snapshot.SavingsGoalEntriesFor(legacy.Id);
        Assert.Equal(
            ["deposit", "opening"],
            entries.Select(e => e.Payload.SemanticCode).ToArray());
        Assert.Equal(80_000, entries[1].Payload.GoalEntryDeltaMinor);
        Assert.Equal(100_000, entries.Sum(e => e.Payload.GoalEntryDeltaMinor));

        // Old client rewrites the saved total without an entry;
        // the next new-client move books the gap as 余额校准.
        var current = Assert.Single(snapshot.SavingsGoals);
        var payload = current.Payload.Clone();
        payload.SavedAmountMinor = 130_000;
        await service.SaveAsync(AccountingRecordKind.SavingsGoal, legacy.Id, payload);
        await service.AdjustSavingsGoalAsync(legacy.Id, -30_000);
        snapshot = await service.LoadAsync();
        entries = snapshot.SavingsGoalEntriesFor(legacy.Id);
        Assert.Contains(entries, e =>
            e.Payload.SemanticCode == "reconcile"
            && e.Payload.GoalEntryDeltaMinor == 30_000);
        Assert.Equal(
            Assert.Single(snapshot.SavingsGoals).Payload.SavedAmountMinor,
            entries.Sum(e => e.Payload.GoalEntryDeltaMinor));
    }

    [Fact]
    public async Task GoalArchive_Restore_ArchivedRefusesAdjust_DeleteCascades()
    {
        var store = new MemoryStore();
        var service = await NewServiceAsync(store);
        var goal = await service.SaveSavingsGoalAsync(
            null, "应急金", 300_000, 300_000, 0, null);

        var archived = await service.SetSavingsGoalArchivedAsync(goal.Id, archived: true);
        Assert.NotNull(archived.Payload.ArchivedAt);
        Assert.Equal(300_000, archived.Payload.SavedAmountMinor);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.AdjustSavingsGoalAsync(goal.Id, 10_000));
        // Archiving twice is a no-op, not a new version.
        var again = await service.SetSavingsGoalArchivedAsync(goal.Id, archived: true);
        Assert.Equal(archived.Envelope.VersionId, again.Envelope.VersionId);

        var restored = await service.SetSavingsGoalArchivedAsync(goal.Id, archived: false);
        Assert.Null(restored.Payload.ArchivedAt);
        await service.AdjustSavingsGoalAsync(goal.Id, -50_000);

        await service.DeleteSavingsGoalAsync(goal.Id);
        var snapshot = await service.LoadAsync();
        Assert.Empty(snapshot.SavingsGoals);
        Assert.Empty(snapshot.SavingsGoalEntries);
        // Tombstones (goal + entries) stay for sync convergence.
        Assert.Contains(store.Rows.Values, r =>
            r.Kind == AccountingRecordKind.SavingsGoal && r.Deleted);
        Assert.All(
            store.Rows.Values.Where(r => r.Kind == AccountingRecordKind.SavingsGoalEntry),
            r => Assert.True(r.Deleted));
        Assert.Contains(store.Rows.Values,
            r => r.Kind == AccountingRecordKind.SavingsGoalEntry);
    }
}
