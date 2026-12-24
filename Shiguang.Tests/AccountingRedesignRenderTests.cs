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
        var food = snapshot.Categories.Single(c => c.Payload.SemanticCode == "food");
        var shopping = snapshot.Categories.Single(c => c.Payload.SemanticCode == "shopping");
        var account = snapshot.Accounts[0];
        foreach (var (category, minor, daysAgo, note) in new[]
                 {
                     (food, 2_000L, 0, ""), (shopping, 2_000L, 1, "烟"),
                     (food, 2_000L, 2, ""), (food, 1_800L, 5, ""),
                 })
        {
            service.SaveAsync(AccountingRecordKind.Transaction, null, new AccountingPayloadDto
            {
                LedgerId = snapshot.DefaultLedger!.Id,
                TxType = AccountingTxType.Expense,
                AmountMinor = minor,
                CategoryId = category.Id,
                AccountId = account.Id,
                OccurredOn = today.AddDays(-daysAgo).ToString("yyyy-MM-dd"),
                Note = note,
            }).GetAwaiter().GetResult();
        }

        var bank = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_bank");
        service.SaveSavingsGoalAsync(null, "换新手机", 600_000, 245_000, 50_000, bank.Id)
            .GetAwaiter().GetResult();
        service.SaveSavingsGoalAsync(null, "旅行基金", 1_000_000, 820_000, 30_000, null)
            .GetAwaiter().GetResult();
        service.UpdateAssetBalanceAsync(bank.Id, 5_000_000).GetAwaiter().GetResult();
        var stock = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_stock");
        service.UpdateAssetBalanceAsync(stock.Id, 1_642_000).GetAwaiter().GetResult();
        var fund = snapshot.AssetCategories.Single(c => c.Payload.SemanticCode == "asset_fund");
        service.UpdateAssetBalanceAsync(fund.Id, 2_000_000).GetAwaiter().GetResult();

        var viewModel = new AccountingViewModel(service);
        viewModel.PrepareAsync(autoSync: false).GetAwaiter().GetResult();
        Assert.Equal(2, viewModel.Goals.Count);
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
            viewModel.OpenGoalsCommand.Execute(null);
            Shot(phone, "accounting-phone-goals.png");
            viewModel.OpenAssetsCommand.Execute(null);
            Shot(phone, "accounting-phone-assets.png");
            viewModel.BackToListCommand.Execute(null);
            phone.Close();

            var desktop = new Window
            {
                Width = 1280,
                Height = 820,
                Content = new AccountingView { DataContext = viewModel },
            };
            desktop.Show();
            Shot(desktop, "accounting-desktop.png");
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
