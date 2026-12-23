using System.Text.Json;
using Shiguang.Core;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Core.VaultSync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Background automatic old-device cleanup (2026-12-22, user
/// ruling: never ask the user to retire anything). Policy
/// gates (heartbeat, legacy-active, budget, daily slot,
/// election, joining round, accelerated pile-up), engine
/// housekeeping over the adopt-verify retirement (physical
/// deletion deferred: no reliable conditional delete, so a
/// write landing after the final hash recheck must survive
/// and merge), target-writes abort, two-executor race,
/// revival, and accounting/vault orphan-mirror adoption.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncAutoRetirementTests
{
    private const string Password = "correct horse battery staple";
    private static readonly DateTimeOffset Now =
        new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    // ---- policy ----

    private static AutoCleanupIdentity Identity(
        string id, double authoredDaysAgo = 60, bool capability = false,
        double? lastSeenDaysAgo = null) => new(
        id, "hash-" + id,
        Now.AddDays(-authoredDaysAgo), capability,
        lastSeenDaysAgo is { } days ? Now.AddDays(-days) : null);

    private static AutoCleanupObservation Observed(
        string id, double firstSeenDaysAgo, double? hashChangedDaysAgo = null) =>
        new(id, "hash-" + id, Now.AddDays(-firstSeenDaysAgo), Now,
            hashChangedDaysAgo is { } days ? Now.AddDays(-days) : null);

    private static AutoCleanupDecision Decide(
        IReadOnlyList<AutoCleanupIdentity> identities,
        IReadOnlyList<AutoCleanupObservation> observations,
        string own = "own", int budgetUsed = 0, int budget = 500,
        DateTimeOffset? lastAction = null, bool joining = false) =>
        AutoCleanupPolicy.Decide(
            identities, observations, own, Now, budgetUsed, budget,
            lastAction, joining, legacyGate: true);

    [Fact]
    public void Policy_FreshHeartbeat_PreventsRetirement()
    {
        var identities = new[]
        {
            Identity("own", capability: true, lastSeenDaysAgo: 0),
            // Signature stable for 60 days, but the device
            // stamped activity yesterday: alive, never retire.
            Identity("peer", capability: true, lastSeenDaysAgo: 1),
        };
        var decision = Decide(identities, [Observed("peer", 60)]);
        Assert.Null(decision.CandidateDeviceId);
        Assert.Equal(AutoCleanupSkipReason.NoCandidate, decision.Reason);
    }

    [Fact]
    public void Policy_LegacyActiveDevice_Blocks_ButEligibleOrphansDoNot()
    {
        var candidate = Identity("orphan");
        var activeLegacy = Identity("legacy", authoredDaysAgo: 2);
        var blocked = Decide(
            [Identity("own", capability: true, lastSeenDaysAgo: 0),
             candidate, activeLegacy],
            [Observed("orphan", 60), Observed("legacy", 2, hashChangedDaysAgo: 2)]);
        Assert.Null(blocked.CandidateDeviceId);
        Assert.Equal(
            AutoCleanupSkipReason.LegacyActiveDevice, blocked.Reason);

        // A second eligible legacy orphan does not block the
        // first — otherwise a reinstall pile-up could never
        // start clearing.
        var otherOrphan = Identity("orphan2", authoredDaysAgo: 50);
        var allowed = Decide(
            [Identity("own", capability: true, lastSeenDaysAgo: 0),
             candidate, otherOrphan],
            [Observed("orphan", 60), Observed("orphan2", 60)]);
        Assert.Equal("orphan", allowed.CandidateDeviceId);
    }

    [Fact]
    public void Policy_BudgetOverHalf_Skips()
    {
        var identities = new[]
        {
            Identity("own", capability: true, lastSeenDaysAgo: 0),
            Identity("orphan"),
        };
        var observations = new[] { Observed("orphan", 60) };
        Assert.Equal(
            AutoCleanupSkipReason.Budget,
            Decide(identities, observations, budgetUsed: 251).Reason);
        Assert.Equal(
            "orphan",
            Decide(identities, observations, budgetUsed: 250)
                .CandidateDeviceId);
    }

    [Fact]
    public void Policy_DailySlot_OnePerDay()
    {
        var identities = new[]
        {
            Identity("own", capability: true, lastSeenDaysAgo: 0),
            Identity("orphan"),
        };
        var observations = new[] { Observed("orphan", 60) };
        Assert.Equal(
            AutoCleanupSkipReason.DailySlotUsed,
            Decide(identities, observations, lastAction: Now.AddHours(-1))
                .Reason);
        Assert.Equal(
            "orphan",
            Decide(identities, observations, lastAction: Now.AddHours(-25))
                .CandidateDeviceId);
    }

    [Fact]
    public void Policy_Election_SmallestActiveExecutes()
    {
        var identities = new[]
        {
            Identity("bbb", capability: true, lastSeenDaysAgo: 0),
            Identity("aaa", capability: true, lastSeenDaysAgo: 3),
            Identity("orphan"),
        };
        var observations = new[] { Observed("orphan", 60) };
        var notElected = Decide(identities, observations, own: "bbb");
        Assert.Equal(AutoCleanupSkipReason.NotElected, notElected.Reason);
        Assert.False(notElected.Elected);

        var elected = Decide(identities, observations, own: "aaa");
        Assert.True(elected.Elected);
        Assert.Equal("orphan", elected.CandidateDeviceId);
    }

    [Fact]
    public void Policy_JoiningRound_NeverActs()
    {
        var decision = Decide(
            [Identity("own", capability: true, lastSeenDaysAgo: 0),
             Identity("orphan")],
            [Observed("orphan", 60)], joining: true);
        Assert.Equal(AutoCleanupSkipReason.JoiningRound, decision.Reason);
        Assert.Null(decision.CandidateDeviceId);
    }

    [Fact]
    public void Policy_CrowdedLine_AcceleratesToSevenDays_OldestFirst()
    {
        var young = Identity("young", authoredDaysAgo: 8);
        var old = Identity("old", authoredDaysAgo: 20);
        var crowd = new[]
        {
            Identity("own", capability: true, lastSeenDaysAgo: 0),
            Identity("peer", capability: true, lastSeenDaysAgo: 0),
            Identity("peer2", capability: true, lastSeenDaysAgo: 0),
            young, old,
        };
        var observations = new[] { Observed("young", 8), Observed("old", 8) };
        var decision = Decide(crowd, observations);
        Assert.True(decision.Accelerated);
        Assert.Equal("old", decision.CandidateDeviceId);

        // Same inactivity without the crowd: 30-day rule applies.
        var calm = Decide(
            [Identity("own", capability: true, lastSeenDaysAgo: 0), young],
            observations);
        Assert.False(calm.Accelerated);
        Assert.Null(calm.CandidateDeviceId);
    }

    [Fact]
    public void Observations_HashChangeRestartsClock_AbsentPruned()
    {
        var first = AutoCleanupPolicy.UpdateObservations(
            [], [Identity("a"), Identity("b")], Now.AddDays(-10));
        Assert.All(first, o => Assert.Null(o.HashChangedUtc));

        var changed = Identity("a") with { SignatureHash = "hash-a2" };
        var second = AutoCleanupPolicy.UpdateObservations(
            first, [changed], Now);
        var only = Assert.Single(second);
        Assert.Equal(Now, only.FirstSeenUtc);
        Assert.Equal(Now, only.HashChangedUtc);
    }

    // ---- engine housekeeping ----

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class OffsetTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() =>
            DateTimeOffset.UtcNow + offset;
    }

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
                DiaryDate = new DateOnly(2026, 12, 22),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public async Task<string> DeviceIdAsync() =>
            (await Store.GetMetaAsync(SyncMetaKeys.DeviceId))!;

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
        IWebDavClient client, Device? copyKeyFrom = null,
        TimeProvider? timeProvider = null, IWebDavRequestGate? gate = null,
        string? deviceId = null)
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
                TimeProvider = timeProvider ?? TimeProvider.System,
                DiarySnapshotEnabled = false,
            }, gate),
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
            Assert.Equal(
                DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        }

        if (deviceId is not null)
        {
            await store.SetMetaAsync(SyncMetaKeys.DeviceId, deviceId);
            var noBackup = Path.Combine(directory, "no-backup");
            System.IO.Directory.CreateDirectory(noBackup);
            await File.WriteAllTextAsync(
                Path.Combine(noBackup, "sync-device-id.txt"), deviceId);
        }

        return device;
    }

    private static FakeWebDavServer NutstoreLikeServer() => new()
    {
        IgnoreIfMatch = true,
        IgnoreIfNoneMatch = true,
        OmitGetETag = true,
    };

    private static async Task SeedObservationAsync(
        Device device, string targetId, string targetHash,
        DateTimeOffset firstSeen, DateTimeOffset? hashChanged = null)
    {
        var libraryId = (await device.Store.GetMetaAsync(SyncMetaKeys.LibraryId))!;
        var existing = await device.Store.GetMetaAsync(
            AutoCleanupKeys.Observations(libraryId, "diary"));
        var observations = string.IsNullOrEmpty(existing)
            ? new List<AutoCleanupObservation>()
            : JsonSerializer.Deserialize(
                existing, SyncJsonContext.Default.ListAutoCleanupObservation)!;
        observations.RemoveAll(o => o.DeviceId == targetId);
        observations.Add(new AutoCleanupObservation(
            targetId, targetHash, firstSeen, firstSeen, hashChanged));
        await device.Store.SetMetaAsync(
            AutoCleanupKeys.Observations(libraryId, "diary"),
            JsonSerializer.Serialize(
                observations, SyncJsonContext.Default.ListAutoCleanupObservation));
    }

    private static string ShardHash(FakeWebDavServer server, string deviceId) =>
        SyncKeyDerivation.Sha256Hex(server.ReadRaw(SyncLayout.ShardPath(deviceId))!);

    /// <summary>A authored an entry; B (40 days in the future) joined and pulled it.</summary>
    private static async Task<(Device A, Device B, DiaryEntry Entry)>
        CreateAgedPairAsync(
            FakeWebDavServer server, IWebDavRequestGate? gate = null,
            IWebDavClient? bClient = null)
    {
        var a = await CreateDeviceAsync(server);
        var init = await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        var entry = await a.WriteEntryAsync("旧篇", "<p>A 的日记</p>");
        await a.Engine.SyncAsync(SyncTrigger.Manual);

        var b = await CreateDeviceAsync(
            bClient ?? server, copyKeyFrom: a,
            timeProvider: new OffsetTimeProvider(TimeSpan.FromDays(40)),
            gate: gate);
        var merge = await b.Engine.MergeSameKeyAsync();
        Assert.True(merge.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"merge: {merge.Outcome} {merge.Detail}");
        return (a, b, entry);
    }

    [Fact]
    public async Task Housekeeping_RetiresInactiveShard_ThenRevivalWorks()
    {
        var server = NutstoreLikeServer();
        var (a, b, entry) = await CreateAgedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();

        await SeedObservationAsync(
            b, aId, ShardHash(server, aId),
            DateTimeOffset.UtcNow.AddDays(9)); // B-now minus 31 days
        await b.Engine.SyncAsync(SyncTrigger.Manual);
        var result = await b.Engine.RunAutoRetirementHousekeepingAsync();

        Assert.True(result.Acted, $"reason={result.Reason} {result.Detail}");
        Assert.Equal(aId, result.RetiredDeviceId);
        Assert.Equal(RetirementState.Adopted, result.State);
        Assert.True(result.PhysicalDeletionDeferred);
        // Adopted, not physically deleted: the shard stays and
        // keeps being read normally.
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Contains(await b.Diary.ListAsync(), e => e.Id == entry.Id);

        // Revival: A returns, writes past the retirement
        // record, and B merges the new entry.
        await a.WriteEntryAsync("复活篇", "<p>back</p>");
        var revive = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.True(
            revive.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"revive: {revive.Outcome} {revive.Detail}");
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        Assert.Contains(await a.Diary.ListAsync(), e => e.Id == entry.Id);
        await b.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Contains(await b.Diary.ListAsync(),
            e => e.Content == "<p>back</p>");
    }

    [Fact]
    public async Task Housekeeping_JoiningRound_ObservesOnly()
    {
        var server = NutstoreLikeServer();
        var (a, b, _) = await CreateAgedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();

        // Snapshot is still the joining round's; even a fully
        // aged observation must not act on it.
        await SeedObservationAsync(
            b, aId, ShardHash(server, aId),
            DateTimeOffset.UtcNow.AddDays(9));
        var result = await b.Engine.RunAutoRetirementHousekeepingAsync();
        Assert.False(result.Acted);
        Assert.Equal(AutoCleanupSkipReason.JoiningRound, result.Reason);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
    }

    [Fact]
    public async Task Housekeeping_BudgetOverHalf_Skips()
    {
        var server = NutstoreLikeServer();
        var gate = new WebDavRequestGate(budget: 10);
        gate.RestoreTimestamps(
            Enumerable.Repeat(DateTimeOffset.UtcNow, 6));
        var (a, b, _) = await CreateAgedPairAsync(server, gate);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();

        await SeedObservationAsync(
            b, aId, ShardHash(server, aId),
            DateTimeOffset.UtcNow.AddDays(9));
        await b.Engine.SyncAsync(SyncTrigger.Manual);
        var result = await b.Engine.RunAutoRetirementHousekeepingAsync();
        Assert.False(result.Acted);
        Assert.Equal(AutoCleanupSkipReason.Budget, result.Reason);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
    }

    [Fact]
    public async Task Housekeeping_TargetWritesAfterDecision_Aborts()
    {
        var server = NutstoreLikeServer();
        var (a, b, _) = await CreateAgedPairAsync(server);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();

        await SeedObservationAsync(
            b, aId, ShardHash(server, aId),
            DateTimeOffset.UtcNow.AddDays(9));
        await b.Engine.SyncAsync(SyncTrigger.Manual);

        // A writes again after B's snapshot: the inactivity
        // verdict is stale, retirement must abort untouched.
        await a.WriteEntryAsync("新篇", "<p>A 又写了</p>");
        await a.Engine.SyncAsync(SyncTrigger.Manual);

        var result = await b.Engine.RunAutoRetirementHousekeepingAsync();
        Assert.False(result.Acted);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
    }

    [Fact]
    public async Task Housekeeping_TwoExecutorsRace_SecondIsHarmless()
    {
        var server = NutstoreLikeServer();
        var a = await CreateDeviceAsync(server, deviceId: "aaaaaaaa");
        using var _a = a;
        await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        var entry = await a.WriteEntryAsync("旧篇", "<p>内容</p>");
        await a.Engine.SyncAsync(SyncTrigger.Manual);

        // C snapshots before B exists, so both believe they are
        // the elected executor — the race election normally
        // prevents, simulated via stale snapshots.
        var c = await CreateDeviceAsync(
            server, copyKeyFrom: a,
            timeProvider: new OffsetTimeProvider(TimeSpan.FromDays(40)),
            deviceId: "cccccccc");
        using var _c = c;
        await c.Engine.MergeSameKeyAsync();
        await SeedObservationAsync(
            c, "aaaaaaaa", ShardHash(server, "aaaaaaaa"),
            DateTimeOffset.UtcNow.AddDays(9));
        await c.Engine.SyncAsync(SyncTrigger.Manual);

        var b = await CreateDeviceAsync(
            server, copyKeyFrom: a,
            timeProvider: new OffsetTimeProvider(TimeSpan.FromDays(40)),
            deviceId: "bbbbbbbb");
        using var _b = b;
        await b.Engine.MergeSameKeyAsync();
        await SeedObservationAsync(
            b, "aaaaaaaa", ShardHash(server, "aaaaaaaa"),
            DateTimeOffset.UtcNow.AddDays(9));
        await b.Engine.SyncAsync(SyncTrigger.Manual);

        var first = await b.Engine.RunAutoRetirementHousekeepingAsync();
        Assert.True(first.Acted, $"reason={first.Reason} {first.Detail}");
        Assert.Equal(RetirementState.Adopted, first.State);
        // The second executor only re-verifies the adoption:
        // no rewrite, no daily slot spent, shard retained.
        var second = await c.Engine.RunAutoRetirementHousekeepingAsync();
        Assert.False(second.Acted, $"reason={second.Reason} {second.Detail}");
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.True(server.Exists(SyncLayout.ShardPath("aaaaaaaa")));

        await c.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Contains(await c.Diary.ListAsync(), e => e.Id == entry.Id);
    }

    private static void StripActivityStamp(
        FakeWebDavServer server, Device device, string deviceId)
    {
        var manifest = SyncManifestCodec.Deserialize(
            server.ReadRaw(SyncLayout.ShardPath(deviceId))!);
        var extension = new Dictionary<string, JsonElement>(
            manifest.Extension, StringComparer.Ordinal);
        extension.Remove(ShardActivity.CapabilityKey);
        extension.Remove(ShardActivity.LastSeenKey);
        var stripped = manifest with { Extension = extension, Hmac = null };
        stripped = stripped with
        {
            Hmac = device.Session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(stripped)),
        };
        server.SeedFile(
            SyncLayout.ShardPath(deviceId),
            SyncManifestCodec.Serialize(stripped));
    }

    [Fact]
    public async Task Housekeeping_LegacyActiveDevice_BlocksRetirement()
    {
        var server = NutstoreLikeServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        await a.Engine.InitializeLibraryAsync(SyncMode.Sharded);
        await a.WriteEntryAsync("旧篇", "<p>内容</p>");
        await a.Engine.SyncAsync(SyncTrigger.Manual);

        var c = await CreateDeviceAsync(server, copyKeyFrom: a);
        using var _c = c;
        await c.Engine.MergeSameKeyAsync();
        await c.WriteEntryAsync("C 的新篇", "<p>还在用</p>");
        await c.Engine.SyncAsync(SyncTrigger.Manual);

        // Both A and C look like legacy devices to B.
        var aId = await a.DeviceIdAsync();
        var cId = await c.DeviceIdAsync();
        StripActivityStamp(server, a, aId);
        StripActivityStamp(server, c, cId);

        var b = await CreateDeviceAsync(
            server, copyKeyFrom: a,
            timeProvider: new OffsetTimeProvider(TimeSpan.FromDays(40)));
        using var _b = b;
        await b.Engine.MergeSameKeyAsync();
        await SeedObservationAsync(
            b, aId, ShardHash(server, aId),
            DateTimeOffset.UtcNow.AddDays(9));
        // C was witnessed writing yesterday (B's clock).
        await SeedObservationAsync(
            b, cId, ShardHash(server, cId),
            DateTimeOffset.UtcNow.AddDays(39),
            hashChanged: DateTimeOffset.UtcNow.AddDays(39));
        await b.Engine.SyncAsync(SyncTrigger.Manual);

        var result = await b.Engine.RunAutoRetirementHousekeepingAsync();
        Assert.False(result.Acted);
        Assert.Equal(
            AutoCleanupSkipReason.LegacyActiveDevice, result.Reason);
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
    }

    // ---- accounting / vault orphan mirrors ----

    private static void SeedMirror(
        FakeWebDavServer server, string deviceId, DateTimeOffset? lastSeen)
    {
        var mirror = new AccountingMirrorDto
        {
            DeviceId = deviceId,
            Fingerprint = "fp",
            Generation = 1,
            RecordCount = 0,
            Records = [],
            LastSeen = lastSeen,
        };
        mirror.ContentHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(
                    mirror.Records,
                    AccountingJsonContext.Default.ListAccountingEnvelopeDto)));
        server.SeedFile(
            AccountingSyncLayout.MirrorPath(deviceId),
            JsonSerializer.SerializeToUtf8Bytes(
                mirror, AccountingJsonContext.Default.AccountingMirrorDto));
    }

    [Fact]
    public async Task Mirrors_AccountingOrphan_AdoptedPhysicalDeletionDeferred_OwnKept()
    {
        var server = new FakeWebDavServer();
        var ownId = new string('a', 32);
        var orphanId = new string('b', 32);
        server.SeedCollection(AccountingSyncLayout.V2Directory);
        server.SeedCollection(AccountingSyncLayout.V2DevicesDirectory);
        SeedMirror(server, ownId, Now);
        SeedMirror(server, orphanId, Now.AddDays(-40));

        // First check only observes.
        var first = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, ownId, null, [], [], Now, 0, 500, null,
            accountingMergedAndPublished: true,
            vaultMergedAndPublished: false);
        Assert.False(first.Acted);
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(orphanId)));

        // Age the observation past 30 days: now it adopts
        // (logical retirement; physical deletion deferred).
        var aged = first.AccountingObservations
            .Select(o => o with { FirstSeenUtc = Now.AddDays(-31) })
            .ToList();
        var second = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, ownId, null, aged, [], Now, 0, 500, null,
            accountingMergedAndPublished: true,
            vaultMergedAndPublished: false);
        Assert.True(second.Acted, second.Detail);
        Assert.Equal(SyncDeviceLine.Accounting, second.Line);
        Assert.Equal(orphanId, second.AdoptedDeviceId);
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.True(second.PhysicalDeletionDeferred);
        // Not physically deleted: the mirror stays readable.
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(orphanId)));
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(ownId)));
    }

    [Fact]
    public async Task Mirrors_NotMergedAndPublished_NeverAdopts()
    {
        var server = new FakeWebDavServer();
        var ownId = new string('a', 32);
        var orphanId = new string('b', 32);
        server.SeedCollection(AccountingSyncLayout.V2Directory);
        server.SeedCollection(AccountingSyncLayout.V2DevicesDirectory);
        SeedMirror(server, ownId, Now);
        SeedMirror(server, orphanId, Now.AddDays(-40));

        var first = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, ownId, null, [], [], Now, 0, 500, null,
            accountingMergedAndPublished: false,
            vaultMergedAndPublished: false);
        var aged = first.AccountingObservations
            .Select(o => o with { FirstSeenUtc = Now.AddDays(-31) })
            .ToList();
        var second = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, ownId, null, aged, [], Now, 0, 500, null,
            accountingMergedAndPublished: false,
            vaultMergedAndPublished: false);
        Assert.False(second.Acted);
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(orphanId)));
    }

    [Fact]
    public async Task Mirrors_VaultOrphan_AdoptedPhysicalDeletionDeferred_OwnKept()
    {
        var server = new FakeWebDavServer();
        server.SeedCollection(VaultSyncLayout.ShardsDirectory);
        foreach (var (id, updated) in new[]
                 {
                     ("ownvault", Now), ("orphanvault", Now.AddDays(-40)),
                 })
        {
            var shard = new VaultShardDto
            {
                Format = VaultSyncFormat.ShardV1,
                VaultFingerprint = "fp",
                DeviceId = id,
                Generation = 1,
                Meta = new VaultMetaDto { UpdatedAt = updated },
                Payload = [1, 2, 3],
            };
            server.SeedFile(
                VaultSyncLayout.ShardPath(id),
                JsonSerializer.SerializeToUtf8Bytes(
                    shard, VaultSyncJsonContext.Default.VaultShardDto));
        }

        var first = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, null, "ownvault", [], [], Now, 0, 500, null,
            accountingMergedAndPublished: false,
            vaultMergedAndPublished: true,
            electionOverride: true);
        Assert.False(first.Acted);

        var aged = first.VaultObservations
            .Select(o => o with { FirstSeenUtc = Now.AddDays(-31) })
            .ToList();
        var second = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, null, "ownvault", [], aged, Now, 0, 500, null,
            accountingMergedAndPublished: false,
            vaultMergedAndPublished: true,
            electionOverride: true);
        Assert.True(second.Acted, second.Detail);
        Assert.Equal(SyncDeviceLine.Vault, second.Line);
        Assert.Equal("orphanvault", second.AdoptedDeviceId);
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.True(second.PhysicalDeletionDeferred);
        Assert.True(server.Exists(VaultSyncLayout.ShardPath("orphanvault")));
        Assert.True(server.Exists(VaultSyncLayout.ShardPath("ownvault")));
    }


    /// <summary>
    /// Delegating client that injects a legitimate old-device
    /// write immediately AFTER the final hash/signature recheck
    /// read returns (the exact race an unconditional DELETE
    /// used to lose): for diary, the first GET of the target
    /// shard after the adoption PUT of the own shard is the
    /// equivalence reread; for mirrors, the second GET of the
    /// candidate file is the signature recheck. The recheck
    /// still sees the old bytes; the server then holds the new
    /// write before retirement proceeds.
    /// </summary>
    private sealed class InjectAfterFinalRecheckClient(
        IWebDavClient inner) : IWebDavClient
    {
        public bool Armed { get; set; }
        public string? TargetPath { get; set; }
        public string? TriggerPutPath { get; set; }
        public int InjectAfterTargetGets { get; set; } = 1;
        public Func<Task>? Inject { get; set; }
        public List<string> DeletePaths { get; } = [];

        private bool _triggerSeen;
        private int _targetGets;
        private bool _injected;

        public string ServerBindingFingerprint =>
            inner.ServerBindingFingerprint;

        public async Task<WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default)
        {
            var result = await inner.GetAsync(path, cancellationToken);
            if (Armed && !_injected
                && string.Equals(path, TargetPath, StringComparison.Ordinal)
                && (TriggerPutPath is null || _triggerSeen)
                && ++_targetGets >= InjectAfterTargetGets)
            {
                _injected = true;
                await Inject!();
            }

            return result;
        }

        public async Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content,
            WebDavWriteCondition condition, string? contentType = null,
            CancellationToken cancellationToken = default)
        {
            var result = await inner.PutAsync(
                path, content, condition, contentType, cancellationToken);
            if (string.Equals(path, TriggerPutPath, StringComparison.Ordinal))
            {
                _triggerSeen = true;
            }

            return result;
        }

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
    public async Task Housekeeping_WriteAfterFinalRecheck_DiaryShardSurvivesAndMerges()
    {
        var server = NutstoreLikeServer();
        var wrapper = new InjectAfterFinalRecheckClient(server);
        var (a, b, _) = await CreateAgedPairAsync(server, bClient: wrapper);
        using var _a = a;
        using var _b = b;
        var aId = await a.DeviceIdAsync();
        var bId = await b.DeviceIdAsync();

        await SeedObservationAsync(
            b, aId, ShardHash(server, aId),
            DateTimeOffset.UtcNow.AddDays(9));
        await b.Engine.SyncAsync(SyncTrigger.Manual);

        // A uploads a legitimate new entry after B's final
        // equivalence reread of A's shard has already returned
        // the old bytes. An unconditional DELETE here used to
        // remove exactly that write.
        DiaryEntry? raced = null;
        wrapper.TargetPath = SyncLayout.ShardPath(aId);
        wrapper.TriggerPutPath = SyncLayout.ShardPath(bId);
        wrapper.Inject = async () =>
        {
            raced = await a.WriteEntryAsync("竞态篇", "<p>复核后写入</p>");
            await a.Engine.SyncAsync(SyncTrigger.Manual);
        };
        wrapper.Armed = true;
        var result = await b.Engine.RunAutoRetirementHousekeepingAsync();
        wrapper.Armed = false;

        Assert.True(result.Acted, $"reason={result.Reason} {result.Detail}");
        Assert.Equal(RetirementState.Adopted, result.State);
        Assert.True(result.PhysicalDeletionDeferred);
        Assert.NotNull(raced);
        Assert.DoesNotContain(wrapper.DeletePaths, path =>
            path == SyncLayout.ShardPath(aId)
            || path.StartsWith(
                SyncLayout.BootstrapDeviceDirectory(aId),
                StringComparison.Ordinal));
        // The new write is still on the server...
        Assert.True(server.Exists(SyncLayout.ShardPath(aId)));
        var aShard = SyncManifestCodec.Deserialize(
            server.ReadRaw(SyncLayout.ShardPath(aId))!);
        Assert.Contains(aShard.Descriptors, d =>
            d.ObjectId == raced!.Id.ToString("D").ToLowerInvariant());
        // ...and B merges it on the next round.
        await b.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Contains(await b.Diary.ListAsync(),
            e => e.Content == "<p>复核后写入</p>");
    }

    private static AccountingPayloadDto Tx(long minor) => new()
    {
        LedgerId = AccountingService.DefaultLedgerId,
        TxType = AccountingTxType.Expense,
        AmountMinor = minor,
        OccurredOn = "2026-12-22",
        CategoryId = AccountingService.SeedCategoryId("food"),
        AccountId = AccountingService.DefaultAccountId,
    };

    [Fact]
    public async Task Mirrors_WriteAfterFinalRecheck_AccountingMirrorSurvivesAndMerges()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync(Password, FastParameters());
        var a = new AccountingService(new MemoryAccountingStore(), session);
        var b = new AccountingService(new MemoryAccountingStore(), session);
        await a.LoadAsync();
        await b.LoadAsync();
        var server = new FakeWebDavServer();
        await a.SaveAsync(AccountingRecordKind.Transaction, null, Tx(100));
        var engineA = new AccountingSyncEngine(server, a);
        var engineB = new AccountingSyncEngine(server, b);
        await engineA.SyncAsync();
        await engineB.SyncAsync();
        var aId = await a.DeviceIdAsync();
        var bId = await b.DeviceIdAsync();
        var now = DateTimeOffset.UtcNow.AddDays(40);

        var first = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            server, bId, null, [], [], now, 0, 500, null,
            accountingMergedAndPublished: true,
            vaultMergedAndPublished: false);
        Assert.False(first.Acted);
        var aged = first.AccountingObservations
            .Select(o => o with { FirstSeenUtc = now.AddDays(-31) })
            .ToList();

        // A uploads a legitimate new transaction after the
        // final signature recheck of its mirror has returned
        // the old bytes.
        var wrapper = new InjectAfterFinalRecheckClient(server)
        {
            TargetPath = AccountingSyncLayout.MirrorPath(aId),
            InjectAfterTargetGets = 2,
            Inject = async () =>
            {
                await a.SaveAsync(
                    AccountingRecordKind.Transaction, null, Tx(777));
                await engineA.SyncAsync();
            },
            Armed = true,
        };
        var second = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
            wrapper, bId, null, aged, [], now, 0, 500, null,
            accountingMergedAndPublished: true,
            vaultMergedAndPublished: false);

        Assert.True(second.Acted, second.Detail);
        Assert.Equal(RetirementState.Adopted, second.State);
        Assert.True(second.PhysicalDeletionDeferred);
        Assert.Empty(wrapper.DeletePaths);
        Assert.True(server.Exists(AccountingSyncLayout.MirrorPath(aId)));
        // B merges the raced write on its next round.
        await engineB.SyncAsync();
        var snapshot = await b.LoadAsync();
        Assert.Contains(snapshot.Transactions,
            tx => tx.Payload.AmountMinor == 777);
    }

    // ---- accounting mirror lastSeen stamp ----

    private sealed class MemoryMetaStore : IDiaryEncryptionMetaStore
    {
        public DiaryEncryptionMetaRecord? Meta { get; set; }
        public Task<DiaryEncryptionMetaRecord?> GetMetaAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Meta);
        public Task SaveMetaAsync(
            DiaryEncryptionMetaRecord meta,
            CancellationToken cancellationToken = default)
        {
            Meta = meta;
            return Task.CompletedTask;
        }
        public Task DeleteMetaAsync(CancellationToken cancellationToken = default)
        {
            Meta = null;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryAccountingStore : IAccountingStore
    {
        public Dictionary<Guid, AccountingEnvelopeDto> Rows { get; } = [];
        public Dictionary<string, string> Kv { get; } = [];
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>(
                Rows.Values.Select(r => r.Clone()).ToList());
        public Task UpsertAsync(
            AccountingEnvelopeDto envelope,
            CancellationToken cancellationToken = default)
        {
            Rows[envelope.Id] = envelope.Clone();
            return Task.CompletedTask;
        }
        public Task<string?> GetKvAsync(
            string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(Kv.GetValueOrDefault(key));
        public Task SetKvAsync(
            string key, string value,
            CancellationToken cancellationToken = default)
        {
            Kv[key] = value;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AccountingMirror_LastSeen_WeeklyHeartbeatOnly()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync(Password, FastParameters());
        var service = new AccountingService(new MemoryAccountingStore(), session);
        await service.LoadAsync();
        var server = new FakeWebDavServer();
        var now = Now;
        var engine = new AccountingSyncEngine(server, service, () => now);

        var first = await engine.SyncAsync();
        Assert.Equal(1, first.UploadedMirrors);
        var deviceId = await service.DeviceIdAsync();
        var mirror = JsonSerializer.Deserialize(
            server.ReadRaw(AccountingSyncLayout.MirrorPath(deviceId))!,
            AccountingJsonContext.Default.AccountingMirrorDto)!;
        Assert.Equal(now, mirror.LastSeen);

        // Idle round inside the week: stamp stable, no republish.
        now = now.AddDays(3);
        var second = await engine.SyncAsync();
        Assert.Equal(0, second.UploadedMirrors);

        // Past a week: one heartbeat rewrite refreshes the stamp.
        now = now.AddDays(5);
        var third = await engine.SyncAsync();
        Assert.Equal(1, third.UploadedMirrors);
        mirror = JsonSerializer.Deserialize(
            server.ReadRaw(AccountingSyncLayout.MirrorPath(deviceId))!,
            AccountingJsonContext.Default.AccountingMirrorDto)!;
        Assert.Equal(now, mirror.LastSeen);
    }
}
