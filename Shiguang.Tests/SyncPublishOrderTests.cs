using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Publish-order adjudication (schema 2, user ruling
/// 2026-12-15: last-sync wins, loser overwritten, no manual
/// conflict handling). Covers the architect must-fix list at
/// engine level: retry never re-stamps, legacy conflicts
/// convert to suppression keys and prune without resurrecting,
/// expired-device gate catches pre-horizon dirty versions,
/// written manifests carry schema 2 + seq stamps.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncPublishOrderTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }
        public required SyncEngine Engine { get; init; }

        public async Task<DiaryEntry> WriteEntryAsync(string title, string content)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = content,
                DiaryDate = new DateOnly(2026, 12, 15),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public async Task<SyncResult> SyncAsync() =>
            await Engine.SyncAsync(SyncTrigger.Manual);

        public void Dispose()
        {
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

    /// <summary>Decorator that fails manifest PUTs while armed (retry-stamp test).</summary>
    private sealed class ManifestPutBlocker(IWebDavClient inner) : IWebDavClient
    {
        public bool Armed { get; set; }

        public Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default) =>
            inner.GetAsync(path, cancellationToken);

        public Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
            string? contentType = null, CancellationToken cancellationToken = default)
        {
            if (Armed && path.Contains("manifest", StringComparison.OrdinalIgnoreCase))
            {
                throw new WebDavSyncException(WebDavErrorKind.NetworkError, "PUT");
            }

            return inner.PutAsync(path, content, condition, contentType, cancellationToken);
        }

        public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(path, cancellationToken);

        public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default) =>
            inner.CreateCollectionAsync(path, cancellationToken);

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken cancellationToken = default) =>
            inner.ListAsync(path, cancellationToken);

        public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default) =>
            inner.HeadAsync(path, cancellationToken);
    }

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient client, Device? copyKeyFrom = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var device = new Device
        {
            DirectoryPath = directory,
            Diary = diary,
            Session = session,
            Store = store,
            Engine = new SyncEngine(store, session, client, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
            }),
        };

        if (copyKeyFrom is null)
        {
            await session.SetupAsync(Password, FastParameters());
        }
        else
        {
            var meta = await copyKeyFrom.Diary.GetMetaAsync();
            await diary.SaveMetaAsync(meta!);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        }

        return device;
    }

    private static async Task<(Device A, Device B)> CreatePairAsync(FakeWebDavServer server)
    {
        var a = await CreateDeviceAsync(server);
        var init = await a.Engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        var b = await CreateDeviceAsync(server, copyKeyFrom: a);
        Assert.Equal(SyncOutcome.Completed,
            (await b.Engine.AdoptLibraryBindingAsync()).Outcome);
        await b.SyncAsync();
        await a.SyncAsync();
        return (a, b);
    }

    private static SyncManifest ReadManifest(FakeWebDavServer server) =>
        SyncManifestCodec.Deserialize(server.ReadRaw(SyncLayout.ManifestPath)!);

    private static void RewriteManifest(
        FakeWebDavServer server, Device signer, Func<SyncManifest, SyncManifest> mutate)
    {
        var raw = server.ReadRaw(SyncLayout.ManifestPath)!;
        var manifest = SyncManifestCodec.Deserialize(raw);
        var next = mutate(manifest) with
        {
            ManifestRevision = manifest.ManifestRevision + 1,
            PrevManifestHash = SyncKeyDerivation.Sha256Hex(raw),
            Hmac = null,
        };
        next = next with
        {
            Hmac = signer.Session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(next)),
        };
        server.SeedFile(SyncLayout.ManifestPath, SyncManifestCodec.Serialize(next));
    }

    [Fact]
    public async Task WrittenManifest_IsSchema3_DescriptorsStamped()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一篇", "<p>x</p>");
        await a.SyncAsync();

        var manifest = ReadManifest(server);
        Assert.Equal(3, manifest.SchemaVersion); // schema 3 = attachment encryption stage 2 wire format
        var descriptor = Assert.Single(manifest.Descriptors,
            d => d.ObjectType == SyncObjectType.Entry);
        Assert.True(descriptor.PublishSeq > 0);
    }

    [Fact]
    public async Task RetryAfterManifestFailure_ReusesStamp_NeverRestamps()
    {
        var server = new FakeWebDavServer();
        var blocker = new ManifestPutBlocker(server);
        using var a = await CreateDeviceAsync(blocker);
        var init = await a.Engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);

        var entry = await a.WriteEntryAsync("重试篇", "<p>v1</p>");
        blocker.Armed = true;
        var failed = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Failed, failed.Outcome);

        // The stamp was persisted before the failed commit.
        var stampsAfterFailure = await a.Store.GetMetaAsync(SyncMetaKeys.PublishSeqStamps);
        Assert.False(string.IsNullOrEmpty(stampsAfterFailure));

        blocker.Armed = false;
        var retried = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Completed, retried.Outcome);

        var descriptor = ReadManifest(server).Descriptors
            .Single(d => d.ObjectId == entry.Id.ToString("D"));
        // Same stamp book, same seq: the retry published the
        // originally stamped seq instead of a larger one.
        Assert.Equal(stampsAfterFailure,
            await a.Store.GetMetaAsync(SyncMetaKeys.PublishSeqStamps));
        Assert.Contains($":{descriptor.PublishSeq}\"", stampsAfterFailure);
    }

    [Fact]
    public async Task LegacyConflict_ConvertedToSuppression_ThenPruned()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("旧冲突篇", "<p>winner</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        var winnerHash = ReadManifest(server).Descriptors
            .Single(d => d.ObjectId == entry.Id.ToString("D")).SemanticHash;

        // A schema-1 era conflict record still sitting in the
        // manifest (loser file long gone).
        RewriteManifest(server, a, manifest => manifest with
        {
            Conflicts =
            [
                new SyncConflictRecord
                {
                    ObjectType = SyncObjectType.Entry,
                    ObjectId = entry.Id.ToString("D"),
                    WinnerHash = winnerHash,
                    LoserHash = "legacy-loser-hash",
                    LoserDeviceId = "legacy-device",
                    DetectedHlc = 1,
                },
            ],
        });

        await a.SyncAsync();
        var converted = ReadManifest(server);
        Assert.Empty(converted.Conflicts);
        var suppression = Assert.Single(converted.ResolvedConflicts);
        Assert.Equal("legacy-loser-hash", suppression.LoserHash);
        Assert.Empty(await a.Store.LoadConflictsAsync());

        // Next clean round prunes the suppression key; the
        // conflict never resurrects on either device.
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Empty(ReadManifest(server).ResolvedConflicts);
        Assert.Empty(ReadManifest(server).Conflicts);
        Assert.Empty(await b.Store.LoadConflictsAsync());
        Assert.Equal("<p>winner</p>", (await b.Diary.ListAsync())[0].Content);
    }

    [Fact]
    public async Task ExpiredGate_PreHorizonDirtyEdit_NotStampedOverCurrent()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>v1</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        // B edits offline; A moves the entry two versions on.
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 旧编辑</p>";
        await b.Diary.SaveAsync(bEntry);
        foreach (var version in new[] { "<p>v2</p>", "<p>v3</p>" })
        {
            var aEntry = (await a.Diary.ListAsync())[0];
            aEntry.Content = version;
            await a.Diary.SaveAsync(aEntry);
            await a.SyncAsync();
        }

        // Horizon advances past B's edit (tombstones elsewhere
        // expired while B was away).
        var futureHorizon =
            DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds() << 16;
        RewriteManifest(server, a, manifest => manifest with
        {
            TombstoneHorizon = futureHorizon,
        });

        // B must confirm as an expired device instead of its
        // stale edit being stamped over v3 silently.
        var gated = await b.SyncAsync();
        Assert.Equal(SyncOutcome.ExpiredDevice, gated.Outcome);
        Assert.Equal("<p>v3</p>", (await a.Diary.ListAsync())[0].Content);
    }

    [Fact]
    public async Task Central_TwoHopAncestor_LatePublishDoesNotRollBack()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>v1</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        // B offline-edits to exactly A's intermediate v2
        // (same semantic hash); A moves on to v3. B's local
        // version is a two-hop ancestor of the remote winner:
        // B must pull v3, not stamp v2 over it.
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>v2</p>";
        await b.Diary.SaveAsync(bEntry);
        foreach (var version in new[] { "<p>v2</p>", "<p>v3</p>" })
        {
            var aEntry = (await a.Diary.ListAsync())[0];
            aEntry.Content = version;
            await a.Diary.SaveAsync(aEntry);
            await a.SyncAsync();
        }

        await b.SyncAsync();
        Assert.Equal("<p>v3</p>", (await b.Diary.ListAsync())[0].Content);
        await a.SyncAsync();
        Assert.Equal("<p>v3</p>", (await a.Diary.ListAsync())[0].Content);
    }

    [Fact]
    public async Task Sharded_ExpiredGate_PreHorizonDirtyEdit_Gated()
    {
        var server = new FakeWebDavServer
        {
            IgnoreIfMatch = true,
            IgnoreIfNoneMatch = true,
            OmitGetETag = true,
        };
        using var a = await CreateDeviceAsync(server);
        await a.WriteEntryAsync("题", "<p>v1</p>");
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        using var b = await CreateDeviceAsync(server, copyKeyFrom: a);
        Assert.Equal(SyncJoinCase.SameKeyMerge,
            (await b.Engine.AssessJoinAsync()).Case);
        await b.Engine.MergeSameKeyAsync();
        await a.SyncAsync();
        await b.SyncAsync();

        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 旧编辑</p>";
        await b.Diary.SaveAsync(bEntry);
        foreach (var version in new[] { "<p>v2</p>", "<p>v3</p>" })
        {
            var aEntry = (await a.Diary.ListAsync())[0];
            aEntry.Content = version;
            await a.Diary.SaveAsync(aEntry);
            await a.SyncAsync();
        }

        // Horizon advances in A's shard past B's edit.
        var aId = (await a.Store.GetMetaAsync(SyncMetaKeys.DeviceId))!;
        var shardRaw = server.ReadRaw(SyncLayout.ShardPath(aId))!;
        var shard = SyncManifestCodec.Deserialize(shardRaw);
        var aged = shard with
        {
            TombstoneHorizon =
                DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds() << 16,
            ManifestRevision = shard.ManifestRevision + 1,
            PrevManifestHash = SyncKeyDerivation.Sha256Hex(shardRaw),
            Hmac = null,
        };
        aged = aged with
        {
            Hmac = a.Session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(aged)),
        };
        server.SeedFile(SyncLayout.ShardPath(aId), SyncManifestCodec.Serialize(aged));

        var gated = await b.SyncAsync();
        Assert.Equal(SyncOutcome.ExpiredDevice, gated.Outcome);
        Assert.Equal("<p>v3</p>", (await a.Diary.ListAsync())[0].Content);
    }
}
