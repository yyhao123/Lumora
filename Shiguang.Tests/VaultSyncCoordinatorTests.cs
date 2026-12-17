using System.Security.Cryptography;
using Shiguang.App.Services;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Core.VaultSync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// P1 review M2: the vault-sync coordinator must revalidate its
/// cached engine against custody credentials and the
/// insecure-http acknowledgement on every operation — diary-sync
/// reconfiguration must never leave vault sync talking to the
/// old endpoint with stale credentials.
/// </summary>
public sealed class VaultSyncCoordinatorTests
{
    private const string MasterPassword = "correct horse battery staple 42!";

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

    private sealed class TrackingClient(FakeWebDavServer inner)
        : IWebDavClient, IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;

        public Task<WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.GetAsync(path, cancellationToken);

        public Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content,
            WebDavWriteCondition condition, string? contentType = null,
            CancellationToken cancellationToken = default) =>
            inner.PutAsync(path, content, condition, contentType, cancellationToken);

        public Task DeleteAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(path, cancellationToken);

        public Task CreateCollectionAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.CreateCollectionAsync(path, cancellationToken);

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.ListAsync(path, cancellationToken);

        public Task<WebDavHeadResult> HeadAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.HeadAsync(path, cancellationToken);
    }

    [Fact]
    public async Task CredentialOrInsecureFlagChange_RebuildsEngineAndDisposesOldClient()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
            var repository = new SqlitePasswordVaultRepository(storage);
            var store = new SqliteVaultSyncStore(storage);
            var diaryStore = new SqliteSyncStore(storage);
            var session = new VaultSession(repository);

            // Local vault, cheap in-bounds KDF.
            var cheap = new VaultKdfParameters(
                VaultSyncCrypto.MinKdfMemoryKiB,
                VaultSyncCrypto.MinKdfIterations,
                1,
                RandomNumberGenerator.GetBytes(16));
            var (material, vaultKey) = VaultCrypto.CreateVault(MasterPassword, cheap);
            var now = DateTimeOffset.UtcNow;
            var meta = new PasswordVaultMetaRecord(
                VaultSession.CurrentFormatVersion,
                material.KdfParameters.Serialize(),
                material.WrappedVaultKey,
                material.VerificationBlob,
                now, now);
            await repository.SaveMetaAsync(meta);
            await session.AdoptJoinedVaultAsync(meta, vaultKey);

            var server1 = new FakeWebDavServer();
            var server2 = new FakeWebDavServer();
            var servers = new Queue<FakeWebDavServer>([server1, server2, server2]);
            var factoryCalls = new List<(WebDavCredentials Credentials, bool Insecure)>();
            var clients = new List<TrackingClient>();
            var custody = new FakeCustody
            {
                Credentials = new WebDavCredentials(
                    "https://one.example.com/dav/", "user", "pw-one"),
            };

            using var coordinator = new VaultSyncCoordinator(
                store, repository, session, custody, diaryStore,
                (credentials, insecure) =>
                {
                    factoryCalls.Add((credentials, insecure));
                    var client = new TrackingClient(servers.Dequeue());
                    clients.Add(client);
                    return client;
                });

            var enabled = await coordinator.EnableAsync(MasterPassword);
            Assert.True(enabled.Published);
            Assert.Single(factoryCalls);
            Assert.False(factoryCalls[0].Insecure);

            // Unchanged configuration: cached engine is reused.
            await coordinator.AssessServerAsync();
            Assert.Single(factoryCalls);
            Assert.False(clients[0].Disposed);

            // Diary-sync reconfigured to another server: the next
            // vault round must rebuild, dispose the old client,
            // and publish to the NEW server.
            custody.Credentials = new WebDavCredentials(
                "https://two.example.com/dav/", "user", "pw-two");
            var moved = await coordinator.SyncNowAsync();
            Assert.True(moved.Published);
            Assert.Equal(2, factoryCalls.Count);
            Assert.Equal("https://two.example.com/dav/", factoryCalls[1].Credentials.ServerUrl);
            Assert.True(clients[0].Disposed);
            Assert.False(clients[1].Disposed);
            Assert.Contains(
                server2.RequestLog,
                line => line.StartsWith("PUT ", StringComparison.Ordinal)
                        && line.Contains("/vault/v1/shards/", StringComparison.Ordinal));

            // Insecure-http acknowledgement flip also rebuilds.
            await diaryStore.SetMetaAsync(SyncMetaKeys.InsecureHttpAcknowledged, "1");
            await coordinator.AssessServerAsync();
            Assert.Equal(3, factoryCalls.Count);
            Assert.True(factoryCalls[2].Insecure);
            Assert.True(clients[1].Disposed);

            // Credentials cleared: engine dropped, old client
            // disposed, operation reports NotConfigured instead of
            // silently using the stale endpoint.
            custody.Credentials = null;
            var ex = await Assert.ThrowsAsync<VaultSyncException>(
                () => coordinator.AssessServerAsync());
            Assert.Equal(VaultSyncErrorKind.NotConfigured, ex.Kind);
            Assert.True(clients[2].Disposed);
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
