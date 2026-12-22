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
        public bool JoinCompletedFired { get; private set; }

        public void WatchJoinCompleted() =>
            ViewModel.JoinCompleted += (_, _) => JoinCompletedFired = true;

        public async Task ConfigureWizardAsync()
        {
            ViewModel.ServerUrl = "https://dav.example.com/dav/";
            ViewModel.Username = "user@example.com";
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
        var coordinator = new SyncCoordinator(
            store, session, custody, new WebDavRequestGate(),
            Path.Combine(directory, "no-backup"),
            (_, _) => server);
        var vaultRepository = new SqlitePasswordVaultRepository(storage);
        var vaultSession = new VaultSession(vaultRepository);
        var vaultSync = new VaultSyncCoordinator(
            new SqliteVaultSyncStore(storage), vaultRepository, vaultSession,
            custody, store, (_, _) => server);
        var service = new AccountingService(new SqliteAccountingStore(storage), session);
        var accounting = new AccountingSyncCoordinator(
            service,
            custody, _ => Task.FromResult(false), (_, _) => server);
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
        Assert.Equal(0, meter.Active);
        meter.Before = null;
        await phone.Unified.SyncAllAsync();
        Assert.False(phone.Unified.LastRoundIncomplete);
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
}
