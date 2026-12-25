using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// S2 verification: diary merge/business logic is independent of
/// the concrete remote file layout. An alternate test-double
/// layout places every remote file under a different tree, and
/// both Central and Sharded modes produce the exact same semantic
/// hash and converge identically with zero writes to shiguang-sync/.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class DiaryRemoteLayoutTests
{
    private const string Password = "pw-layout-test";

    private sealed class AlternateLayout(string rootPrefix) : IDiaryRemoteLayout
    {
        public string Root => rootPrefix;
        public string LibraryMarkerPath => $"{rootPrefix}/meta/library.json";
        public string ManifestPath => $"{rootPrefix}/meta/manifest.json";
        public string ShardsDirectory => $"{rootPrefix}/meta/shards";
        public string EntriesDirectory => $"{rootPrefix}/objects/entries";
        public string TemplatesDirectory => $"{rootPrefix}/objects/templates";
        public string AttachmentsDirectory => $"{rootPrefix}/objects/blobs";
        public string BootstrapDirectory => $"{rootPrefix}/cache";

        public string ShardPath(string deviceId) => $"{ShardsDirectory}/{deviceId}.json";

        public string EntryVersionPath(Guid entryId, string semanticHash) =>
            $"{EntriesDirectory}/{entryId:N}/{semanticHash}.v";

        public string TemplateVersionPath(Guid templateId, string semanticHash) =>
            $"{TemplatesDirectory}/{templateId:N}/{semanticHash}.v";

        public string ObjectParentDirectory(string objectType) =>
            objectType == SyncObjectType.Entry ? EntriesDirectory : TemplatesDirectory;

        public string ObjectDirectory(string objectType, Guid id) =>
            $"{ObjectParentDirectory(objectType)}/{id:N}";

        public string ObjectVersionPath(string objectType, Guid id, string semanticHash) =>
            objectType == SyncObjectType.Entry
                ? EntryVersionPath(id, semanticHash)
                : TemplateVersionPath(id, semanticHash);

        public string AttachmentPath(string objectId) => $"{AttachmentsDirectory}/{objectId}.b";
        public string BootstrapDeviceDirectory(string deviceId) => $"{BootstrapDirectory}/{deviceId}";
        public string BootstrapHeadPath(string deviceId) => $"{BootstrapDeviceDirectory(deviceId)}/head.json";
        public string BootstrapPackPath(string deviceId, string packFile) => $"{BootstrapDeviceDirectory(deviceId)}/{packFile}";
    }

    private static VaultKdfParameters FastParams() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class Device : IDisposable
    {
        public required string Dir { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }

        public SyncEngine CreateEngine(IWebDavClient client, IDiaryRemoteLayout layout) =>
            new(Store, Session, client, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(Dir, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                DiarySnapshotEnabled = false,
                Layout = layout,
            });

        public static async Task<Device> CreateAsync(Device? copyKeyFrom = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var storage = new StorageOptions(Path.Combine(dir, "shiguang.db"));
            var diary = new SqliteDiaryRepository(storage);
            var session = new DiaryEncryptionSession(diary);
            diary.EncryptionSession = session;
            var store = new SqliteSyncStore(storage) { EncryptionSession = session };

            if (copyKeyFrom is null)
            {
                await session.SetupAsync(Password, FastParams());
            }
            else
            {
                var meta = await copyKeyFrom.Diary.GetMetaAsync();
                await diary.SaveMetaAsync(meta!);
                await session.InitializeAsync();
                Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
            }

            return new Device
            {
                Dir = dir,
                Diary = diary,
                Session = session,
                Store = store,
            };
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(SyncMode.Central)]
    [InlineData(SyncMode.Sharded)]
    public async Task SameLogicalObject_UnderAlternateLayout_ConvergesWithIdenticalSemanticHash(string mode)
    {
        var serverDefault = new FakeWebDavServer();
        var serverAlt = new FakeWebDavServer();
        var altLayout = new AlternateLayout("alt-storage/v99");

        using var senderDefault = await Device.CreateAsync();
        using var senderAlt = await Device.CreateAsync(copyKeyFrom: senderDefault);
        using var receiverAlt = await Device.CreateAsync(copyKeyFrom: senderDefault);

        var entryId = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        var defaultBook = await senderDefault.Diary.GetDefaultBookAsync();

        await senderDefault.Diary.SaveAsync(new DiaryEntry
        {
            Id = entryId,
            BookId = defaultBook.Id,
            Title = "Layout Independence",
            Content = "Same logical object regardless of path",
            DiaryDate = new DateOnly(2026, 12, 25),
            CreatedAt = created,
            UpdatedAt = created,
        });
        await senderAlt.Diary.SaveAsync(new DiaryEntry
        {
            Id = entryId,
            BookId = defaultBook.Id,
            Title = "Layout Independence",
            Content = "Same logical object regardless of path",
            DiaryDate = new DateOnly(2026, 12, 25),
            CreatedAt = created,
            UpdatedAt = created,
        });

        var initDefault = await senderDefault.CreateEngine(serverDefault, CurrentDiaryRemoteLayout.Instance)
            .InitializeLibraryAsync(mode);
        var initAlt = await senderAlt.CreateEngine(serverAlt, altLayout)
            .InitializeLibraryAsync(mode);
        Assert.Equal(SyncOutcome.Completed, initDefault.Outcome);
        Assert.Equal(SyncOutcome.Completed, initAlt.Outcome);

        // Alternate layout must never touch the default shiguang-sync/ prefix.
        Assert.DoesNotContain(serverAlt.RequestLog, line => line.Contains("shiguang-sync/", StringComparison.Ordinal));
        Assert.Contains(serverAlt.RequestLog, line => line.Contains("alt-storage/v99/", StringComparison.Ordinal));

        // Same logical object produces the exact same semantic hash across both layouts.
        var defaultState = (await senderDefault.Store.LoadSyncStatesAsync())
            .Single(s => s.ObjectType == SyncObjectType.Entry && s.ObjectId == entryId.ToString("D"));
        var altState = (await senderAlt.Store.LoadSyncStatesAsync())
            .Single(s => s.ObjectType == SyncObjectType.Entry && s.ObjectId == entryId.ToString("D"));
        Assert.Equal(defaultState.LastSyncedHash, altState.LastSyncedHash);

        // Receiver joins under the alternate layout and receives the entry identically.
        var receiverEngine = receiverAlt.CreateEngine(serverAlt, altLayout);
        var adopt = await receiverEngine.AdoptLibraryBindingAsync();
        Assert.Equal(SyncOutcome.Completed, adopt.Outcome);
        var pulled = await receiverEngine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, pulled.Outcome);

        var received = await receiverAlt.Diary.GetByIdAsync(entryId);
        Assert.NotNull(received);
        Assert.Equal("Layout Independence", received!.Title);
        Assert.Contains("Same logical object regardless of path", received.Content);

        // Subsequent idle sync must not treat the relocated object as a new version.
        var idleAlt = await receiverEngine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.NoChange, idleAlt.Outcome);
        Assert.Equal(0, idleAlt.Pushed);
        Assert.Equal(0, idleAlt.Pulled);
    }
}
