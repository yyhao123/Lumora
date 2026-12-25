using System.Security.Cryptography;
using Shiguang.App.Services;
using Shiguang.Core.Accounting;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Unified single-entry sync (user ruling 2026-12-19): one master
/// switch for diary + accounting + vault, one-time three-line
/// disclosure that cannot be skipped, migration that keeps
/// previously enabled lines running without losing data or
/// credentials, and master-off stopping all three lines. Vault
/// first join still needs master-password verification — the
/// master switch alone never sets its joined flag.
/// </summary>
public sealed class UnifiedSyncTests
{
    // ---- pure migration/state resolution ----

    [Fact]
    public void Resolve_NoLegacyLineOn_MasterOff()
    {
        var state = UnifiedSyncState.Resolve(null, null, null, false, false, false);
        Assert.False(state.MasterEnabled);
        Assert.False(state.DisclosureAcknowledged);
        Assert.False(state.IsLineAllowed(SyncLine.Diary));
        Assert.False(state.IsLineAllowed(SyncLine.Accounting));
        Assert.False(state.IsLineAllowed(SyncLine.Vault));
    }

    [Theory]
    [InlineData(true, false, false, SyncLine.Diary)]
    [InlineData(false, true, false, SyncLine.Accounting)]
    [InlineData(false, false, true, SyncLine.Vault)]
    public void Resolve_OneLegacyLineOn_MasterOnThatLineRunsOthersHeld(
        bool diary, bool accounting, bool vault, SyncLine legacyLine)
    {
        var state = UnifiedSyncState.Resolve(null, null, null, diary, accounting, vault);
        Assert.True(state.MasterEnabled);
        Assert.True(state.DisclosurePending);
        Assert.True(state.IsLineAllowed(legacyLine));
        foreach (var line in Enum.GetValues<SyncLine>().Where(l => l != legacyLine))
        {
            Assert.False(state.IsLineAllowed(line));
        }
    }

    [Fact]
    public void Resolve_AllLegacyLinesOn_DisclosureNotOwedAgain()
    {
        var state = UnifiedSyncState.Resolve(null, null, null, true, true, true);
        Assert.True(state.MasterEnabled);
        Assert.True(state.DisclosureAcknowledged);
        Assert.All(Enum.GetValues<SyncLine>(),
            line => Assert.True(state.IsLineAllowed(line)));
    }

    [Fact]
    public void Resolve_ExplicitMasterOff_WinsOverLegacyFlags()
    {
        var state = UnifiedSyncState.Resolve(
            "0", "1", "diary,accounting,vault", true, true, true);
        Assert.False(state.MasterEnabled);
        Assert.All(Enum.GetValues<SyncLine>(),
            line => Assert.False(state.IsLineAllowed(line)));
    }

    [Fact]
    public void Resolve_MasterOnAcked_AllLinesAllowed()
    {
        var state = UnifiedSyncState.Resolve("1", "1", "diary", true, false, false);
        Assert.True(state.MasterEnabled);
        Assert.False(state.DisclosurePending);
        Assert.All(Enum.GetValues<SyncLine>(),
            line => Assert.True(state.IsLineAllowed(line)));
    }

    // ---- coordinator integration over real stores ----

