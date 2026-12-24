using System.Text.Json;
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
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>(
                Rows.Values.Select(r => r.Clone()).ToList());
        public Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken ct = default)
        {
            Rows[envelope.Id] = envelope.Clone();
            return Task.CompletedTask;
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

        // Concurrent goal edits conflict like any record (inbox, not silent loss).
        var other = goal.Clone();
        other.VersionId = "v2";
        other.DeviceId = "other-device";
        other.Cipher = "opaque-2";
        var conflicted = AccountingSyncMerge.Merge([goal, other]);
        Assert.Single(conflicted.Losers);
    }
}
