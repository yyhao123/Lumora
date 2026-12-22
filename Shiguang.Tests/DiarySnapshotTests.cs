using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// P2-C diary bootstrap snapshot: disposable first-join cache.
/// The authoritative merge decides pulls; the snapshot only
/// supplies exact-version bytes. Every failure mode must
/// degrade to ordinary per-object GETs with identical local
/// results.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class DiarySnapshotTests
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
                DiaryDate = new DateOnly(2026, 12, 14),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public Task<SyncResult> SyncAsync() => Engine.SyncAsync(SyncTrigger.Manual);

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

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient server, Device? copyKeyFrom = null, bool snapshotEnabled = true)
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
            Engine = new SyncEngine(store, session, server, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                DiarySnapshotEnabled = snapshotEnabled,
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

    private static async Task<Device> CreateSourceAsync(
        FakeWebDavServer server, int entries, bool snapshotEnabled = true)
    {
        var a = await CreateDeviceAsync(server, snapshotEnabled: snapshotEnabled);
        for (var i = 0; i < entries; i++)
        {
            await a.WriteEntryAsync($"日记{i}", $"<p>正文{i}</p>");
        }

        var init = await a.Engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        return a;
    }

    private static async Task<Device> JoinAsync(
        FakeWebDavServer server, Device source, bool snapshotEnabled = true)
    {
        var device = await CreateDeviceAsync(
            server, copyKeyFrom: source, snapshotEnabled: snapshotEnabled);
        var adopt = await device.Engine.AdoptLibraryBindingAsync();
        Assert.Equal(SyncOutcome.Completed, adopt.Outcome);
        return device;
    }

    private static int CountRequests(
        FakeWebDavServer server, int from, Func<string, bool> predicate) =>
        server.RequestLog.Skip(from).Count(predicate);

    private static bool IsEntryVersionGet(string line) =>
        line.StartsWith($"GET {SyncLayout.EntriesDirectory}/", StringComparison.Ordinal);

    private static bool IsBootstrap(string line) =>
        line.Contains("/bootstrap/", StringComparison.Ordinal);

    [Fact]
    public async Task FirstJoin_FullHit_OnePackGetNoEntryGets()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12);
        Assert.Contains(server.RequestLog,
            line => line.StartsWith("PUT ", StringComparison.Ordinal) && IsBootstrap(line));

        using var b = await JoinAsync(server, a);
        var before = server.RequestLog.Count;
        var result = await b.SyncAsync();
        Assert.True(result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"{result.Outcome} {result.Detail}");
        Assert.Equal(12, (await b.Diary.ListAsync()).Count);
        Assert.Equal(0, CountRequests(server, before, IsEntryVersionGet));
        Assert.Equal(1, CountRequests(server, before,
            line => line.StartsWith("GET ", StringComparison.Ordinal)
                    && line.Contains("/pack-", StringComparison.Ordinal)));

        // Ordinary no-change sync never probes bootstrap.
        before = server.RequestLog.Count;
        var again = await b.SyncAsync();
        Assert.True(again.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange);
        Assert.Equal(0, CountRequests(server, before, IsBootstrap));
    }

    [Fact]
    public async Task SnapshotDisabled_FirstJoinDownloadsEveryEntry()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12, snapshotEnabled: false);
        Assert.DoesNotContain(server.RequestLog, IsBootstrap);

        using var b = await JoinAsync(server, a, snapshotEnabled: false);
        var before = server.RequestLog.Count;
        await b.SyncAsync();
        Assert.Equal(12, (await b.Diary.ListAsync()).Count);
        Assert.Equal(12, CountRequests(server, before, IsEntryVersionGet));
        Assert.Equal(0, CountRequests(server, before, IsBootstrap));
    }

    [Fact]
    public async Task TwoChangedAfterSnapshot_OnlyThoseTwoDownloaded()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12);
        var entries = await a.Diary.ListAsync();
        foreach (var entry in entries.Take(2))
        {
            entry.Content = "<p>改过了</p>";
            await a.Diary.SaveAsync(entry);
        }

        // Two changes are below the regeneration threshold and
        // inside the interval: the snapshot stays as published.
        var before = server.RequestLog.Count;
        await a.SyncAsync();
        Assert.Equal(0, CountRequests(server, before,
            line => line.StartsWith("PUT ", StringComparison.Ordinal) && IsBootstrap(line)));

        using var b = await JoinAsync(server, a);
        before = server.RequestLog.Count;
        await b.SyncAsync();
        var joined = await b.Diary.ListAsync();
        Assert.Equal(12, joined.Count);
        Assert.Equal(2, joined.Count(e => e.Content.Contains("改过了")));
        Assert.Equal(2, CountRequests(server, before, IsEntryVersionGet));
    }

    [Fact]
    public async Task CorruptPack_FallsBackToEntryGets_ContentIntact()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12);
        var packLine = server.RequestLog.First(
            line => line.StartsWith("PUT ", StringComparison.Ordinal)
                    && line.Contains("/pack-", StringComparison.Ordinal));
        var packPath = packLine[4..];
        var bytes = server.ReadRaw(packPath)!;
        bytes[^1] ^= 0xFF;
        server.Corrupt(packPath, bytes);

        using var b = await JoinAsync(server, a);
        var before = server.RequestLog.Count;
        var result = await b.SyncAsync();
        Assert.True(result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"{result.Outcome} {result.Detail}");
        Assert.Equal(12, (await b.Diary.ListAsync()).Count);
        Assert.Equal(12, CountRequests(server, before, IsEntryVersionGet));
    }

    [Fact]
    public async Task DeletedEntry_NotResurrectedFromSnapshot()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12);
        var victim = (await a.Diary.ListAsync())[0];
        await a.Diary.DeleteAsync(victim.Id);
        await a.Diary.DeletePermanentlyAsync(victim.Id);
        await a.SyncAsync();

        using var b = await JoinAsync(server, a);
        await b.SyncAsync();
        var joined = await b.Diary.ListAsync();
        Assert.Equal(11, joined.Count);
        Assert.DoesNotContain(joined, e => e.Id == victim.Id);
    }

    [Fact]
    public async Task Generation_NoChangeRoundDoesNotReupload()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12);
        var before = server.RequestLog.Count;
        var result = await a.SyncAsync();
        Assert.Equal(SyncOutcome.NoChange, result.Outcome);
        Assert.Equal(0, CountRequests(server, before, IsBootstrap));
    }

    [Fact]
    public async Task ConcurrentEdit_LastSyncWins_WithSnapshotPresent()
    {
        var server = new FakeWebDavServer();
        using var a = await CreateSourceAsync(server, 12);
        using var b = await JoinAsync(server, a);
        await b.SyncAsync();

        var aEntry = (await a.Diary.ListAsync())[0];
        aEntry.Content = "<p>A版</p>";
        await a.Diary.SaveAsync(aEntry);
        var bEntry = (await b.Diary.ListAsync()).First(e => e.Id == aEntry.Id);
        bEntry.Content = "<p>B版</p>";
        await b.Diary.SaveAsync(bEntry);

        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        var final = (await a.Diary.ListAsync()).First(e => e.Id == aEntry.Id);
        Assert.Contains("B版", final.Content);
    }

    [Fact]
    public void PackCodec_RejectsDuplicatesTruncationAndTampering()
    {
        var payload = new byte[] { 1, 2, 3, 4 };
        var (pack, index) = DiarySnapshot.BuildPack(
        [
            (SyncObjectType.Entry, Guid.NewGuid().ToString("D"),
                new string('a', 43), payload),
        ]);
        Assert.NotNull(DiarySnapshot.TryParsePack(pack, index));

        // Duplicate index key.
        Assert.Null(DiarySnapshot.TryParsePack(pack, [index[0], index[0]]));
        // Truncated.
        Assert.Null(DiarySnapshot.TryParsePack(pack[..^1], index));
        // Trailing garbage.
        Assert.Null(DiarySnapshot.TryParsePack([.. pack, 0], index));
        // Payload tamper (trailer/hash mismatch).
        var tampered = pack.ToArray();
        tampered[^33] ^= 0xFF;
        Assert.Null(DiarySnapshot.TryParsePack(tampered, index));
        // Index hash mismatch.
        var wrongIndex = new List<DiarySnapshotIndexEntry>
        {
            index[0] with { SemanticHash = new string('b', 43) },
        };
        Assert.Null(DiarySnapshot.TryParsePack(pack, wrongIndex));
    }

    [Fact]
    public void Policy_ThrottleDefaults()
    {
        var now = DateTimeOffset.UtcNow;
        // Below minimum objects: never.
        Assert.False(DiarySnapshotPolicy.ShouldGenerate(
            7, 8, null, 100, 4, now, TimeSpan.FromHours(1), TimeSpan.FromHours(24)));
        // First generation once enough objects exist.
        Assert.True(DiarySnapshotPolicy.ShouldGenerate(
            8, 8, null, 0, 4, now, TimeSpan.FromHours(1), TimeSpan.FromHours(24)));
        // Few changes inside the interval: wait.
        Assert.False(DiarySnapshotPolicy.ShouldGenerate(
            40, 8, now.AddMinutes(-30), 2, 4, now,
            TimeSpan.FromHours(1), TimeSpan.FromHours(24)));
        // Enough changes after the interval: regenerate.
        Assert.True(DiarySnapshotPolicy.ShouldGenerate(
            40, 8, now.AddHours(-2), 4, 4, now,
            TimeSpan.FromHours(1), TimeSpan.FromHours(24)));
        // Any change past the staleness cap: regenerate.
        Assert.True(DiarySnapshotPolicy.ShouldGenerate(
            40, 8, now.AddHours(-25), 1, 4, now,
            TimeSpan.FromHours(1), TimeSpan.FromHours(24)));
        // No changes: never, however old.
        Assert.False(DiarySnapshotPolicy.ShouldGenerate(
            40, 8, now.AddDays(-7), 0, 4, now,
            TimeSpan.FromHours(1), TimeSpan.FromHours(24)));
    }
}
