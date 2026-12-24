using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Mobile-width layout guard for the accounting surface: at 390px
/// (and a 360px small-phone width) the header row and the
/// quick-entry sheet must fit inside the screen. Regression: the
/// sheet was fixed Width=520 and the seven-column header overlapped
/// on a real phone.
/// </summary>
public sealed class AccountingLayoutTests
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
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>([]);
        public Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task<string?> GetKvAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
        public Task SetKvAsync(string key, string value, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    [HostedFact]
    public void Accounting_AtPhoneWidths_HeaderAndSheetFitScreen()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes])).GetAwaiter().GetResult();
        var viewModel = new AccountingViewModel(new AccountingService(new MemoryStore(), session));
        viewModel.PrepareAsync().GetAwaiter().GetResult();

        Session.Dispatch(() =>
        {
            foreach (var width in new[] { 390.0, 360.0 })
            {
                viewModel.SyncStatusText = "记账同步已开启";
                var view = new AccountingView { DataContext = viewModel };
                var window = new Window { Width = width, Height = 844, Content = view };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                foreach (var name in new[] { "MoreButton", "HideButton", "TitleText" })
                {
                    var button = view.GetVisualDescendants().OfType<Control>()
                        .Single(b => b.Name == name);
                    var bounds = button.Bounds;
                    var origin = button.TranslatePoint(new Point(0, 0), view)!.Value;
                    Assert.True(origin.X >= 0 && origin.X + bounds.Width <= width + 0.5,
                        $"{name} overflows at {width}px: x={origin.X} w={bounds.Width}");
                }

                // Sync is one small status line (tap = sync center)
                // and the asset/goal cards replace the desktop right
                // rail at phone widths; both must fit the screen.
                foreach (var name in new[] { "SyncStatusRow", "WealthCardsRow" })
                {
                    var control = view.GetVisualDescendants().OfType<Control>()
                        .Single(b => b.Name == name);
                    Assert.True(control.IsVisible, $"{name} hidden at {width}px");
                    var origin = control.TranslatePoint(new Point(0, 0), view)!.Value;
                    Assert.True(origin.X >= -0.5
                                && origin.X + control.Bounds.Width <= width + 0.5,
                        $"{name} overflows at {width}px: x={origin.X} w={control.Bounds.Width}");
                }

                viewModel.OpenQuickCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(viewModel.IsQuickOpen);
                var sheet = view.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "QuickSheet");
                Assert.True(sheet.Bounds.Width <= width + 0.5,
                    $"sheet {sheet.Bounds.Width}px wider than {width}px screen");
                var sheetOrigin = sheet.TranslatePoint(new Point(0, 0), view)!.Value;
                Assert.True(sheetOrigin.X >= -0.5 &&
                            sheetOrigin.X + sheet.Bounds.Width <= width + 0.5,
                    $"sheet clipped at {width}px: x={sheetOrigin.X} w={sheet.Bounds.Width}");
                viewModel.CloseQuickCommand.Execute(null);
                window.Close();
            }
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
