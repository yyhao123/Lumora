using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiguang.Core;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Core.VaultSync;

namespace Shiguang.Tests;

/// <summary>
/// Two-device simulation for vault WebDAV sync P1 against the
/// in-memory WebDAV server: enable/join, concurrent edit/delete,
/// foreign-vault refusal + destroy-join, tamper/rollback
/// fail-closed, meta (master-password) propagation and concurrent
/// change adjudication, KDF bounds.
/// </summary>
public sealed class VaultSyncEngineTests
{
    private const string MasterPassword = "correct horse battery staple 42!";

    // In-bounds but cheap Argon2id for tests (16 MiB / 2 / 1).
    private static VaultKdfParameters CheapKdf() => new(
        VaultSyncCrypto.MinKdfMemoryKiB,
        VaultSyncCrypto.MinKdfIterations,
        1,
        RandomNumberGenerator.GetBytes(16));

    private sealed class InMemoryVaultRepository : IPasswordVaultRepository
    {
        public PasswordVaultMetaRecord? Meta { get; set; }
        public Dictionary<Guid, PasswordEntryRecord> Entries { get; } = [];

        public Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken ct = default) =>
            Task.FromResult(Meta);

        public Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken ct = default)
        {
            Meta = meta;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(
                Entries.Values.Where(e => e.DeletedAt is null).ToList());

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(
            string entryType, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(
                Entries.Values
                    .Where(e => e.DeletedAt is null && e.EntryType == entryType).ToList());

        public Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(
                Entries.TryGetValue(id, out var entry) && entry.DeletedAt is null
                    ? entry : null);

        public Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken ct = default)
        {
            Entries[entry.Id] = entry;
            return Task.CompletedTask;
        }

        public Task SoftDeleteEntryAsync(
            Guid id, DateTimeOffset deletedAt, CancellationToken ct = default)
        {
            if (Entries.TryGetValue(id, out var entry))
            {
                entry.DeletedAt = deletedAt;
                entry.UpdatedAt = deletedAt;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PasswordEntryRecord>> ListAllEntriesAsync(
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(Entries.Values.ToList());

        public Task DestroyVaultAsync(CancellationToken ct = default)
        {
            Meta = null;
            Entries.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryVaultSyncStore(InMemoryVaultRepository repository)
        : IVaultSyncLocalStore
    {
        public Dictionary<Guid, VaultEntryVersionDto> States { get; } = [];
        public Dictionary<string, VaultConflictDto> Conflicts { get; } = [];
        public Dictionary<string, string> Kv { get; } = new(StringComparer.Ordinal);

        public Task<VaultSyncLocalState> LoadAsync(CancellationToken ct = default) =>
            Task.FromResult(new VaultSyncLocalState(
                States.Values.Select(s => s.Clone()).ToList(),
                Conflicts.Values.Select(c => c.Clone()).ToList(),
                new Dictionary<string, string>(Kv, StringComparer.Ordinal)));

        public Task ApplyAsync(VaultSyncApply apply, CancellationToken ct = default)
        {
            if (apply.WipeVaultFirst)
            {
                repository.Meta = null;
                repository.Entries.Clear();
                States.Clear();
                Conflicts.Clear();
                Kv.Clear();
            }

            foreach (var row in apply.EntryRows)
            {
                repository.Entries[row.Id] = row;
            }

            foreach (var state in apply.EntryStates)
            {
                States[state.EntryId] = state.Clone();
            }

            foreach (var conflict in apply.Conflicts)
            {
                Conflicts[conflict.ConflictId] = conflict.Clone();
            }

            if (apply.Meta is not null)
            {
                repository.Meta = apply.Meta;
            }

            foreach (var (key, value) in apply.Kv)
            {
                if (value is null)
                {
                    Kv.Remove(key);
                }
                else
                {
                    Kv[key] = value;
                }
            }

            return Task.CompletedTask;
        }

        public Task SetKvAsync(
            IReadOnlyDictionary<string, string?> values, CancellationToken ct = default) =>
            ApplyAsync(new VaultSyncApply
            {
                Kv = new Dictionary<string, string?>(values, StringComparer.Ordinal),
            }, ct);
    }

    private sealed class Device
    {
        public required InMemoryVaultRepository Repository { get; init; }
        public required InMemoryVaultSyncStore Store { get; init; }
        public required VaultSession Session { get; init; }
        public required VaultSyncEngine Engine { get; init; }

        public static Device Create(
            FakeWebDavServer server, Shiguang.Core.Sync.IWebDavClient? client = null)
        {
            var repository = new InMemoryVaultRepository();
            var store = new InMemoryVaultSyncStore(repository);
            var session = new VaultSession(repository);
            return new Device
            {
                Repository = repository,
                Store = store,
                Session = session,
                Engine = new VaultSyncEngine(client ?? server, store, repository, session),
            };
        }

        public async Task CreateVaultAsync(string password = MasterPassword)
        {
            var (material, vaultKey) = VaultCrypto.CreateVault(password, CheapKdf());
            var now = DateTimeOffset.UtcNow;
            var meta = new PasswordVaultMetaRecord(
                VaultSession.CurrentFormatVersion,
                material.KdfParameters.Serialize(),
                material.WrappedVaultKey,
                material.VerificationBlob,
                now, now);
            Repository.Meta = meta;
            await Session.AdoptJoinedVaultAsync(meta, vaultKey);
        }

        public Guid AddEntry(string title, string password)
        {
            var id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            Repository.Entries[id] = new PasswordEntryRecord
            {
                Id = id,
                EntryType = VaultEntryTypes.Login,
                CipherBlob = Session.EncryptPayload(new PasswordEntryPayload
                {
                    Title = title,
                    Username = "user@example.com",
                    Password = password,
                }.Serialize()),
                CreatedAt = now,
                UpdatedAt = now,
            };
            return id;
        }

        public void EditEntry(Guid id, string newPassword)
        {
            var row = Repository.Entries[id];
            var payload = PasswordEntryPayload.Deserialize(
                Session.DecryptPayload(row.CipherBlob));
            payload.Password = newPassword;
            row.CipherBlob = Session.EncryptPayload(payload.Serialize());
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }

        public string? ReadPassword(Guid id)
        {
            if (!Repository.Entries.TryGetValue(id, out var row) || row.DeletedAt is not null)
            {
                return null;
            }

            return PasswordEntryPayload.Deserialize(
                Session.DecryptPayload(row.CipherBlob)).Password;
        }
    }

    [Theory]
    [InlineData(404)]
    [InlineData(409)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task ListedDirectory_PutFailureOnlyRebuildsMissingParent(int status)
    {
        var server = new FakeWebDavServer();
        var phone = Device.Create(server);
        await phone.CreateVaultAsync();
        await phone.Engine.EnableAsync(MasterPassword);
        var before = server.RequestCount;
        var puts = 0;
        var meter = new MeasuredDavClient(server);
        meter.Before = async (method, path, token) =>
        {
            if (method != "PUT" || ++puts != 1) return;
            if (status is 404 or 409) await server.DeleteAsync(VaultSyncLayout.ShardsDirectory, token);
            throw new WebDavSyncException(WebDavSyncException.ClassifyStatus(status), method, status);
        };
        var fresh = Device.Create(server, meter);
        if (status is 404 or 409)
        {
            Assert.True((await fresh.Engine.JoinAsync(MasterPassword)).Published);
            Assert.Equal(2, puts);
            Assert.Equal(4, server.RequestLog.Skip(before).Count(r => r.StartsWith("MKCOL")));
        }
        else
        {
            await Assert.ThrowsAsync<VaultSyncException>(() => fresh.Engine.JoinAsync(MasterPassword));
            Assert.Equal(1, puts);
            Assert.DoesNotContain(server.RequestLog.Skip(before), r => r.StartsWith("MKCOL"));
        }
        Assert.Equal(0, meter.Active);
    }

    [Fact]
    public async Task EnableThenJoin_SecondDevicePullsEntries()
    {
        var server = new FakeWebDavServer();
        var phone = Device.Create(server);
        await phone.CreateVaultAsync();
        var id = phone.AddEntry("bank", "s3cret-one");
        var enableResult = await phone.Engine.EnableAsync(MasterPassword);
        Assert.True(enableResult.Published);
        Assert.Equal(1, enableResult.EntryCount);

        var desktop = Device.Create(server);
        var assessment = await desktop.Engine.AssessServerAsync();
        Assert.True(assessment.HasServerVault);
        var joinResult = await desktop.Engine.JoinAsync(MasterPassword);

        Assert.Equal(1, joinResult.EntryCount);
        Assert.Equal("s3cret-one", desktop.ReadPassword(id));
        Assert.True(desktop.Session.IsUnlocked);
    }

    [Fact]
    public async Task SequentialEdits_PropagateBothWays()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);
        b.EditEntry(id, "pw-2");
        await b.Engine.SyncNowAsync();

        var result = await a.Engine.SyncNowAsync();
        Assert.Equal("pw-2", a.ReadPassword(id));
        Assert.Equal(0, result.UnresolvedConflicts);
    }

    /// <summary>
    /// Injects a legitimate old-device write immediately after
    /// the final signature-recheck GET of its vault shard
    /// returns the old bytes (second GET of the candidate in
    /// one cleanup check).
    /// </summary>
    private sealed class InjectAfterRecheckClient(
        IWebDavClient inner, string targetPath, Func<Task> inject)
        : IWebDavClient
    {
        private int _targetGets;
        public List<string> DeletePaths { get; } = [];

        public string ServerBindingFingerprint =>
            inner.ServerBindingFingerprint;

        public async Task<WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default)
        {
            var result = await inner.GetAsync(path, cancellationToken);
            if (string.Equals(path, targetPath, StringComparison.Ordinal)
                && ++_targetGets == 2)
            {
                await inject();
            }

            return result;
        }

        public Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content,
            WebDavWriteCondition condition, string? contentType = null,
            CancellationToken cancellationToken = default) =>
            inner.PutAsync(path, content, condition, contentType, cancellationToken);

        public Task DeleteAsync(
            string path, CancellationToken cancellationToken = default)
        {
            DeletePaths.Add(path);
            return inner.DeleteAsync(path, cancellationToken);
        }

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
    public async Task OrphanCleanup_WriteAfterFinalRecheck_VaultShardSurvivesAndMerges()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);
        await b.Engine.SyncNowAsync();

        var aId = (await a.Store.LoadAsync()).Get(VaultSyncKeys.DeviceId)!;
        var bId = (await b.Store.LoadAsync()).Get(VaultSyncKeys.DeviceId)!;
        var now = DateTimeOffset.UtcNow.AddDays(40);

        var first = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, null, bId, [], [], now, 0, 500, null,
            accountingMergedAndPublished: false,
            vaultMergedAndPublished: true,
            electionOverride: true);
        Assert.False(first.Acted);
        var aged = first.VaultObservations
            .Select(o => o with { FirstSeenUtc = now.AddDays(-31) })
            .ToList();

        // A uploads a legitimate new entry after the final
        // signature recheck of its shard has returned the old
        // bytes. An unconditional DELETE here used to remove
        // exactly that write.
        Guid racedId = Guid.Empty;
        var wrapper = new InjectAfterRecheckClient(
            server, VaultSyncLayout.ShardPath(aId), async () =>
            {
                racedId = a.AddEntry("raced", "pw-raced");
                await a.Engine.SyncNowAsync();
            });
        var second = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            wrapper, null, bId, [], aged, now, 0, 500, null,
            accountingMergedAndPublished: false,
            vaultMergedAndPublished: true,
            electionOverride: true);

        Assert.True(second.Acted, second.Detail);
        Assert.Equal(SyncDeviceLine.Vault, second.Line);
        Assert.Equal(aId, second.AdoptedDeviceId);
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.True(second.PhysicalDeletionDeferred);
        Assert.Empty(wrapper.DeletePaths);
        Assert.True(server.Exists(VaultSyncLayout.ShardPath(aId)));

        // B merges the raced write on its next round.
        await b.Engine.SyncNowAsync();
        Assert.Equal("pw-raced", b.ReadPassword(racedId));
    }

    [Fact]
    public async Task ConcurrentEdits_ConflictCopyRetained_ResolutionPropagates()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        // Both edit offline, then sync.
        a.EditEntry(id, "pw-from-a");
        b.EditEntry(id, "pw-from-b");
        await a.Engine.SyncNowAsync();
        var bResult = await b.Engine.SyncNowAsync();
        var aResult = await a.Engine.SyncNowAsync();

        // Converged on the same winner, loser retained on both.
        Assert.Equal(a.ReadPassword(id), b.ReadPassword(id));
        Assert.Equal(1, bResult.UnresolvedConflicts);
        Assert.Equal(1, aResult.UnresolvedConflicts);
        var winnerPassword = a.ReadPassword(id);
        var loserPassword = winnerPassword == "pw-from-a" ? "pw-from-b" : "pw-from-a";

        // Adjudicate keep-loser on b; a must converge to it.
        var state = await b.Store.LoadAsync();
        var conflict = Assert.Single(
            state.Conflicts, c => c.State == VaultConflictState.Unresolved);
        await b.Engine.ResolveConflictAsync(conflict.ConflictId, keepLoser: true);
        await b.Engine.SyncNowAsync();
        var final = await a.Engine.SyncNowAsync();

        Assert.Equal(loserPassword, a.ReadPassword(id));
        Assert.Equal(loserPassword, b.ReadPassword(id));
        Assert.Equal(0, final.UnresolvedConflicts);
    }

    [Fact]
    public async Task DeleteVsConcurrentEdit_EditSurvivesWithNotice()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        await a.Repository.SoftDeleteEntryAsync(id, DateTimeOffset.UtcNow);
        b.EditEntry(id, "pw-new");
        await a.Engine.SyncNowAsync();
        var bResult = await b.Engine.SyncNowAsync();
        var aResult = await a.Engine.SyncNowAsync();

        Assert.Equal("pw-new", a.ReadPassword(id));
        Assert.Equal("pw-new", b.ReadPassword(id));
        Assert.True(bResult.DeleteVsEditNotices + aResult.DeleteVsEditNotices >= 1);
    }

    [Fact]
    public async Task SequentialDelete_TombstonePropagatesAndStays()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        await a.Repository.SoftDeleteEntryAsync(id, DateTimeOffset.UtcNow);
        await a.Engine.SyncNowAsync();
        await b.Engine.SyncNowAsync();
        Assert.Null(b.ReadPassword(id));

        // A stale third device joining later must not resurrect it.
        var c = Device.Create(server);
        await c.Engine.JoinAsync(MasterPassword);
        Assert.Null(c.ReadPassword(id));
        await c.Engine.SyncNowAsync();
        await a.Engine.SyncNowAsync();
        Assert.Null(a.ReadPassword(id));
    }

    [Fact]
    public async Task ForeignVault_EnableRefused_DestroyJoinWorks_WrongPasswordKeepsLocal()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var other = Device.Create(server);
        await other.CreateVaultAsync("a totally different master password!");
        var localId = other.AddEntry("local-only", "keep-me");

        var refused = await Assert.ThrowsAsync<VaultSyncException>(
            () => other.Engine.EnableAsync("a totally different master password!"));
        Assert.Equal(VaultSyncErrorKind.ForeignVault, refused.Kind);
        Assert.Equal("keep-me", other.ReadPassword(localId));

        // Wrong server password must not destroy the local vault.
        var wrong = await Assert.ThrowsAsync<VaultSyncException>(
            () => other.Engine.DestroyLocalAndJoinAsync(
                "not the password at all", "a totally different master password!"));
        Assert.Equal(VaultSyncErrorKind.WrongPassword, wrong.Kind);
        Assert.Equal("keep-me", other.ReadPassword(localId));

        // Wrong LOCAL password re-entry also refuses destruction.
        var wrongLocal = await Assert.ThrowsAsync<VaultSyncException>(
            () => other.Engine.DestroyLocalAndJoinAsync(
                MasterPassword, "not the local password"));
        Assert.Equal(VaultSyncErrorKind.WrongPassword, wrongLocal.Kind);
        Assert.Equal("keep-me", other.ReadPassword(localId));

        var joined = await other.Engine.DestroyLocalAndJoinAsync(
            MasterPassword, "a totally different master password!");
        Assert.Equal(1, joined.EntryCount);
        Assert.Null(other.ReadPassword(localId));
    }

    [Fact]
    public async Task TamperedShard_FailClosed_LocalUntouched()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        // Corrupt a's shard payload bytes on the server.
        // SeedFile (new ETag) models tampering via PUT: an
        // ETag-preserving change is indistinguishable from
        // "unchanged" and steady rounds skip it by design.
        var shardPath = server.RequestLog
            .Where(l => l.StartsWith("PUT ", StringComparison.Ordinal))
            .Select(l => l[4..])
            .First(p => p.Contains("/vault/v1/shards/", StringComparison.Ordinal));
        var raw = server.ReadRaw(shardPath)!;
        var shard = JsonSerializer.Deserialize(
            raw, VaultSyncJsonContext.Default.VaultShardDto)!;
        shard.Payload[^1] ^= 0xFF;
        server.SeedFile(shardPath, JsonSerializer.SerializeToUtf8Bytes(
            shard, VaultSyncJsonContext.Default.VaultShardDto));

        b.EditEntry(id, "pw-local");
        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => b.Engine.SyncNowAsync());
        Assert.Equal(VaultSyncErrorKind.Tampered, ex.Kind);
        Assert.Equal("pw-local", b.ReadPassword(id));
    }

    [Fact]
    public async Task HeaderTamper_FailsAadAuthentication()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        // Bump a's generation in the plaintext header only: AAD mismatch.
        var shardPath = server.RequestLog
            .Where(l => l.StartsWith("PUT ", StringComparison.Ordinal))
            .Select(l => l[4..])
            .First(p => p.Contains("/vault/v1/shards/", StringComparison.Ordinal));
        var shard = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        shard.Generation += 10;
        server.SeedFile(shardPath, JsonSerializer.SerializeToUtf8Bytes(
            shard, VaultSyncJsonContext.Default.VaultShardDto));

        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => b.Engine.SyncNowAsync());
        Assert.Equal(VaultSyncErrorKind.Tampered, ex.Kind);
    }

    [Fact]
    public async Task RolledBackShard_Refused()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        var shardPath = server.RequestLog
            .Where(l => l.StartsWith("PUT ", StringComparison.Ordinal))
            .Select(l => l[4..])
            .First(p => p.Contains("/vault/v1/shards/", StringComparison.Ordinal));
        var oldBytes = server.ReadRaw(shardPath)!;

        a.EditEntry(id, "pw-2");
        await a.Engine.SyncNowAsync();
        await b.Engine.SyncNowAsync();
        Assert.Equal("pw-2", b.ReadPassword(id));

        // Server restored from an old backup: a's shard goes backwards.
        server.SeedFile(shardPath, oldBytes);
        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => b.Engine.SyncNowAsync());
        Assert.Equal(VaultSyncErrorKind.Rollback, ex.Kind);
        Assert.Equal("pw-2", b.ReadPassword(id));
    }

    [Fact]
    public async Task MasterPasswordChange_PropagatesViaMetaGeneration()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        const string newPassword = "a brand new master password 99!";
        Assert.True(await a.Session.ChangeMasterPasswordAsync(MasterPassword, newPassword));
        await a.Engine.SyncNowAsync();

        var result = await b.Engine.SyncNowAsync();
        Assert.True(result.AdoptedRemoteMeta);
        Assert.Equal("pw-1", b.ReadPassword(id));

        // Next unlock on b needs the new password.
        b.Session.Lock();
        Assert.Equal(
            VaultUnlockResult.WrongPassword,
            await b.Session.UnlockAsync(MasterPassword));
        Assert.Equal(
            VaultUnlockResult.Success,
            await b.Session.UnlockAsync(newPassword));
    }

    [Fact]
    public async Task ConcurrentMasterPasswordChanges_RequireAdjudication()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        const string passwordA = "password chosen on device a!!";
        const string passwordB = "password chosen on device b!!";
        Assert.True(await a.Session.ChangeMasterPasswordAsync(MasterPassword, passwordA));
        Assert.True(await b.Session.ChangeMasterPasswordAsync(MasterPassword, passwordB));
        await a.Engine.SyncNowAsync();
        var bResult = await b.Engine.SyncNowAsync();
        Assert.True(bResult.MetaConflict);

        // b adjudicates by hash: keep theirs (a's password).
        var pending = VaultSyncPendingMeta.Candidates(await b.Store.LoadAsync());
        var theirs = Assert.Single(pending);
        var resolved = await b.Engine.ResolveMetaConflictAsync(
            VaultSyncCrypto.ComputeMetaHash(theirs));
        Assert.False(resolved.MetaConflict);
        b.Session.Lock();
        Assert.Equal(
            VaultUnlockResult.Success, await b.Session.UnlockAsync(passwordA));

        // a converges without a conflict of its own.
        var aResult = await a.Engine.SyncNowAsync();
        Assert.False(aResult.MetaConflict);
    }

    [Fact]
    public async Task JoinWithOutOfBoundsKdf_RefusedBeforeDerivation()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        // Rewrite the shard header meta with absurd Argon2 memory.
        var shardPath = server.RequestLog
            .Where(l => l.StartsWith("PUT ", StringComparison.Ordinal))
            .Select(l => l[4..])
            .First(p => p.Contains("/vault/v1/shards/", StringComparison.Ordinal));
        var shard = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        var parts = shard.Meta.KdfParameters.Split(':');
        parts[2] = (64 * 1024 * 1024).ToString(); // 64 GiB
        shard.Meta.KdfParameters = string.Join(':', parts);
        server.Corrupt(shardPath, JsonSerializer.SerializeToUtf8Bytes(
            shard, VaultSyncJsonContext.Default.VaultShardDto));

        var fresh = Device.Create(server);
        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => fresh.Engine.JoinAsync(MasterPassword));
        Assert.Equal(VaultSyncErrorKind.KdfOutOfBounds, ex.Kind);
        Assert.False(fresh.Session.HasVault);
    }

    [Fact]
    public async Task EnableWithWrongPassword_Refused_AndLockedSyncRefused()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");

        var wrong = await Assert.ThrowsAsync<VaultSyncException>(
            () => a.Engine.EnableAsync("not the master password"));
        Assert.Equal(VaultSyncErrorKind.WrongPassword, wrong.Kind);

        await a.Engine.EnableAsync(MasterPassword);
        a.Session.Lock();
        var locked = await Assert.ThrowsAsync<VaultSyncException>(
            () => a.Engine.SyncNowAsync());
        Assert.Equal(VaultSyncErrorKind.Locked, locked.Kind);
    }

    [Fact]
    public void WeakMasterPassword_StrongWarningVerdict()
    {
        Assert.True(VaultSyncCrypto.IsWeakMasterPassword("password1"));
        Assert.True(VaultSyncCrypto.IsWeakMasterPassword("abc12345"));
        Assert.False(VaultSyncCrypto.IsWeakMasterPassword(MasterPassword));
    }

    [Fact]
    public async Task SnapshotPayload_ServerSeesNoEntryMetadata()
    {
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("my-bank-title", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var shardPath = server.RequestLog
            .Where(l => l.StartsWith("PUT ", StringComparison.Ordinal))
            .Select(l => l[4..])
            .First(p => p.Contains("/vault/v1/shards/", StringComparison.Ordinal));
        var rawText = Encoding.UTF8.GetString(server.ReadRaw(shardPath)!);
        Assert.DoesNotContain("my-bank-title", rawText);
        Assert.DoesNotContain("login", rawText);
        Assert.DoesNotContain("user@example.com", rawText);
    }

    // ---- P1 review must-fix regression tests (M1/M3/M4/M5) ----

    /// <summary>Runs a hook once, mid-download (first shard listing).</summary>
    private sealed class HookClient(FakeWebDavServer inner, Action hook)
        : Shiguang.Core.Sync.IWebDavClient
    {
        private bool _fired;

        public Task<Shiguang.Core.Sync.WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.GetAsync(path, cancellationToken);

        public Task<Shiguang.Core.Sync.WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content,
            Shiguang.Core.Sync.WebDavWriteCondition condition,
            string? contentType = null,
            CancellationToken cancellationToken = default) =>
            inner.PutAsync(path, content, condition, contentType, cancellationToken);

        public Task DeleteAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(path, cancellationToken);

        public Task CreateCollectionAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.CreateCollectionAsync(path, cancellationToken);

        public Task<IReadOnlyList<Shiguang.Core.Sync.WebDavResourceEntry>> ListAsync(
            string path, CancellationToken cancellationToken = default)
        {
            if (!_fired && path.Contains("/vault/v1/shards", StringComparison.Ordinal))
            {
                _fired = true;
                hook();
            }

            return inner.ListAsync(path, cancellationToken);
        }

        public Task<Shiguang.Core.Sync.WebDavHeadResult> HeadAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.HeadAsync(path, cancellationToken);
    }

    private static async Task<string> OwnShardPathAsync(Device device)
    {
        var state = await device.Store.LoadAsync();
        return VaultSyncLayout.ShardPath(state.Get(VaultSyncKeys.DeviceId)!);
    }

    [Fact]
    public async Task OwnShardHeaderMetaTamper_RefusedBeforeMetaTrust()
    {
        // M1: own shard header meta tampered on the server must
        // fail AAD authentication, not feed DecideMeta.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var shardPath = await OwnShardPathAsync(a);
        var shard = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        shard.Meta.WrappedVaultKey[0] ^= 0xFF;
        server.Corrupt(shardPath, JsonSerializer.SerializeToUtf8Bytes(
            shard, VaultSyncJsonContext.Default.VaultShardDto));

        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => a.Engine.SyncNowAsync());
        Assert.Equal(VaultSyncErrorKind.Tampered, ex.Kind);
        Assert.Equal("pw-1", a.ReadPassword(id));
    }

    [Fact]
    public async Task OwnShardRollback_ForcesRepublish()
    {
        // M1: server restored to an older own shard (generation
        // below the locally reserved one) forces republish even
        // though local content is unchanged.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var shardPath = await OwnShardPathAsync(a);
        var gen1Bytes = server.ReadRaw(shardPath)!;

        a.EditEntry(id, "pw-2");
        await a.Engine.SyncNowAsync();
        var gen2 = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        Assert.Equal(2, gen2.Generation);

        server.Corrupt(shardPath, gen1Bytes);
        var result = await a.Engine.SyncNowAsync();
        Assert.True(result.Published);
        var republished = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        Assert.Equal(3, republished.Generation);
        Assert.Equal("pw-2", a.ReadPassword(id));
    }

    /// <summary>Clones a joined device's local state onto a hooked-client device.</summary>
    private static async Task<Device> CloneWithHookAsync(
        FakeWebDavServer server, Device source, Action<Device> hookAction)
    {
        Device? hooked = null;
        var hook = new HookClient(server, () => hookAction(hooked!));
        hooked = Device.Create(server, hook);
        hooked.Repository.Meta = source.Repository.Meta;
        foreach (var (key, value) in source.Repository.Entries)
        {
            hooked.Repository.Entries[key] = value;
        }

        foreach (var (key, value) in source.Store.States)
        {
            hooked.Store.States[key] = value;
        }

        foreach (var (key, value) in source.Store.Kv)
        {
            hooked.Store.Kv[key] = value;
        }

        await hooked.Session.AdoptJoinedVaultAsync(
            source.Repository.Meta!, ExtractVaultKey(source));
        return hooked;
    }

    [Fact]
    public async Task EditDuringDownload_RetriedNotOverwritten()
    {
        // M3: an edit landing while shards download must survive
        // Apply (bounded retry re-reconciles it) and publish.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        var hooked = await CloneWithHookAsync(
            server, b, d => d.EditEntry(id, "pw-edited-mid-round"));
        var result = await hooked.Engine.SyncNowAsync();
        Assert.True(result.Published);
        Assert.Equal("pw-edited-mid-round", hooked.ReadPassword(id));

        await a.Engine.SyncNowAsync();
        Assert.Equal("pw-edited-mid-round", a.ReadPassword(id));
    }

    private static byte[] ExtractVaultKey(Device device)
    {
        Assert.True(device.Session.TryCopyVaultKey(out var key));
        return key;
    }

    [Fact]
    public async Task LockDuringDownload_AbortsBeforeApply()
    {
        // M3: locking mid-round aborts before Apply; the remote
        // edit is not merged into a locked vault.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        var id = a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        a.EditEntry(id, "pw-2");
        await a.Engine.SyncNowAsync();

        var hooked = await CloneWithHookAsync(server, b, d => d.Session.Lock());
        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => hooked.Engine.SyncNowAsync());
        Assert.Equal(VaultSyncErrorKind.Locked, ex.Kind);

        Assert.Equal(
            VaultUnlockResult.Success, await hooked.Session.UnlockAsync(MasterPassword));
        Assert.Equal("pw-1", hooked.ReadPassword(id));
    }

    [Fact]
    public async Task JoinCorruptPayload_NoLocalVaultCreated()
    {
        // M4: payload dry-run happens before the local vault is
        // created; a corrupt server copy leaves no half-joined
        // local vault behind.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var shardPath = await OwnShardPathAsync(a);
        var shard = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        shard.Payload[^1] ^= 0xFF;
        server.Corrupt(shardPath, JsonSerializer.SerializeToUtf8Bytes(
            shard, VaultSyncJsonContext.Default.VaultShardDto));

        var fresh = Device.Create(server);
        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => fresh.Engine.JoinAsync(MasterPassword));
        Assert.Equal(VaultSyncErrorKind.Tampered, ex.Kind);
        Assert.False(fresh.Session.HasVault);
        Assert.Null(fresh.Repository.Meta);
        Assert.Empty(fresh.Repository.Entries);
    }

    [Fact]
    public async Task DestroyJoinCorruptPayload_LocalVaultPreserved()
    {
        // M4: dry-run before wipe — corrupt server payload must
        // not cost the local (foreign) vault.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);

        var shardPath = await OwnShardPathAsync(a);
        var shard = JsonSerializer.Deserialize(
            server.ReadRaw(shardPath)!, VaultSyncJsonContext.Default.VaultShardDto)!;
        shard.Payload[^1] ^= 0xFF;
        server.Corrupt(shardPath, JsonSerializer.SerializeToUtf8Bytes(
            shard, VaultSyncJsonContext.Default.VaultShardDto));

        var other = Device.Create(server);
        await other.CreateVaultAsync("a totally different master password!");
        var localId = other.AddEntry("local-only", "keep-me");

        var ex = await Assert.ThrowsAsync<VaultSyncException>(
            () => other.Engine.DestroyLocalAndJoinAsync(
                MasterPassword, "a totally different master password!"));
        Assert.Equal(VaultSyncErrorKind.Tampered, ex.Kind);
        Assert.Equal("keep-me", other.ReadPassword(localId));
    }

    [Fact]
    public async Task ThreeDevicesConcurrentPasswordChange_AllCandidatesAdjudicable()
    {
        // M5: three-way concurrent master-password change keeps
        // every candidate; adjudication by hash converges all.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);
        var c = Device.Create(server);
        await c.Engine.JoinAsync(MasterPassword);

        const string passwordA = "password chosen on device a!!";
        const string passwordB = "password chosen on device b!!";
        const string passwordC = "password chosen on device c!!";
        Assert.True(await a.Session.ChangeMasterPasswordAsync(MasterPassword, passwordA));
        Assert.True(await b.Session.ChangeMasterPasswordAsync(MasterPassword, passwordB));
        Assert.True(await c.Session.ChangeMasterPasswordAsync(MasterPassword, passwordC));
        await a.Engine.SyncNowAsync();
        var bResult = await b.Engine.SyncNowAsync();
        Assert.True(bResult.MetaConflict);
        var cResult = await c.Engine.SyncNowAsync();
        Assert.True(cResult.MetaConflict);

        // c sees BOTH remote candidates persisted, not just one.
        var pending = VaultSyncPendingMeta.Candidates(await c.Store.LoadAsync());
        Assert.Equal(2, pending.Count);

        // c adjudicates in favour of b's password by hash.
        var bMetaHash = VaultSyncCrypto.ComputeMetaHash(
            VaultMetaDto.FromRecord(b.Repository.Meta!));
        Assert.Contains(
            pending, m => VaultSyncCrypto.ComputeMetaHash(m) == bMetaHash);
        var resolved = await c.Engine.ResolveMetaConflictAsync(bMetaHash);
        Assert.False(resolved.MetaConflict);

        var aResult = await a.Engine.SyncNowAsync();
        Assert.False(aResult.MetaConflict);
        var bFinal = await b.Engine.SyncNowAsync();
        Assert.False(bFinal.MetaConflict);

        foreach (var device in new[] { a, b, c })
        {
            device.Session.Lock();
            Assert.Equal(
                VaultUnlockResult.Success,
                await device.Session.UnlockAsync(passwordB));
        }
    }

    [Fact]
    public async Task DestroyJoinAmbiguousMeta_RequiresChosenHash()
    {
        // M5: destroy-and-join with ambiguous server meta (same
        // new password chosen concurrently on two devices) must
        // refuse a silent pick and accept an explicit hash.
        var server = new FakeWebDavServer();
        var a = Device.Create(server);
        await a.CreateVaultAsync();
        a.AddEntry("mail", "pw-1");
        await a.Engine.EnableAsync(MasterPassword);
        var b = Device.Create(server);
        await b.Engine.JoinAsync(MasterPassword);

        const string sharedNew = "the same new password everywhere!!";
        Assert.True(await a.Session.ChangeMasterPasswordAsync(MasterPassword, sharedNew));
        Assert.True(await b.Session.ChangeMasterPasswordAsync(MasterPassword, sharedNew));
        await a.Engine.SyncNowAsync();
        await b.Engine.SyncNowAsync();

        var other = Device.Create(server);
        await other.CreateVaultAsync("a totally different master password!");
        var localId = other.AddEntry("local-only", "keep-me");

        var ambiguous = await Assert.ThrowsAsync<VaultSyncException>(
            () => other.Engine.DestroyLocalAndJoinAsync(
                sharedNew, "a totally different master password!"));
        Assert.Equal(VaultSyncErrorKind.MetaConflict, ambiguous.Kind);
        Assert.Equal("keep-me", other.ReadPassword(localId));

        var aMetaHash = VaultSyncCrypto.ComputeMetaHash(
            VaultMetaDto.FromRecord(a.Repository.Meta!));
        var joined = await other.Engine.DestroyLocalAndJoinAsync(
            sharedNew, "a totally different master password!", aMetaHash);
        Assert.Equal(1, joined.EntryCount);
        Assert.Null(other.ReadPassword(localId));
    }
}
