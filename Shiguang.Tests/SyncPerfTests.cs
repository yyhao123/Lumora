using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;

namespace Shiguang.Tests;

/// <summary>
/// First-sync performance pass (2026-12-21): existing-library
/// light probe, request-gate concurrency, and manual orphan
/// device inventory/deletion boundaries.
/// </summary>
public sealed class SyncPerfTests
{
    [Fact]
    public void RequestGate_DefaultConcurrencyIsFour()
    {
        Assert.Equal(4, WebDavRequestGate.DefaultMaxConcurrency);
    }

    [Fact]
    public async Task ExistingLibraryProbe_OneRequest_DerivesMode()
    {
        var server = new FakeWebDavServer();
        var marker = new SyncLibraryMarker
        {
            LibraryId = Guid.NewGuid().ToString("D"),
            KeyFingerprint = "fp",
            Mode = SyncMode.Sharded,
        };
        server.SeedCollection(SyncLayout.Root);
        server.SeedFile(
            SyncLayout.LibraryMarkerPath,
            SyncManifestCodec.SerializeLibraryMarker(marker));

        var result = await WebDavCapabilityProbe.TryExistingLibraryAsync(
            server, "binding");

        Assert.NotNull(result);
        Assert.Equal(SyncMode.Sharded, result!.DeterminedMode);
        Assert.False(result.IfMatchEnforced);
        Assert.True(result.PropFindDepth1Works);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task ExistingLibraryProbe_NoMarker_ReturnsNullForFullProbe()
    {
        var server = new FakeWebDavServer();

        var result = await WebDavCapabilityProbe.TryExistingLibraryAsync(
            server, "binding");

        Assert.Null(result);
        Assert.Equal(1, server.RequestCount);
    }

    [Fact]
    public async Task DeviceInventory_ListsAllLines_PhysicalDeletionDeferred()
    {
        var server = new FakeWebDavServer();
        var diaryCurrent = Guid.NewGuid().ToString("N");
        var diaryOrphan = Guid.NewGuid().ToString("N");
        var accountingCurrent = Guid.NewGuid().ToString("N");
        var accountingOrphan = Guid.NewGuid().ToString("N");
        var vaultCurrent = Guid.NewGuid().ToString("N");
        var vaultOrphan = Guid.NewGuid().ToString("N");
        // Pre-V2 accounting residue, seeded by literal path
        // (no layout symbols remain for it): bucket files for
        // the migrated orphan plus a residue-only identity.
        // It is never probed, listed or deleted — inventory
        // and background cleanup recognise V2 mirrors only.
        var residueOnly = Guid.NewGuid().ToString("N");
        var residueBucket =
            $"shiguang-sync/accounting/v1/devices/{accountingOrphan}/bucket-00.json";
        var residueOnlyBucket =
            $"shiguang-sync/accounting/v1/devices/{residueOnly}/bucket-00.json";

        foreach (var dir in new[]
                 {
                     SyncLayout.Root, SyncLayout.ShardsDirectory,
                     AccountingSyncLayout.Root, AccountingSyncLayout.V2Directory,
                     AccountingSyncLayout.V2DevicesDirectory,
                     "shiguang-sync/accounting/v1",
                     "shiguang-sync/accounting/v1/devices",
                     $"shiguang-sync/accounting/v1/devices/{accountingOrphan}",
                     $"shiguang-sync/accounting/v1/devices/{residueOnly}",
                     VaultSyncLayout.Root, VaultSyncLayout.V1Directory,
                     VaultSyncLayout.ShardsDirectory,
                 })
        {
            server.SeedCollection(dir);
        }

        server.SeedFile(SyncLayout.ShardPath(diaryCurrent), [1]);
        server.SeedFile(SyncLayout.ShardPath(diaryOrphan), [2]);
        server.SeedFile(
            AccountingSyncLayout.MirrorPath(accountingCurrent), [3, 3, 3]);
        server.SeedFile(
            AccountingSyncLayout.MirrorPath(accountingOrphan), [4, 4]);
        server.SeedFile(residueBucket, [5]);
        server.SeedFile(residueOnlyBucket, [6]);
        server.SeedFile(VaultSyncLayout.ShardPath(vaultCurrent), [7]);
        server.SeedFile(VaultSyncLayout.ShardPath(vaultOrphan), [8]);

        var devices = await SyncDeviceInventory.ListAsync(
            server, diaryCurrent, accountingCurrent, vaultCurrent);

        // Only the six V2-era identities list; the residue-only
        // identity is invisible and the migrated orphan lists
        // once, as its mirror alone.
        Assert.Equal(6, devices.Count);
        Assert.DoesNotContain(devices, d => d.DeviceId == residueOnly);
        Assert.All(
            devices.Where(d => d.Line == SyncDeviceLine.Diary),
            d => Assert.False(d.CanDelete));
        var orphanMirror = devices.Single(
            d => d.DeviceId == accountingOrphan);
        Assert.Equal(1, orphanMirror.FileCount);
        Assert.Equal(2, orphanMirror.TotalBytes);
        // Physical deletion deferred on every line (no
        // reliable conditional delete).
        Assert.False(orphanMirror.CanDelete);
        Assert.False(devices.Single(d => d.DeviceId == accountingCurrent).CanDelete);
        Assert.False(devices.Single(d => d.DeviceId == vaultOrphan).CanDelete);
        Assert.False(devices.Single(d => d.DeviceId == vaultCurrent).CanDelete);
        // Zero requests touched the pre-V2 tree.
        Assert.DoesNotContain(server.RequestLog,
            r => r.Contains("/accounting/v1/"));

        // Plain deletion is refused on every line, current
        // device and orphans alike.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncDeviceInventory.DeleteAsync(
                server, SyncDeviceLine.Diary, diaryOrphan, diaryCurrent));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncDeviceInventory.DeleteAsync(
                server, SyncDeviceLine.Accounting,
                accountingCurrent, accountingCurrent));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncDeviceInventory.DeleteAsync(
                server, SyncDeviceLine.Accounting,
                accountingOrphan, accountingCurrent));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SyncDeviceInventory.DeleteAsync(
                server, SyncDeviceLine.Vault, vaultOrphan, vaultCurrent));

        // Background orphan-mirror maintenance likewise sees
        // V2 mirrors only: first check observes the two mirror
        // identities (never the residue-only one), adopts
        // nothing yet, and spends zero V1 requests.
        var logBefore = server.RequestLog.Count;
        var cleanup = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, accountingCurrent, vaultCurrent, [], [],
            DateTimeOffset.UtcNow, budgetUsed: 0, budget: 500,
            lastActionAtUtc: null,
            accountingMergedAndPublished: true,
            vaultMergedAndPublished: true,
            electionOverride: true);
        Assert.False(cleanup.Acted);
        Assert.Equal(
            new[] { accountingCurrent, accountingOrphan }
                .OrderBy(id => id, StringComparer.Ordinal),
            cleanup.AccountingObservations.Select(o => o.DeviceId)
                .OrderBy(id => id, StringComparer.Ordinal));
        Assert.DoesNotContain(server.RequestLog.Skip(logBefore),
            r => r.Contains("/accounting/v1/"));

        // Residue and current files all stay exactly as seeded.
        Assert.True(server.Exists(residueBucket));
        Assert.True(server.Exists(residueOnlyBucket));
        Assert.True(server.Exists(
            AccountingSyncLayout.MirrorPath(accountingOrphan)));
        Assert.True(server.Exists(
            AccountingSyncLayout.MirrorPath(accountingCurrent)));
        Assert.True(server.Exists(VaultSyncLayout.ShardPath(vaultOrphan)));
        Assert.True(server.Exists(VaultSyncLayout.ShardPath(vaultCurrent)));
        Assert.True(server.Exists(SyncLayout.ShardPath(diaryOrphan)));
    }

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        private WebDavCredentials? _credentials;
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default)
        {
            _credentials = credentials;
            return Task.FromResult(WebDavCredentialStoreResult.Stored);
        }

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_credentials is null
                ? WebDavCredentialRetrieveResult.Fail(
                    WebDavCredentialRetrieveOutcome.NotStored)
                : new WebDavCredentialRetrieveResult(
                    WebDavCredentialRetrieveOutcome.Retrieved, _credentials));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            _credentials = null;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeExport : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(
            string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("/tmp/" + fileName);
    }

    [HostedFact]
    public async Task SyncDevicesSection_RendersRowsAndDeleteOnlyForOrphans()
    {
        // Wizard setup runs off the UI thread (its awaits would
        // deadlock a headless dispatch); only rendering is hosted.
        {
            var server = new FakeWebDavServer();
            var directory = Path.Combine(
                Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var encryption = new DiaryEncryptionSession(diary);
            diary.EncryptionSession = encryption;
            var store = new SqliteSyncStore(storage);
            var rebuildJob = new DiarySearchIndexRebuildJob(encryption, diary);
            diary.SearchIndexRebuildJob = rebuildJob;
            using var coordinator = new SyncCoordinator(
                store, encryption, new FakeCustody(), new WebDavRequestGate(),
                Path.Combine(directory, "no-backup"), (_, _) => server, rebuildJob);
            var viewModel = new SyncSettingsViewModel(
                coordinator, encryption, diary,
                new SqliteDiaryTagRepository(storage), new FakeExport());
            await encryption.SetupAsync(
                "library password alpha",
                new VaultKdfParameters(8192, 1, 1,
                    new byte[VaultKdfParameters.SaltSizeBytes]));
            viewModel.ServerUrl = "https://dav.example.com/dav/";
            viewModel.Username = "user@example.com";
            viewModel.AppPassword = "app-password";
            await viewModel.ConfigureCommand.ExecuteAsync(null);
            viewModel.DisclosureAcknowledged = true;
            await viewModel.ConfirmDisclosureCommand.ExecuteAsync(null);
            await viewModel.JoinInitializeCommand.ExecuteAsync(null);
            Assert.True(viewModel.IsStatusPage);
            Assert.True(viewModel.IsConfigured);

            viewModel.SyncDevices.Add(new SyncDeviceItemViewModel
            {
                Info = new SyncDeviceInfo(SyncDeviceLine.Diary, "diarydev1",
                    true, DateTimeOffset.UtcNow, 3, 1024, false),
                Title = "日记 · diarydev（本机）",
                Detail = "3 个文件 · 1.0 KB",
            });
            viewModel.SyncDevices.Add(new SyncDeviceItemViewModel
            {
                Info = new SyncDeviceInfo(SyncDeviceLine.Accounting, "orphandev2",
                    false, null, 12, 2048, true),
                Title = "记账 · orphande",
                Detail = "12 个文件 · 2.0 KB",
            });

            var session = HeadlessUnitTestSession.StartNew(
                typeof(LongPressShellAppBuilder));
            session.Dispatch(() =>
            {
            var view = new SyncSettingsView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 390, Height = 1600 };
            window.Show();
            Pump(400);
            var texts = view.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsVisible).Select(block => block.Text).ToList();
            Assert.Contains(texts, text => text is not null && text.Contains("同步设备"));
            Assert.Contains(texts, text => text is not null && text.Contains("orphande"));
            var deleteButtons = view.GetVisualDescendants().OfType<Button>()
                .Where(button => button.IsVisible
                    && button.Content is string content && content == "删除这台设备的副本")
                .ToList();
            Assert.True(deleteButtons.Count == 1,
                "buttons: " + string.Join(" | ", view
                    .GetVisualDescendants().OfType<Button>()
                    .Select(b => $"{b.Content} vis={b.IsVisible}")));

            var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            if (!string.IsNullOrEmpty(shotDir))
            {
                Directory.CreateDirectory(shotDir);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(shotDir, "mobile-sync-devices-390.png"));
            }

            window.Close();
            }, CancellationToken.None).GetAwaiter().GetResult();
        }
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
