using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Renders the redesigned accounting surface headless (phone home /
/// goals / assets + desktop three columns) so mockup conformance
/// can be eyeballed from actual frames. Set SHIGUANG_SCREENSHOT_DIR
/// to save the PNGs; run with SHIGUANG_HOSTED_TESTS=1.
/// </summary>
public sealed class AccountingRedesignRenderTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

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

    [HostedFact]
    public void AccountingRedesign_RendersPhoneAndDesktop()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes])).GetAwaiter().GetResult();
        var service = new AccountingService(new MemoryStore(), session);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var snapshot = service.LoadAsync().GetAwaiter().GetResult();
        AccountingRecord Cat(string code) =>
            snapshot.Categories.Single(c => c.Payload.SemanticCode == code);
        var account = snapshot.Accounts[0];
        foreach (var (code, type, minor, daysAgo, merchant, note) in new[]
                 {
                     ("food", AccountingTxType.Expense, 3_800L, 0, "午餐", ""),
                     ("shopping", AccountingTxType.Expense, 12_900L, 0, "超市", "日用品"),
                     ("transport", AccountingTxType.Expense, 1_500L, 1, "地铁", ""),
                     ("food", AccountingTxType.Expense, 6_600L, 1, "晚餐", "和朋友"),
                     ("salary", AccountingTxType.Income, 1_200_000L, 2, "工资", ""),
                     ("housing", AccountingTxType.Expense, 180_000L, 3, "房租", ""),
                     ("entertainment", AccountingTxType.Expense, 4_500L, 4, "电影", ""),
                     ("food", AccountingTxType.Expense, 2_800L, 5, "早餐", ""),
                 })
        {
            service.SaveAsync(AccountingRecordKind.Transaction, null, new AccountingPayloadDto
            {
                LedgerId = snapshot.DefaultLedger!.Id,
                TxType = type,
                AmountMinor = minor,
                CategoryId = Cat(code).Id,
                AccountId = account.Id,
                OccurredOn = today.AddDays(-daysAgo).ToString("yyyy-MM-dd"),
                Merchant = merchant,
                Note = note,
            }).GetAwaiter().GetResult();
        }

        service.SetBudgetAsync(snapshot.DefaultLedger!.Id,
            today.ToString("yyyy-MM"), 300_000).GetAwaiter().GetResult();

        var cash = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_cash");
        // User's real figures (2026-12-24): total ¥191,123 —
        // the render doubles as the thousands-comma check.
        service.UpdateAssetBalanceAsync(cash.Id, 30_000).GetAwaiter().GetResult();
        var bank = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_bank");
        var phoneGoal = service.SaveSavingsGoalAsync(
                null, "换新手机", 600_000, 195_000, 50_000, bank.Id)
            .GetAwaiter().GetResult();
        // 存取记录 rows on the detail page: 期初已存 + 存钱 = ¥2,450 (41%).
        service.AdjustSavingsGoalAsync(phoneGoal.Id, 50_000).GetAwaiter().GetResult();
        service.SaveSavingsGoalAsync(null, "旅行基金", 1_000_000, 820_000, 30_000, null)
            .GetAwaiter().GetResult();
        service.SaveSavingsGoalAsync(null, "应急金", 300_000, 300_000, 0, null)
            .GetAwaiter().GetResult();
        var archivedGoal = service.SaveSavingsGoalAsync(
                null, "旧相机", 200_000, 200_000, 0, null)
            .GetAwaiter().GetResult();
        service.SetSavingsGoalArchivedAsync(archivedGoal.Id, archived: true)
            .GetAwaiter().GetResult();
        service.UpdateAssetBalanceAsync(bank.Id, 0).GetAwaiter().GetResult();
        var stock = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_stock");
        service.UpdateAssetBalanceAsync(stock.Id, 15_627_500).GetAwaiter().GetResult();
        var fund = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_fund");
        service.UpdateAssetBalanceAsync(fund.Id, 3_454_800).GetAwaiter().GetResult();

        var viewModel = new AccountingViewModel(service);
        viewModel.PrepareAsync(autoSync: false).GetAwaiter().GetResult();
        Assert.Equal(3, viewModel.Goals.Count);
        Assert.Single(viewModel.ArchivedGoals);
        Assert.True(viewModel.Goals[2].IsCompleted);
        Assert.Equal(5, viewModel.AssetItems.Count);
        Assert.NotNull(viewModel.PrimaryGoal);

        Session.Dispatch(() =>
        {
            var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            void Shot(Window window, string name)
            {
                Pump(350);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(dir, name));
                }
            }

            var phone = new Window
            {
                Width = 390,
                Height = 844,
                Content = new AccountingView { DataContext = viewModel },
            };
            phone.Show();
            Shot(phone, "accounting-phone-home.png");
            // Swipe-open state: refund/delete revealed behind the row.
            var firstTx = viewModel.Groups[0].Items[0];
            firstTx.ShowActions = true;
            // Mid-drag half-open frame (finger still down): only the
            // delete block is uncovered; on release the snap logic
            // (AccountingSwipeGestureTests) takes it fully open or
            // fully closed, never resting here.
            firstTx.SwipeOffset = -64;
            Shot(phone, "accounting-phone-swipe-half.png");
            firstTx.SwipeOffset = -128;
            Shot(phone, "accounting-phone-swipe.png");
            firstTx.ShowActions = false;
            firstTx.SwipeOffset = 0;
            viewModel.OpenQuickCommand.Execute(null);
            Shot(phone, "accounting-phone-quick.png");
            // Small-phone one-screen check: whole sheet, save key
            // included, inside 360x740 with no scrolling.
            phone.Width = 360;
            phone.Height = 740;
            Shot(phone, "accounting-phone-quick-360x740.png");
            phone.Width = 390;
            phone.Height = 844;
            viewModel.CloseQuickCommand.Execute(null);
            viewModel.ToggleStatsCommand.Execute(null);
            Shot(phone, "accounting-phone-stats.png");
            viewModel.OpenGoalsCommand.Execute(null);
            Shot(phone, "accounting-phone-goals.png");
            viewModel.OpenGoalDetailCommand.Execute(viewModel.Goals[0]);
            Assert.Equal(2, viewModel.GoalHistory.Count);
            // Taller frame so the 存取记录 rows are fully in shot.
            phone.Height = 1024;
            Shot(phone, "accounting-phone-goal-detail.png");
            phone.Height = 844;
            viewModel.OpenAssetsCommand.Execute(null);
            Shot(phone, "accounting-phone-assets.png");
            viewModel.BackToListCommand.Execute(null);
            phone.Close();

            var desktop = new Window
            {
                Width = 1440,
                Height = 900,
                Content = new AccountingView { DataContext = viewModel },
            };
            desktop.Show();
            Shot(desktop, "accounting-desktop.png");
            viewModel.OpenQuickCommand.Execute(null);
            Shot(desktop, "accounting-desktop-quick.png");
            viewModel.CloseQuickCommand.Execute(null);
            // Taller frame: right-column goals incl. completed
            // 取出+归档 and the archived section below the fold.
            desktop.Height = 1900;
            Shot(desktop, "accounting-desktop-goals.png");
            desktop.Close();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
