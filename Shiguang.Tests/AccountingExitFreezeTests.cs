using Shiguang.App.ViewModels;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// 2026-12-23 记账退出卡死 regression: leaving the accounting page
/// awaited a full subtitle LoadAsync, which queued behind the
/// sync merge holding the accounting gate; the open command was
/// still executing, so the 记账 tile stayed grey. Open/close must
/// complete immediately even while the gate is held, and the
/// subtitle must come from the loaded snapshot with no store load.
/// </summary>
public sealed class AccountingExitFreezeTests
{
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

    private sealed class CountingAccountingStore : IAccountingStore
    {
        public Dictionary<Guid, AccountingEnvelopeDto> Rows { get; } = [];
        public Dictionary<string, string> Kv { get; } = [];
        public int LoadAllCount { get; private set; }

        /// <summary>When armed, LoadAll blocks until released — a sync merge holding the gate.</summary>
        public TaskCompletionSource? LoadGate { get; set; }

        public async Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(
            CancellationToken cancellationToken = default)
        {
            LoadAllCount++;
            if (LoadGate is { } gate)
            {
                await gate.Task;
            }

            return Rows.Values.Select(r => r.Clone()).ToList();
        }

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

    private static async Task<(AccountingService Service, CountingAccountingStore Store,
        DiaryEncryptionSession Session)> NewServiceAsync()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        var store = new CountingAccountingStore();
        return (new AccountingService(store, session), store, session);
    }

    private static AccountingPayloadDto TxThisMonth(long minor) => new()
    {
        LedgerId = AccountingService.DefaultLedgerId,
        TxType = AccountingTxType.Expense,
        AmountMinor = minor,
        OccurredOn = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd"),
        CategoryId = AccountingService.SeedCategoryId("food"),
        AccountId = AccountingService.DefaultAccountId,
    };

    [Fact]
    public async Task ProfileSubtitle_AfterPrepare_UsesSnapshotWithoutLoad()
    {
        var (service, store, session) = await NewServiceAsync();
        await service.LoadAsync();
        await service.SaveAsync(AccountingRecordKind.Transaction, null, TxThisMonth(1_234));

        var viewModel = new AccountingViewModel(service);
        await viewModel.PrepareAsync(autoSync: false);
        var loadsAfterPrepare = store.LoadAllCount;

        var subtitle = await viewModel.ProfileSubtitleAsync();
        Assert.Contains("12.34", subtitle);
        Assert.Equal(loadsAfterPrepare, store.LoadAllCount);
        Assert.Equal(subtitle, viewModel.TryProfileSubtitleFromSnapshot());
        Assert.Equal(loadsAfterPrepare, store.LoadAllCount);

        // Locked = zero amounts: the hint, never the amount, and
        // still no load.
        session.Lock();
        viewModel.ClearForLock();
        var locked = viewModel.TryProfileSubtitleFromSnapshot();
        Assert.NotNull(locked);
        Assert.DoesNotContain("12.34", locked);
        Assert.Equal(loadsAfterPrepare, store.LoadAllCount);
    }

    [Fact]
    public async Task OpenCloseReopen_WhileGateHeld_CompleteImmediately()
    {
        var (service, store, _) = await NewServiceAsync();
        await service.LoadAsync();
        await service.SaveAsync(AccountingRecordKind.Transaction, null, TxThisMonth(5_600));
        var accounting = new AccountingViewModel(service);
        var fixture = MobileShellFixture.Create(accounting: accounting);
        var shell = fixture.Shell;
        await MobileShellFixture.WaitUntilAsync(
            () => shell.BookGateState == BookGateState.NoEncryption, "shell init");

        // First open loads the snapshot in the background.
        shell.OpenAccountingCommand.Execute(null);
        Assert.True(shell.IsAccountingOpen);
        Assert.True(shell.OpenAccountingCommand.CanExecute(null));
        Assert.NotNull(shell.PendingAccountingPrepare);
        await shell.PendingAccountingPrepare!;
        shell.CloseAccountingCommand.Execute(null);
        Assert.False(shell.IsAccountingOpen);
        Assert.Contains("56.00", shell.AccountingSubtitle);

        // Now the store blocks like a sync merge holding the gate:
        // open, exit and reopen must all complete immediately and
        // the tile command must never stay grey.
        store.LoadGate = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            shell.OpenAccountingCommand.Execute(null);
            Assert.True(shell.IsAccountingOpen);
            Assert.True(shell.OpenAccountingCommand.CanExecute(null));

            shell.CloseAccountingCommand.Execute(null);
            Assert.False(shell.IsAccountingOpen);
            Assert.True(shell.OpenAccountingCommand.CanExecute(null));
            Assert.Contains("56.00", shell.AccountingSubtitle);

            shell.OpenAccountingCommand.Execute(null);
            Assert.True(shell.IsAccountingOpen);
            Assert.True(shell.OpenAccountingCommand.CanExecute(null));
        }
        finally
        {
            store.LoadGate.SetResult();
            store.LoadGate = null;
        }

        Assert.NotNull(shell.PendingAccountingPrepare);
        await shell.PendingAccountingPrepare!;
        shell.CloseAccountingCommand.Execute(null);
        Assert.False(shell.IsAccountingOpen);
        Assert.Contains("56.00", shell.AccountingSubtitle);
    }
}
