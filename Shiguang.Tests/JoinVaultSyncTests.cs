using System.Security.Cryptography;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Accounting;
using Shiguang.Core.Entities;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Core.VaultSync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Join-sync also syncs the vault (user report 2026-12-21):
/// after a factory reset, joining sync pulled diary+accounting
/// but the password vault silently stayed behind because its
/// master-password verification entry hid in the vault page.
/// One master switch must mean everything syncs: the join flow
/// now detects a server vault and guides master-password
/// verification in-flow (skippable, with a persistent status
/// reminder), and a server without a vault changes nothing.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class JoinVaultSyncTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string DiaryPassword = "library password alpha";
    private const string MasterPassword = "vault master password 42!";

    private static VaultKdfParameters FastDiaryParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private static VaultKdfParameters CheapVaultKdf() => new(
        Shiguang.Core.VaultSync.VaultSyncCrypto.MinKdfMemoryKiB,
        Shiguang.Core.VaultSync.VaultSyncCrypto.MinKdfIterations,
        1,
        RandomNumberGenerator.GetBytes(16));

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

    private sealed class ServerSwitch(IWebDavClient server)
    {
        public IWebDavClient Current { get; set; } = server;
    }

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required FakeCustody Custody { get; init; }
        public required AccountingService Accounting { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }
        public required SyncCoordinator Coordinator { get; init; }
        public required SqlitePasswordVaultRepository VaultRepository { get; init; }
        public required VaultSession VaultSession { get; init; }
        public required VaultSyncCoordinator VaultSync { get; init; }
        public required UnifiedSyncCoordinator Unified { get; init; }
        public required SyncSettingsViewModel ViewModel { get; init; }
        public required StorageOptions Storage { get; init; }
        public required SqliteAttachmentRepository Attachments { get; init; }
        public required ServerSwitch Switch { get; init; }

        /// <summary>Point every line's client factory at another simulated directory.</summary>
        public void SwitchServer(IWebDavClient server) => Switch.Current = server;
        public bool JoinCompletedFired { get; private set; }

        public void WatchJoinCompleted() =>
            ViewModel.JoinCompleted += (_, _) => JoinCompletedFired = true;

        public async Task ConfigureWizardAsync(
            string username = "user@example.com",
            string serverUrl = "https://dav.example.com/dav/")
        {
            ViewModel.ServerUrl = serverUrl;
            ViewModel.Username = username;
            ViewModel.AppPassword = "app-password";
            await ViewModel.ConfigureCommand.ExecuteAsync(null);
            Assert.Equal(SyncPage.Disclosure, ViewModel.Page);
            ViewModel.DisclosureAcknowledged = true;
            await ViewModel.ConfirmDisclosureCommand.ExecuteAsync(null);
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            VaultSync.Dispose();
            try
            {
                System.IO.Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient server, bool setupBook, Device? source = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var custody = new FakeCustody();
        var switcher = new ServerSwitch(server);
        var coordinator = new SyncCoordinator(
            store, session, custody, new WebDavRequestGate(),
            Path.Combine(directory, "no-backup"),
            (_, _) => switcher.Current);
        var vaultRepository = new SqlitePasswordVaultRepository(storage);
        var vaultSession = new VaultSession(vaultRepository);
        var vaultSync = new VaultSyncCoordinator(
            new SqliteVaultSyncStore(storage), vaultRepository, vaultSession,
            custody, store, (_, _) => switcher.Current);
        var service = new AccountingService(new SqliteAccountingStore(storage), session);
        var accounting = new AccountingSyncCoordinator(
            service,
            custody, _ => Task.FromResult(false), (_, _) => switcher.Current);
        var unified = new UnifiedSyncCoordinator(
            store, coordinator, accounting, vaultSync);
        var device = new Device
        {
            DirectoryPath = directory,
            Diary = diary,
            Accounting = service,
            Custody = custody,
            Session = session,
            Store = store,
            Coordinator = coordinator,
            VaultRepository = vaultRepository,
            VaultSession = vaultSession,
            VaultSync = vaultSync,
            Unified = unified,
            ViewModel = new SyncSettingsViewModel(
                coordinator, session, diary,
                new SqliteDiaryTagRepository(storage), new FakeExport(),
                unifiedSync: unified,
                vaultSync: vaultSync,
                vaultSession: vaultSession),
            Storage = storage,
            Attachments = new SqliteAttachmentRepository(storage),
            Switch = switcher,
        };
        device.WatchJoinCompleted();

        if (source is not null)
        {
            await diary.SaveMetaAsync((await source.Diary.GetMetaAsync())!);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(DiaryPassword));
        }
        else if (setupBook)
        {
            await session.SetupAsync(DiaryPassword, FastDiaryParameters());
        }
        else
        {
            // Factory-reset / first run: no book, no vault.
            await session.InitializeAsync();
            await vaultSession.InitializeAsync();
        }

        return device;
    }

    /// <summary>Phone: diary library initialized + vault created, enabled, published.</summary>
    private static async Task<Device> CreatePhoneWithVaultAsync(IWebDavClient server)
    {
        var phone = await CreateDeviceAsync(server, setupBook: true);
        await phone.Diary.SaveAsync(new DiaryEntry
        {
            Title = "第一篇",
            Content = "<p>正文一</p>",
            DiaryDate = new DateOnly(2026, 12, 14),
        });
        await phone.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinInitialize, phone.ViewModel.Page);
        await phone.ViewModel.JoinInitializeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, phone.ViewModel.Page);

        var (material, vaultKey) = VaultCrypto.CreateVault(
            MasterPassword, CheapVaultKdf());
        var now = DateTimeOffset.UtcNow;
        var meta = new PasswordVaultMetaRecord(
            VaultSession.CurrentFormatVersion,
            material.KdfParameters.Serialize(),
            material.WrappedVaultKey,
            material.VerificationBlob,
            now, now);
        await phone.VaultRepository.SaveMetaAsync(meta);
        await phone.VaultSession.AdoptJoinedVaultAsync(meta, vaultKey);
        await phone.VaultRepository.SaveEntryAsync(new PasswordEntryRecord
        {
            Id = Guid.NewGuid(),
            EntryType = VaultEntryTypes.Login,
            CipherBlob = phone.VaultSession.EncryptPayload(
                new PasswordEntryPayload
                {
                    Title = "bank",
                    Username = "user@example.com",
                    Password = "s3cret-one",
                }.Serialize()),
            CreatedAt = now,
            UpdatedAt = now,
        });
        await phone.VaultSync.EnableAsync(MasterPassword);
        Assert.True(await phone.VaultSync.IsEnabledAsync());
        return phone;
    }

    private static async Task<Device> JoinDiaryFromFreshDeviceAsync(
        FakeWebDavServer server)
    {
        var fresh = await CreateDeviceAsync(server, setupBook: false);
        await fresh.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinEmpty, fresh.ViewModel.Page);
        fresh.ViewModel.LibraryPassword = DiaryPassword;
        await fresh.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        return fresh;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThreeLines_OnlyTwoSpeculativeReads_RecheckBinding(bool changeBinding)
    {
        var server = new FakeWebDavServer { IgnoreIfMatch = true, OmitAllETags = true };
        var meter = new MeasuredDavClient(server);
        using var phone = await CreatePhoneWithVaultAsync(meter);
        var reads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new System.Collections.Concurrent.ConcurrentBag<string>();
        meter.Start();
        meter.Before = async (method, path, token) =>
        {
            if (release.Task.IsCompleted) return;
            seen.Add(method + " " + path);
            if (seen.Count == 3) reads.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var round = phone.Unified.SyncAllAsync();
        try
        {
            await reads.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(3, seen.Count);
            Assert.Contains("PROPFIND " + SyncLayout.ShardsDirectory, seen);
            Assert.Contains("GET " + AccountingSyncLayout.V2ManifestPath, seen);
            Assert.Contains("PROPFIND " + VaultSyncLayout.ShardsDirectory, seen);
            if (changeBinding) await phone.Custody.ClearAsync();
        }
        finally { release.TrySetResult(); }
        await round;
        Assert.Equal(changeBinding, phone.Unified.LastRoundIncomplete);
        Assert.InRange(meter.Peak, 3, 4);
        Assert.Equal(0, meter.Active);
    }

    [Fact]
    public async Task ForgetServer_ResetsTransferStateOnly()
    {
        var server = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(server);
        await phone.Unified.SyncAllAsync();
        var accounting = phone.Accounting.Store;
        var id = await phone.Accounting.DeviceIdAsync();
        var count = (await accounting.LoadAllAsync()).Count;
        Assert.NotNull(await accounting.GetKvAsync(AccountingKvKeys.SyncV2PublishHash));
        await phone.Coordinator.ForgetServerAsync();
        Assert.Null(await accounting.GetKvAsync(AccountingKvKeys.SyncV2PublishHash));
        Assert.Null(await accounting.GetKvAsync(AccountingKvKeys.SyncV2Confirmed));
        Assert.Equal(id, await phone.Accounting.DeviceIdAsync());
        Assert.Equal(count, (await accounting.LoadAllAsync()).Count);
    }

    [Fact]
    public async Task MeasureWizard()
    {
        var server = new FakeWebDavServer
        {
            IgnoreIfMatch = true, IgnoreIfNoneMatch = true, OmitAllETags = true,
        };
        using var phone = await CreatePhoneWithVaultAsync(server);
        for (var i = 1; i < 40; i++)
        {
            await phone.Diary.SaveAsync(new DiaryEntry
            {
                Title = $"entry {i}", Content = "<p>test</p>", DiaryDate = new DateOnly(2026, 12, 14),
            });
        }
        await phone.Accounting.SetBudgetAsync(Guid.Empty, "2026-12", 100);
        await phone.Unified.SyncAllAsync();
        var meter = new MeasuredDavClient(server, simulateLatency: true);
        using var fresh = await CreateDeviceAsync(meter, false);
        meter.Start();
        await fresh.ConfigureWizardAsync();
        EventHandler? onReady = null;
        onReady = (_, _) =>
        {
            fresh.Coordinator.LocalDataChanged -= onReady;
            meter.Report("diary-local", output, reset: false);
        };
        fresh.Coordinator.LocalDataChanged += onReady;
        meter.Report("configure", output);
        fresh.ViewModel.LibraryPassword = DiaryPassword;
        await fresh.ViewModel.JoinEmptyCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);
        meter.Report("diary-ready", output);
        fresh.ViewModel.VaultMasterPassword = MasterPassword;
        await fresh.ViewModel.ConfirmVaultJoinCommand.ExecuteAsync(null);
        Assert.True(fresh.JoinCompletedFired);
        meter.Report("vault-done", output);
        var rows = await fresh.Diary.ListAsync();
        Assert.Equal(40, rows.Count);
        meter.Start();
        await fresh.Unified.SyncAllAsync();
        meter.Report("unchanged", output);
        var entry = (await fresh.Diary.GetByIdAsync(rows[0].Id))!;
        entry.Content = "<p>edited</p>";
        await fresh.Diary.SaveAsync(entry);
        meter.Start();
        await fresh.Unified.SyncAllAsync();
        meter.Report("edit", output);
        var transaction = new AccountingPayloadDto
        {
            LedgerId = AccountingService.DefaultLedgerId,
            TxType = AccountingTxType.Expense, AmountMinor = 100,
            OccurredOn = "2026-12-22", CategoryId = AccountingService.SeedCategoryId("food"),
            AccountId = AccountingService.DefaultAccountId,
        };
        var saved = await fresh.Accounting.SaveAsync(AccountingRecordKind.Transaction, null, transaction);
        meter.Start();
        await fresh.Unified.SyncAllAsync();
        meter.Report("account-seed-and-diary-maintenance", output);
        transaction.AmountMinor = 101;
        await fresh.Accounting.SaveAsync(AccountingRecordKind.Transaction, saved.Id, transaction);
        meter.Start();
        await fresh.Unified.SyncAllAsync();
        meter.Report("account-edit", output);

        using var copy = await CreateDeviceAsync(meter, false, phone);
        meter.Start();
        await copy.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinMerge, copy.ViewModel.Page);
        meter.Report("merge-config", output);
        await copy.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinVault, copy.ViewModel.Page);
        meter.Report("merge-ready", output);
        copy.ViewModel.VaultMasterPassword = MasterPassword;
        await copy.ViewModel.ConfirmVaultJoinCommand.ExecuteAsync(null);
        Assert.True(copy.JoinCompletedFired);
        meter.Report("merge-done", output);
    }

    [Fact]
    public async Task AccountingDenied_DoesNotReportUnifiedCompletion()
    {
        var server = new FakeWebDavServer();
        var meter = new MeasuredDavClient(server);
        using var phone = await CreatePhoneWithVaultAsync(meter);
        meter.Before = (method, path, _) => path == AccountingSyncLayout.V2ManifestPath
            ? Task.FromException(new WebDavSyncException(WebDavErrorKind.Forbidden, method, 403))
            : Task.CompletedTask;
        await phone.Unified.SyncAllAsync();
        Assert.True(phone.Unified.LastRoundIncomplete);
        Assert.Contains(UnifiedSyncIssue.AccountingFailed,
            phone.Unified.LastRoundIssues);
        Assert.Contains("记账", phone.ViewModel.PartialHeadlineText);
        Assert.Equal(0, meter.Active);
        meter.Before = null;
        await phone.Unified.SyncAllAsync();
        Assert.False(phone.Unified.LastRoundIncomplete);
    }

    [Fact]
    public async Task VaultLocked_IsExpectedDeferral_NotPartialSync()
    {
        // Regression (2026-12-23 device screenshot): diary+accounting
        // synced, pending 0, yet the status page said 部分同步尚未完成
        // forever — the vault is never remembered, so it is locked
        // during almost every round and its Locked exception was
        // aggregated as a failure.
        var server = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(server);
        phone.VaultSession.Lock();
        await phone.Unified.SyncAllAsync();
        Assert.False(phone.Unified.LastRoundIncomplete);
        Assert.Contains(UnifiedSyncIssue.VaultLocked,
            phone.Unified.LastRoundIssues);
        Assert.True(phone.ViewModel.VaultDeferredLocked);
        Assert.DoesNotContain("部分", phone.ViewModel.HeadlineText);
    }

    [Fact]
    public async Task Join_ServerVaultExists_RoutesToMasterPasswordStep_ThenPullsVault()
    {
        var server = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(server);
        using var fresh = await JoinDiaryFromFreshDeviceAsync(server);

        // Diary joined, but the flow does not finish: the vault
        // step comes next and JoinCompleted has not fired.
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);
        Assert.False(fresh.JoinCompletedFired);
        Assert.False(fresh.ViewModel.VaultJoinLocalExists);
        Assert.True(fresh.Unified.VaultJoinPending);
        Assert.False(await fresh.VaultSync.IsEnabledAsync());

        // Wrong master password: stay on the step, nothing joined.
        fresh.ViewModel.VaultMasterPassword = "wrong master password";
        await fresh.ViewModel.ConfirmVaultJoinCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);
        Assert.True(fresh.ViewModel.HasError);
        Assert.False(await fresh.VaultSync.IsEnabledAsync());
        Assert.False(fresh.JoinCompletedFired);

        // Correct master password: vault joins and pulls, flow completes.
        fresh.ViewModel.VaultMasterPassword = MasterPassword;
        await fresh.ViewModel.ConfirmVaultJoinCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, fresh.ViewModel.Page);
        Assert.True(fresh.JoinCompletedFired);
        Assert.True(await fresh.VaultSync.IsEnabledAsync());
        Assert.False(fresh.Unified.VaultJoinPending);
        Assert.False(fresh.ViewModel.ShowVaultJoinPending);
        Assert.True(fresh.VaultSession.HasVault);
        var entries = await fresh.VaultRepository.ListEntriesAsync();
        var entry = Assert.Single(entries);
        var payload = PasswordEntryPayload.Deserialize(
            fresh.VaultSession.DecryptPayload(entry.CipherBlob));
        Assert.Equal("bank", payload.Title);
        Assert.Equal("s3cret-one", payload.Password);
    }

    [Fact]
    public async Task Join_ServerVaultExists_Skip_KeepsPersistentReminder()
    {
        var server = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(server);
        using var fresh = await JoinDiaryFromFreshDeviceAsync(server);
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);

        fresh.ViewModel.SkipVaultJoinCommand.Execute(null);

        Assert.Equal(SyncPage.Status, fresh.ViewModel.Page);
        Assert.True(fresh.JoinCompletedFired);
        Assert.False(await fresh.VaultSync.IsEnabledAsync());
        // The reminder persists (meta + status banner), not silent.
        Assert.True(fresh.Unified.VaultJoinPending);
        Assert.Equal("1", await fresh.Store.GetMetaAsync(
            SyncMetaKeys.VaultJoinPending));
        Assert.True(fresh.ViewModel.ShowVaultJoinPending);

        // The reminder entry reopens the step; joining there clears it.
        await fresh.ViewModel.OpenVaultJoinCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);
        fresh.ViewModel.VaultMasterPassword = MasterPassword;
        await fresh.ViewModel.ConfirmVaultJoinCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, fresh.ViewModel.Page);
        Assert.True(await fresh.VaultSync.IsEnabledAsync());
        Assert.False(fresh.Unified.VaultJoinPending);
        Assert.Null(await fresh.Store.GetMetaAsync(
            SyncMetaKeys.VaultJoinPending));
    }

    [Fact]
    public async Task Join_NoServerVault_GoesStraightToStatus()
    {
        var server = new FakeWebDavServer();
        using var phone = await CreateDeviceAsync(server, setupBook: true);
        await phone.ConfigureWizardAsync();
        Assert.Equal(SyncPage.JoinInitialize, phone.ViewModel.Page);
        await phone.ViewModel.JoinInitializeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, phone.ViewModel.Page);
        Assert.True(phone.JoinCompletedFired);

        using var fresh = await JoinDiaryFromFreshDeviceAsync(server);
        Assert.Equal(SyncPage.Status, fresh.ViewModel.Page);
        Assert.True(fresh.JoinCompletedFired);
        Assert.False(fresh.Unified.VaultJoinPending);
        Assert.False(fresh.ViewModel.ShowVaultJoinPending);
    }
    /// <summary>Attachment image + accounting transaction, published on all lines.</summary>
    private static async Task<(Guid EntryId, byte[] Image)> EnrichAndSyncAllAsync(Device phone)
    {
        var entry = Assert.Single(await phone.Diary.ListAsync());
        var image = new byte[4096];
        new Random(7).NextBytes(image);
        await new AttachmentStorageService(phone.Storage, phone.Attachments, phone.Session)
            .SaveFileAsync(entry.Id, new MemoryStream(image), "photo.png", "image/png");
        await phone.Accounting.LoadAsync();
        await phone.Accounting.SaveAsync(
            AccountingRecordKind.Transaction, null, new AccountingPayloadDto
            {
                LedgerId = AccountingService.DefaultLedgerId,
                TxType = AccountingTxType.Expense, AmountMinor = 12345,
                OccurredOn = "2026-12-22", CategoryId = AccountingService.SeedCategoryId("food"),
                AccountId = AccountingService.DefaultAccountId,
            });
        await phone.Unified.SyncAllAsync();
        Assert.False(phone.Unified.LastRoundIncomplete);
        return (entry.Id, image);
    }

    private static async Task ForgetViaSettingsAsync(Device phone)
    {
        phone.ViewModel.AskForgetCommand.Execute(null);
        await phone.ViewModel.ConfirmForgetCommand.ExecuteAsync(null);
        Assert.False(phone.Coordinator.IsConfigured);
        Assert.False(await phone.VaultSync.IsEnabledAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // sharded tier (坚果云-style: If-Match ignored)
    public async Task ForgetThenInitializeEmptyDirectory_RepublishesAllLines_EmptyDeviceJoins(
        bool sharded)
    {
        var oldServer = new FakeWebDavServer { IgnoreIfMatch = sharded };
        using var phone = await CreatePhoneWithVaultAsync(oldServer);
        var (entryId, image) = await EnrichAndSyncAllAsync(phone);
        Assert.Contains(oldServer.RequestLog,
            r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"));
        var diaryDeviceId = await phone.Store.GetMetaAsync(SyncMetaKeys.DeviceId);
        var accountingDeviceId = await phone.Accounting.DeviceIdAsync();
        var vaultDeviceId = (await phone.VaultSync.LoadStateAsync())
            .Get(VaultSyncKeys.DeviceId);

        await ForgetViaSettingsAsync(phone);

        // New empty directory, explicit initialize through the
        // real settings wizard. Old baselines must not stop it.
        var newServer = new FakeWebDavServer { IgnoreIfMatch = sharded };
        phone.SwitchServer(newServer);
        await phone.ConfigureWizardAsync(serverUrl: "https://dav2.example.com/dav/");
        Assert.Equal(SyncPage.JoinInitialize, phone.ViewModel.Page);
        await phone.ViewModel.JoinInitializeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, phone.ViewModel.Page);
        Assert.True(phone.JoinCompletedFired);
        Assert.False(phone.Unified.LastRoundIncomplete);
        Assert.Equal(SyncOutcome.Completed, phone.Coordinator.LastResult?.Outcome);

        // Diary + attachment ciphertext + accounting + vault
        // all republished; identities preserved.
        Assert.True(newServer.Exists(SyncLayout.LibraryMarkerPath));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {SyncLayout.EntriesDirectory}/{entryId:D}/"));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"));
        Assert.True(newServer.Exists(AccountingSyncLayout.V2ManifestPath));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {AccountingSyncLayout.V2DevicesDirectory}/"));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {VaultSyncLayout.ShardsDirectory}/"));
        Assert.True(await phone.VaultSync.IsEnabledAsync());
        Assert.Equal(diaryDeviceId, await phone.Store.GetMetaAsync(SyncMetaKeys.DeviceId));
        Assert.Equal(accountingDeviceId, await phone.Accounting.DeviceIdAsync());
        Assert.Equal(vaultDeviceId, (await phone.VaultSync.LoadStateAsync())
            .Get(VaultSyncKeys.DeviceId));

        // Another empty device joins and receives body, image,
        // accounting and vault.
        using var fresh = await JoinDiaryFromFreshDeviceAsync(newServer);
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);
        fresh.ViewModel.VaultMasterPassword = MasterPassword;
        await fresh.ViewModel.ConfirmVaultJoinCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, fresh.ViewModel.Page);
        var joined = Assert.Single(await fresh.Diary.ListAsync());
        Assert.Equal("第一篇", joined.Title);
        Assert.Contains("正文一", joined.Content);
        var attachment = Assert.Single(
            await fresh.Attachments.ListByEntryAsync(entryId));
        var plain = await new AttachmentStorageService(
                fresh.Storage, fresh.Attachments, fresh.Session)
            .ReadAllBytesAsync(attachment);
        Assert.Equal(image, plain);
        var snapshot = await fresh.Accounting.LoadAsync();
        Assert.Contains(snapshot.Records,
            r => r.Payload.AmountMinor == 12345);
        var vaultEntry = Assert.Single(await fresh.VaultRepository.ListEntriesAsync());
        var payload = PasswordEntryPayload.Deserialize(
            fresh.VaultSession.DecryptPayload(vaultEntry.CipherBlob));
        Assert.Equal("bank", payload.Title);
    }

    [Fact]
    public async Task ForgetThenReconnectOriginal_ChangedCredentials_RetainsBaselines()
    {
        var server = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(server);
        var (entryId, _) = await EnrichAndSyncAllAsync(phone);
        var statesBefore = await phone.Store.LoadSyncStatesAsync();
        Assert.All(statesBefore, s => Assert.NotNull(s.LastSyncedHash));
        var knownBefore = await phone.Store.GetMetaAsync("knownAttachmentObjects");
        Assert.False(string.IsNullOrEmpty(knownBefore));

        await ForgetViaSettingsAsync(phone);
        // Forget alone must not drop baselines: reconnecting the
        // original library merges against them.
        Assert.Equal(statesBefore.Count,
            (await phone.Store.LoadSyncStatesAsync()).Count);

        // Slice by log position, not by PUT count: skipping
        // putsBefore entries of the whole log lands inside the
        // original initialization and counts its library /
        // entry / manifest PUTs as reconnect re-uploads.
        var logBefore = server.RequestLog.Count;
        await phone.ConfigureWizardAsync(username: "renamed@example.com");
        Assert.Equal(SyncPage.JoinMerge, phone.ViewModel.Page);
        await phone.ViewModel.JoinMergeCommand.ExecuteAsync(null);

        // Diary round is a no-change merge: no entry/attachment
        // re-upload, baselines untouched. (Accounting mirror
        // republication after forget is its own line's
        // confirmation rebuild and is not asserted here.)
        var newPuts = server.RequestLog.Skip(logBefore)
            .Where(r => r.StartsWith("PUT ")).ToList();
        Assert.DoesNotContain(newPuts,
            r => r == $"PUT {SyncLayout.LibraryMarkerPath}");
        Assert.DoesNotContain(newPuts,
            r => r == $"PUT {SyncLayout.ManifestPath}");
        Assert.DoesNotContain(newPuts,
            r => r.StartsWith($"PUT {SyncLayout.EntriesDirectory}/{entryId:D}/"));
        Assert.DoesNotContain(newPuts,
            r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"));
        var statesAfter = await phone.Store.LoadSyncStatesAsync();
        Assert.Equal(
            statesBefore.Select(s => (s.ObjectType, s.ObjectId, s.LastSyncedHash)).OrderBy(s => s),
            statesAfter.Select(s => (s.ObjectType, s.ObjectId, s.LastSyncedHash)).OrderBy(s => s));
        Assert.Equal(knownBefore,
            await phone.Store.GetMetaAsync("knownAttachmentObjects"));
    }

    /// <summary>Client that fails selected requests once (interruption simulation).</summary>
    private sealed class FailOnceClient(
        IWebDavClient inner, Func<string, string, bool> shouldFail) : IWebDavClient
    {
        private int _failed;
        public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

        private void MaybeFail(string method, string path)
        {
            if (shouldFail(method, path)
                && Interlocked.Exchange(ref _failed, 1) == 0)
            {
                throw new WebDavSyncException(
                    WebDavErrorKind.NetworkError, method, null);
            }
        }

        public Task<WebDavGetResult> GetAsync(string p, CancellationToken t = default)
        {
            MaybeFail("GET", p);
            return inner.GetAsync(p, t);
        }

        public Task<WebDavPutResult> PutAsync(
            string p, ReadOnlyMemory<byte> bytes, WebDavWriteCondition condition,
            string? contentType = null, CancellationToken t = default)
        {
            MaybeFail("PUT", p);
            return inner.PutAsync(p, bytes, condition, contentType, t);
        }

        public Task DeleteAsync(string p, CancellationToken t = default)
        {
            MaybeFail("DELETE", p);
            return inner.DeleteAsync(p, t);
        }

        public Task CreateCollectionAsync(string p, CancellationToken t = default)
        {
            MaybeFail("MKCOL", p);
            return inner.CreateCollectionAsync(p, t);
        }

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string p, CancellationToken t = default)
        {
            MaybeFail("PROPFIND", p);
            return inner.ListAsync(p, t);
        }

        public Task<WebDavHeadResult> HeadAsync(string p, CancellationToken t = default)
        {
            MaybeFail("HEAD", p);
            return inner.HeadAsync(p, t);
        }
    }

    private static SyncEngine DirectEngine(Device phone, IWebDavClient client) =>
        new(phone.Store, phone.Session, client, new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(phone.DirectoryPath, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            DiarySnapshotEnabled = false,
            MaxTransientRetries = 0,
        });

    [Fact]
    public async Task InitializeInterruptedAfterMarker_ResumeViaSettingsMerge_Republishes()
    {
        var oldServer = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(oldServer);
        await EnrichAndSyncAllAsync(phone);
        await ForgetViaSettingsAsync(phone);

        // Marker lands, read-back dies: transfer state not yet
        // reset, pending-initialization marker recorded.
        var newServer = new FakeWebDavServer();
        var markerPuts = 0;
        var failing = new FailOnceClient(newServer, (method, path) =>
            method == "GET" && path == SyncLayout.LibraryMarkerPath
            && Interlocked.Increment(ref markerPuts) > 1);
        await Assert.ThrowsAsync<WebDavSyncException>(
            () => DirectEngine(phone, failing).InitializeLibraryAsync());
        Assert.True(newServer.Exists(SyncLayout.LibraryMarkerPath));
        Assert.NotNull(await phone.Store.GetMetaAsync("initializePendingLibraryId"));
        Assert.All(await phone.Store.LoadSyncStatesAsync(),
            s => Assert.NotNull(s.LastSyncedHash)); // old baselines still there

        // Resume through the real settings entry: same-key
        // merge recognises our interrupted initialization,
        // resets transfer state and republishes every line.
        phone.SwitchServer(newServer);
        await phone.ConfigureWizardAsync(serverUrl: "https://dav2.example.com/dav/");
        Assert.Equal(SyncPage.JoinMerge, phone.ViewModel.Page);
        await phone.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, phone.ViewModel.Page);
        Assert.Null(await phone.Store.GetMetaAsync("initializePendingLibraryId"));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"));
        Assert.True(newServer.Exists(AccountingSyncLayout.V2ManifestPath));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {VaultSyncLayout.ShardsDirectory}/"));
        Assert.True(await phone.VaultSync.IsEnabledAsync());
    }

    [Fact]
    public async Task InitializeInterruptedPartialUpload_ResumeCompletes()
    {
        var oldServer = new FakeWebDavServer();
        using var phone = await CreatePhoneWithVaultAsync(oldServer);
        var (entryId, _) = await EnrichAndSyncAllAsync(phone);
        await ForgetViaSettingsAsync(phone);

        // Version files + attachment upload, manifest commit dies.
        var newServer = new FakeWebDavServer();
        var failing = new FailOnceClient(newServer, (method, path) =>
            method == "PUT" && path == SyncLayout.ManifestPath);
        var result = await DirectEngine(phone, failing).InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.Failed, result.Outcome);
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {SyncLayout.EntriesDirectory}/{entryId:D}/"));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"));
        Assert.False(newServer.Exists(SyncLayout.ManifestPath));

        // Resume through settings: bound already, merge round
        // redoes the commit idempotently and the other lines
        // publish too.
        phone.SwitchServer(newServer);
        await phone.ConfigureWizardAsync(serverUrl: "https://dav2.example.com/dav/");
        Assert.Equal(SyncPage.JoinMerge, phone.ViewModel.Page);
        await phone.ViewModel.JoinMergeCommand.ExecuteAsync(null);
        Assert.Equal(SyncPage.Status, phone.ViewModel.Page);
        Assert.True(newServer.Exists(SyncLayout.ManifestPath));
        Assert.True(newServer.Exists(AccountingSyncLayout.V2ManifestPath));
        Assert.Contains(newServer.RequestLog,
            r => r.StartsWith($"PUT {VaultSyncLayout.ShardsDirectory}/"));

        using var fresh = await JoinDiaryFromFreshDeviceAsync(newServer);
        Assert.Equal(SyncPage.JoinVault, fresh.ViewModel.Page);
        var joined = Assert.Single(await fresh.Diary.ListAsync());
        Assert.Contains("正文一", joined.Content);
        Assert.Single(await fresh.Attachments.ListByEntryAsync(entryId));
    }

}
