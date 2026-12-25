using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests.DiaryLayoutBenchmark;

/// <summary>
/// Runs Strategy R (real production SyncEngine + CurrentDiaryRemoteLayout)
/// in Sharded mode against the instrumented <see cref="BenchmarkDavServer"/>.
/// Supports both default snapshot enabled and snapshot disabled/missing.
/// </summary>
internal sealed class BaselineDevice : IDisposable
{
    public const string Password = "s3-benchmark-password";

    public required string Dir { get; init; }
    public required SqliteDiaryRepository Diary { get; init; }
    public required DiaryEncryptionSession Session { get; init; }
    public required SqliteSyncStore Store { get; init; }
    public required Guid DefaultBookId { get; init; }

    public SyncEngine CreateEngine(
        IWebDavClient client,
        VirtualTimeProvider clock,
        bool snapshotEnabled) =>
        new(Store, Session, client, new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(Dir, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            TimeProvider = clock,
            DiarySnapshotEnabled = snapshotEnabled,
            Layout = CurrentDiaryRemoteLayout.Instance,
        });

    private static VaultKdfParameters FastParams() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    public static async Task<BaselineDevice> CreateAsync(BaselineDevice? copyKeyFrom = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "Shiguang.S3Bench", Guid.NewGuid().ToString("N"));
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
            var unlock = await session.UnlockAsync(Password);
            Assert.Equal(DiaryUnlockResult.Success, unlock);
        }

        var defaultBook = await diary.GetDefaultBookAsync();
        return new BaselineDevice
        {
            Dir = dir,
            Diary = diary,
            Session = session,
            Store = store,
            DefaultBookId = defaultBook.Id,
        };
    }

    public async Task SeedEntriesAsync(IReadOnlyList<SyntheticDiary> entries)
    {
        foreach (var e in entries)
        {
            await Diary.SaveAsync(new DiaryEntry
            {
                Id = e.Id,
                BookId = DefaultBookId,
                Title = e.Title,
                Content = e.Body,
                DiaryDate = e.DiaryDate,
                CreatedAt = e.CreatedAt,
                UpdatedAt = e.UpdatedAt,
            });
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }
}