    private sealed class FakeCustody : IWebDavCredentialCustodyService
    {
        public WebDavCredentials? Credentials { get; set; }
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default)
        {
            Credentials = credentials;
            return Task.FromResult(WebDavCredentialStoreResult.Stored);
        }

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Credentials is null
                ? WebDavCredentialRetrieveResult.Fail(
                    WebDavCredentialRetrieveOutcome.NotStored)
                : new WebDavCredentialRetrieveResult(
                    WebDavCredentialRetrieveOutcome.Retrieved, Credentials));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            Credentials = null;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task Migration_ThenConfirm_ThenDisableAll_ThenReEnable()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var diaryRepository = new SqliteDiaryRepository(storage);
            var diarySession = new DiaryEncryptionSession(diaryRepository);
            diaryRepository.EncryptionSession = diarySession;
            await diarySession.SetupAsync("diary-password-42!", new VaultKdfParameters(
                MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
                Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
            Assert.True(diarySession.IsUnlocked);

            var syncStore = new SqliteSyncStore(storage);
            var server = new FakeWebDavServer();
            var custody = new FakeCustody
            {
                Credentials = new WebDavCredentials(
                    "https://dav.example.com/dav/", "user", "app-password"),
            };
            var gate = new WebDavRequestGate();
            using var diary = new SyncCoordinator(
                syncStore, diarySession, custody, gate,
                Path.Combine(directory, "no-backup"), (_, _) => server,
                new SqliteSyncV4Store(storage));
            var accountingService = new AccountingService(
                new SqliteAccountingStore(storage), diarySession);
            var accounting = new AccountingSyncCoordinator(
                accountingService, custody,
                _ => Task.FromResult(false), (_, _) => server);

            var vaultRepository = new SqlitePasswordVaultRepository(storage);
            var vaultStore = new SqliteVaultSyncStore(storage);
            var vaultSession = new VaultSession(vaultRepository);
            var cheap = new VaultKdfParameters(
                Shiguang.Core.VaultSync.VaultSyncCrypto.MinKdfMemoryKiB,
                Shiguang.Core.VaultSync.VaultSyncCrypto.MinKdfIterations,
                1, RandomNumberGenerator.GetBytes(16));
            var (material, vaultKey) = VaultCrypto.CreateVault(
                "vault-master-42!", cheap);
            var now = DateTimeOffset.UtcNow;
            var meta = new PasswordVaultMetaRecord(
                VaultSession.CurrentFormatVersion,
                material.KdfParameters.Serialize(),
                material.WrappedVaultKey,
                material.VerificationBlob,
                now, now);
            await vaultRepository.SaveMetaAsync(meta);
            await vaultSession.AdoptJoinedVaultAsync(meta, vaultKey);
            using var vault = new VaultSyncCoordinator(
                vaultStore, vaultRepository, vaultSession, custody, syncStore,
                (_, _) => server);

            // Legacy state: diary joined+enabled, vault enabled,
            // accounting never opted in (it holds no per-line
            // switch state; the unified gate is its only gate).
            await syncStore.SetMetaAsync(SyncMetaKeys.LibraryId, "library-1");
            await syncStore.SetMetaAsync(SyncMetaKeys.Enabled, "1");
            await vault.EnableAsync("vault-master-42!");

            var unified = new UnifiedSyncCoordinator(
                syncStore, diary, accounting, vault);
            await unified.InitializeAsync();

            // Migration: master on, disclosure owed, legacy lines
            // keep running, accounting held by the unified gate,
            // credentials untouched.
            Assert.True(unified.MasterEnabled);
            Assert.True(unified.DisclosurePending);
            Assert.True(unified.IsLineAllowed(SyncLine.Diary));
            Assert.True(unified.IsLineAllowed(SyncLine.Vault));
            Assert.False(unified.IsLineAllowed(SyncLine.Accounting));
            Assert.True(await vault.IsEnabledAsync());
            Assert.NotNull(custody.Credentials);
            Assert.Equal("1", await syncStore.GetMetaAsync(
                SyncMetaKeys.UnifiedEnabled));

            // Confirming the one-time disclosure un-holds accounting.
            await unified.ConfirmDisclosureAsync();
            Assert.False(unified.DisclosurePending);
            Assert.True(unified.IsLineAllowed(SyncLine.Accounting));
            Assert.True(diary.IsEnabled);

            // Master off stops all three lines; ack is retained.
            await unified.DisableAllAsync();
            Assert.False(unified.MasterEnabled);
            Assert.True(unified.DisclosureAcknowledged);
            Assert.False(diary.IsEnabled);
            Assert.False(unified.IsLineAllowed(SyncLine.Accounting));
            Assert.False(await vault.IsEnabledAsync());
            Assert.Equal("0", await syncStore.GetMetaAsync(
                SyncMetaKeys.UnifiedEnabled));

            // Re-enable without repeating disclosure: diary +
            // accounting on; vault stays unjoined until master
            // password verification (identity, not a switch).
            await unified.EnableAllAsync(disclosureConfirmed: false);
            Assert.True(unified.MasterEnabled);
            Assert.True(diary.IsEnabled);
            Assert.True(unified.IsLineAllowed(SyncLine.Accounting));
            Assert.False(await vault.IsEnabledAsync());
        }
        finally
        {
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
}
