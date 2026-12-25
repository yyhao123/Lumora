using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Regression (2026-12-24 device ANR): first-run resume-join
/// landed on the disclosure page and froze before the user
/// tapped continue. Root cause not device-proven; the prime
/// suspect chain was coordinator StateChanged bursts each
/// launching RefreshStatusAsync, ending in
/// OnPropertyChanged(string.Empty), which re-evaluated every
/// binding including disclosure list getters that rebuilt
/// ~35 long-text rows per refresh. The fix caches the lists,
/// coalesces refreshes single-flight, defers event-driven
/// refreshes while the disclosure page is up / busy, and
/// notifies only status properties. These tests pin the
/// bounded behaviour under a simulated event burst.
/// </summary>
public sealed class SyncDisclosureRefreshStormTests
{
    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialStoreResult.Stored);

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialRetrieveResult.Fail(
                WebDavCredentialRetrieveOutcome.NotStored));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class FakeExport : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(
            string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("/tmp/" + fileName);
    }

    private sealed record Fixture(
        string Directory,
        SyncCoordinator Coordinator,
        SyncSettingsViewModel ViewModel) : IDisposable
    {
        public void Dispose()
        {
            ViewModel.Dispose();
            Coordinator.Dispose();
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    private static Fixture Create()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        var coordinator = new SyncCoordinator(
            new SqliteSyncStore(storage), session, new FakeCustody(),
            new WebDavRequestGate(), Path.Combine(directory, "no-backup"),
            (_, _) => throw new InvalidOperationException("no client expected"),
            new SqliteSyncV4Store(storage));
        var viewModel = new SyncSettingsViewModel(
            coordinator, session, diary,
            new SqliteDiaryTagRepository(storage), new FakeExport());
        return new Fixture(directory, coordinator, viewModel);
    }

    /// <summary>Fire n coordinator StateChanged events synchronously.</summary>
    private static void BurstStateChanged(SyncCoordinator coordinator, int count)
    {
        // SetEditingSession notifies on every real change.
        for (var i = 0; i < count; i++)
        {
            coordinator.SetEditingSession(i % 2 == 0);
        }

        coordinator.SetEditingSession(false);
    }

    private static async Task SettleAsync(SyncSettingsViewModel viewModel)
    {
        var last = -1;
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(20);
            if (viewModel.StatusRefreshExecutionCount == last)
            {
                return;
            }

            last = viewModel.StatusRefreshExecutionCount;
        }
    }

    [Fact]
    public async Task DisclosurePage_EventBurst_ExecutesNoStatusRefresh_AndListsKeepIdentity()
    {
        using var fixture = Create();
        var viewModel = fixture.ViewModel;
        var blankNotifications = 0;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName))
            {
                Interlocked.Increment(ref blankNotifications);
            }
        };

        viewModel.Page = SyncPage.Disclosure;
        var ciphertext = viewModel.CiphertextLines;
        var plaintext = viewModel.PlaintextLines;
        var risk = viewModel.RiskLines;
        var accounting = viewModel.AccountingLines;
        var third = viewModel.ThirdLineLines;
        Assert.NotEmpty(ciphertext);
        Assert.NotEmpty(plaintext);

        BurstStateChanged(fixture.Coordinator, 50);
        await Task.Delay(200);

        // Deferred while disclosure is up: zero fetches, no
        // full-property refresh, cached lists untouched.
        Assert.Equal(0, viewModel.StatusRefreshExecutionCount);
        Assert.Equal(0, Volatile.Read(ref blankNotifications));
        Assert.Same(ciphertext, viewModel.CiphertextLines);
        Assert.Same(plaintext, viewModel.PlaintextLines);
        Assert.Same(risk, viewModel.RiskLines);
        Assert.Same(accounting, viewModel.AccountingLines);
        Assert.Same(third, viewModel.ThirdLineLines);

        // Leaving the disclosure page runs the deferred
        // refresh exactly once (bounded, not 50 times).
        viewModel.Page = SyncPage.Status;
        await SettleAsync(viewModel);
        Assert.Equal(1, viewModel.StatusRefreshExecutionCount);
        Assert.Equal(0, Volatile.Read(ref blankNotifications));
    }

    [Fact]
    public async Task StatusPage_EventBurst_CoalescesToBoundedRefreshes()
    {
        using var fixture = Create();
        var viewModel = fixture.ViewModel;
        var blankNotifications = 0;
        viewModel.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName))
            {
                Interlocked.Increment(ref blankNotifications);
            }
        };

        Assert.Equal(SyncPage.Status, viewModel.Page);
        BurstStateChanged(fixture.Coordinator, 50);
        // Event refreshes debounce 150 ms; wait past it.
        await Task.Delay(500);
        await SettleAsync(viewModel);

        // Single-flight + at most one queued rerun: a burst of
        // 50 events executes at most 2 fetches, and none of
        // them is a full-property (blank-name) refresh.
        Assert.InRange(viewModel.StatusRefreshExecutionCount, 1, 2);
        Assert.Equal(0, Volatile.Read(ref blankNotifications));
    }
}
