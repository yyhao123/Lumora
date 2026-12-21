using System.Security.Cryptography;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Accounting;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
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
public sealed class JoinVaultSyncTests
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
        FakeWebDavServer server, bool setupBook)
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
        var accounting = new AccountingSyncCoordinator(
            new AccountingService(new SqliteAccountingStore(storage), session),
            custody, _ => Task.FromResult(false), (_, _) => server);
        var unified = new UnifiedSyncCoordinator(
            store, coordinator, accounting, vaultSync);
        var device = new Device
        {
            DirectoryPath = directory,
            Diary = diary,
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

        if (setupBook)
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
    private static async Task<Device> CreatePhoneWithVaultAsync(FakeWebDavServer server)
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
