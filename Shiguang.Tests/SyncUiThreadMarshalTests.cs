using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Regression (macOS configure, 2026-12-19): coordinator
/// StateChanged fires on a thread-pool thread after the
/// probe chain's ConfigureAwait(false); the settings
/// view-model raised PropertyChanged inline there, touching
/// bound Avalonia objects off the UI thread ("The calling
/// thread cannot access this object because a different
/// thread owns it") and failing configuration. Handlers
/// must marshal through the context captured at
/// construction.
/// </summary>
public sealed class SyncUiThreadMarshalTests
{
    private sealed class QueueContext : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public int Pending
        {
            get { lock (_queue) { return _queue.Count; } }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_queue) { _queue.Enqueue((d, state)); }
        }

        public void PumpAll()
        {
            while (true)
            {
                (SendOrPostCallback Callback, object? State) item;
                lock (_queue)
                {
                    if (_queue.Count == 0)
                    {
                        return;
                    }

                    item = _queue.Dequeue();
                }

                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    item.Callback(item.State);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }
            }
        }
    }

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

    [Fact]
    public async Task CoordinatorStateChanged_FromBackground_MarshalsToCapturedContext()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var context = new QueueContext();
        var previous = SynchronizationContext.Current;
        SyncCoordinator coordinator;
        SyncSettingsViewModel viewModel;
        try
        {
            // Construct on the "UI" context, as the shells do.
            SynchronizationContext.SetSynchronizationContext(context);
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            coordinator = new SyncCoordinator(
                new SqliteSyncStore(storage), session, new FakeCustody(),
                new WebDavRequestGate(), Path.Combine(directory, "no-backup"),
                (_, _) => throw new InvalidOperationException("no client expected"),
                new SqliteSyncV4Store(storage));
            viewModel = new SyncSettingsViewModel(
                coordinator, session, diary,
                new SqliteDiaryTagRepository(storage), new FakeExport());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        using (coordinator)
        using (viewModel)
        {
            var propertyChanged = 0;
            viewModel.PropertyChanged += (_, _) =>
                Interlocked.Increment(ref propertyChanged);

            // SetEnabledAsync notifies after ConfigureAwait(false):
            // the event lands on a thread-pool thread.
            await Task.Run(() => coordinator.SetEnabledAsync(true));

            // Nothing may touch the view-model inline off-thread:
            // the refresh must be queued on the captured context.
            Assert.Equal(0, Volatile.Read(ref propertyChanged));
            Assert.True(context.Pending > 0);

            for (var i = 0; i < 50 && Volatile.Read(ref propertyChanged) == 0; i++)
            {
                context.PumpAll();
                await Task.Delay(10);
            }

            Assert.True(Volatile.Read(ref propertyChanged) > 0);
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // Temp cleanup best-effort.
        }
    }
}
