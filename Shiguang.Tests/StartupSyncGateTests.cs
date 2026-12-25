using Shiguang.App.Services;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Startup sync gate (2026-12-23 user report: opening the app
/// immediately spun the sync icon every time): the app-open /
/// foreground automatic round runs only when local work is
/// pending or the last successful sync is stale. Just synced +
/// nothing pending = no round.
/// </summary>
[Collection("SyncSerial")]
public sealed class StartupSyncGateTests : IDisposable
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

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteDiaryRepository _diary;
    private readonly SqliteSyncStore _store;
    private readonly SyncCoordinator _coordinator;

    public StartupSyncGateTests()
    {
        Directory.CreateDirectory(_directory);
        var storage = new StorageOptions(Path.Combine(_directory, "shiguang.db"));
        _diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(_diary);
        _diary.EncryptionSession = session;
        _store = new SqliteSyncStore(storage);
        _coordinator = new SyncCoordinator(
            _store, session, new FakeCustody(), new WebDavRequestGate(),
            Path.Combine(_directory, "no-backup"),
            (_, _) => throw new InvalidOperationException("no transport in gate tests"),
            new SqliteSyncV4Store(storage));
    }

    [Fact]
    public async Task FreshSyncNothingPending_NotDue()
    {
        await _store.SetMetaAsync(SyncMetaKeys.LastSyncAtUtc,
            DateTimeOffset.UtcNow.ToString("O"));
        Assert.False(await _coordinator.IsAutomaticRoundDueAsync());
    }

    [Fact]
    public async Task StaleSync_Due()
    {
        await _store.SetMetaAsync(SyncMetaKeys.LastSyncAtUtc,
            (DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30)).ToString("O"));
        Assert.True(await _coordinator.IsAutomaticRoundDueAsync());
    }

    [Fact]
    public async Task NeverSynced_Due()
    {
        Assert.True(await _coordinator.IsAutomaticRoundDueAsync());
    }

    [Fact]
    public async Task FreshSyncButPendingWork_Due()
    {
        await _store.SetMetaAsync(SyncMetaKeys.LastSyncAtUtc,
            DateTimeOffset.UtcNow.ToString("O"));
        await _diary.SaveAsync(new DiaryEntry
        {
            Title = "pending",
            Content = "unsynced",
            DiaryDate = new DateOnly(2026, 12, 23),
        });
        Assert.True(await _store.PendingCountAsync() > 0);
        Assert.True(await _coordinator.IsAutomaticRoundDueAsync());
    }

    public void Dispose()
    {
        _coordinator.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // Temp cleanup best-effort.
        }
    }
}
