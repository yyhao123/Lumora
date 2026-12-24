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
            foreach (var (width, height) in new[] { (390.0, 844.0), (360.0, 740.0) })
            {
                viewModel.SyncStatusText = "记账同步已开启";
                var view = new AccountingView { DataContext = viewModel };
                var window = new Window { Width = width, Height = height, Content = view };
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

                // One-screen contract (2026-12-24 device report):
                // no scrolling inside the sheet, and segmented /
                // amount / categories / fields / keypad / save /
                // cancel / save-and-new all inside the screen
                // height, keypad keys at least 44dp tall.
                // (ComboBox/TextBox templates carry their own
                // ScrollViewer; the sheet itself must not scroll.)
                Assert.DoesNotContain(sheet.GetVisualDescendants(),
                    v => v is ScrollViewer
                         && v.GetVisualAncestors()
                             .Any(a => a is ComboBox or TextBox) == false);
                void AssertFits(string name)
                {
                    var control = view.GetVisualDescendants().OfType<Control>()
                        .Single(b => b.Name == name);
                    Assert.True(control.IsVisible, $"{name} hidden at {width}x{height}");
                    var origin = control.TranslatePoint(new Point(0, 0), view)!.Value;
                    Assert.True(origin.Y >= -0.5
                                && origin.Y + control.Bounds.Height <= height + 0.5,
                        $"{name} clipped at {width}x{height}: " +
                        $"y={origin.Y} h={control.Bounds.Height}");
                }

                foreach (var name in new[]
                         {
                             "QuickAmountText", "QuickCategories", "QuickFields",
                             "QuickKeypad", "QuickSaveButton", "QuickCancelButton",
                             "QuickSaveNewButton",
                         })
                {
                    AssertFits(name);
                }

                var keypad = view.GetVisualDescendants().OfType<Grid>()
                    .Single(b => b.Name == "QuickKeypad");
                foreach (var key in keypad.Children.OfType<Button>())
                {
                    Assert.True(key.Bounds.Height >= 44 - 0.5,
                        $"keypad key {key.Content} only {key.Bounds.Height}dp " +
                        $"at {width}x{height}");
                }

                Assert.True(sheetOrigin.Y >= -0.5
                            && sheetOrigin.Y + sheet.Bounds.Height <= height + 0.5,
                    $"sheet taller than screen at {width}x{height}: " +
                    $"y={sheetOrigin.Y} h={sheet.Bounds.Height}");

                // Transfer mode swaps categories for the to-account
                // row; it must fit one screen too.
                viewModel.SetQuickTypeCommand.Execute("2");
                Dispatcher.UIThread.RunJobs();
                AssertFits("QuickSaveButton");
                AssertFits("QuickFields");
                viewModel.SetQuickTypeCommand.Execute("0");
                Dispatcher.UIThread.RunJobs();
                viewModel.CloseQuickCommand.Execute(null);
                window.Close();
            }
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
