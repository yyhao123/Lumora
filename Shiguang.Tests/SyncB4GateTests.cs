using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// WebDAV sync B4 gate package, sandbox-verifiable part
/// (plan §五 B4 + §七 acceptance gates 5/8/10/15 sandbox
/// slices): rate-limit simulation at the 坚果云 free-tier
/// budget (1,000-entry first transfer crossing the window,
/// 30-minute writing session request count, 429 no-storm),
/// offline/kill-mid-push recovery over the fake transport,
/// and source scans for credential/vault non-participation.
/// Real-device / real-account gates stay unproven here by
/// design and are listed as such in the B4 report.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncB4GateTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    /// <summary>
    /// Fake clock whose timers fire immediately after advancing
    /// simulated time by the requested delay — a 30-minute
    /// rate-limit window passes in zero real time, and the
    /// elapsed simulated span proves the window was crossed.
    /// </summary>
    private sealed class AutoAdvanceTimeProvider : TimeProvider
    {
        private readonly object _lock = new();
        private DateTimeOffset _now = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        public DateTimeOffset Start { get; } =
            new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public void Advance(TimeSpan span)
        {
            lock (_lock)
            {
                _now += span;
            }
        }

        public override ITimer CreateTimer(
            TimerCallback callback, object? state,
            TimeSpan dueTime, TimeSpan period) =>
            new AutoTimer(this, callback, state, dueTime);

        private sealed class AutoTimer : ITimer
        {
            private readonly AutoAdvanceTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;

            public AutoTimer(
                AutoAdvanceTimeProvider owner, TimerCallback callback,
                object? state, TimeSpan dueTime)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Schedule(dueTime);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Schedule(dueTime);
                return true;
            }

            private void Schedule(TimeSpan dueTime)
            {
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    return;
                }

                if (dueTime > TimeSpan.Zero)
                {
                    _owner.Advance(dueTime);
                }

                _ = Task.Run(() => _callback(_state));
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Delegating client that can drop the network mid-push
    /// (offline switch / after N successful PUTs) and records
    /// every successful PUT path for retransmit assertions.
    /// </summary>
    private sealed class FaultInjectingClient(IWebDavClient inner) : IWebDavClient
    {
        public bool Offline { get; set; }
        public int? OfflineAfterSuccessfulPuts { get; set; }
        public List<string> SuccessfulPutPaths { get; } = [];

        private void ThrowIfOffline(string operation)
        {
            if (Offline
                || (OfflineAfterSuccessfulPuts is { } limit
                    && SuccessfulPutPaths.Count >= limit))
            {
                throw new WebDavSyncException(
                    WebDavErrorKind.NetworkError, operation);
            }
        }

        public Task<WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("GET");
            return inner.GetAsync(path, cancellationToken);
        }

        public async Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content,
            WebDavWriteCondition condition, string? contentType = null,
            CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("PUT");
            var result = await inner.PutAsync(
                path, content, condition, contentType, cancellationToken);
            SuccessfulPutPaths.Add(path.Trim('/'));
            return result;
        }

        public Task DeleteAsync(
            string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("DELETE");
            return inner.DeleteAsync(path, cancellationToken);
        }

        public Task CreateCollectionAsync(
            string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("MKCOL");
            return inner.CreateCollectionAsync(path, cancellationToken);
        }

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("PROPFIND");
            return inner.ListAsync(path, cancellationToken);
        }

        public Task<WebDavHeadResult> HeadAsync(
            string path, CancellationToken cancellationToken = default)
        {
            ThrowIfOffline("HEAD");
            return inner.HeadAsync(path, cancellationToken);
        }
    }

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required string DatabasePath { get; init; }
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
        IWebDavClient client,
        SyncEngineOptions? optionsOverride = null,
        IWebDavRequestGate? gate = null,
        string? directoryOverride = null)
    {
        var directory = directoryOverride ?? Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var options = optionsOverride ?? new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            EngineOwnsGating = gate is not null,
        };
        var device = new Device
        {
            DirectoryPath = directory,
            DatabasePath = storage.DatabasePath,
            Diary = diary,
            Session = session,
            Store = store,
            Engine = new SyncEngine(store, session, client, options, gate),
        };
        await session.SetupAsync(Password, FastParameters());
        return device;
    }


    /// <summary>
    /// Bulk-seeds entries by cloning one repository-saved
    /// encrypted row (new Id/title per clone, same envelope
    /// bytes) in a single transaction. Per-entry SaveAsync in
    /// this sandbox costs ~240 ms, so 1,000 real saves would
    /// dominate the gate simulation; the transfer path under
    /// test (baseline scan, reconciliation discovery, push,
    /// checkpointing, gating) still sees 1,000 real rows.
    /// </summary>
    private static async Task SeedEntriesAsync(Device device, int count)
    {
        var seed = await device.WriteEntryAsync("种子", "<p>seed</p>");
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = device.DatabasePath,
            }.ToString());
        await connection.OpenAsync();
        var columns = new List<string>();
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(DiaryEntries);";
            await using var reader = await pragma.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                columns.Add(reader.GetString(1));
            }
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        await using (var select = connection.CreateCommand())
        {
            select.CommandText =
                $"SELECT {string.Join(", ", columns)} FROM DiaryEntries WHERE Id = $id;";
            select.Parameters.AddWithValue("$id", seed.Id.ToString());
            await using var reader = await select.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            for (var i = 0; i < columns.Count; i++)
            {
                values[columns[i]] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
        }

        await using var transaction = connection.BeginTransaction();
        for (var i = 1; i < count; i++)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                $"INSERT INTO DiaryEntries ({string.Join(", ", columns)}) " +
                $"VALUES ({string.Join(", ", columns.Select(c => "$" + c))});";
            var cloneId = Guid.NewGuid();
            foreach (var column in columns)
            {
                var value = column switch
                {
                    "Id" => cloneId.ToString(),
                    "Title" => $"首传{i}",
                    // Envelope AAD binds the entry id: re-encrypt
                    // per clone through the unlocked session.
                    "Content" => device.Session.EncryptContent(
                        cloneId, $"<p>{i}</p>"),
                    _ => values[column],
                };
                insert.Parameters.AddWithValue("$" + column, value ?? DBNull.Value);
            }

            await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    private static SyncManifest ReadManifest(FakeWebDavServer server) =>
        SyncManifestCodec.Deserialize(server.ReadRaw(SyncLayout.ManifestPath)!);





    // ---- §七.8 rate-limit simulation ----

    [Fact]
    public async Task RateLimit_1000Entries_FirstTransferCrossesWindow_NoRetransmit()
    {
        var server = new FakeWebDavServer();
        var clock = new AutoAdvanceTimeProvider();
        // Production free-tier self-limit: 500 requests / 30 min
        // rolling window (server cap 600), concurrency 3.
        var gate = new WebDavRequestGate(
            budget: WebDavRequestGate.FreeTierBudget,
            window: WebDavRequestGate.DefaultWindow,
            maxConcurrency: WebDavRequestGate.DefaultMaxConcurrency,
            timeProvider: clock);
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        var a = await CreateDeviceAsync(server, gate: gate,
            optionsOverride: new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                EngineOwnsGating = true,
                TimeProvider = clock,
            },
            directoryOverride: directory);
        using var _a = a;
        await SeedEntriesAsync(a, 1000);

        var result = await a.Engine.InitializeLibraryAsync();
        Assert.True(result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {result.Outcome} {result.Detail}");

        // The transfer needed >500 requests, so the gate parked
        // it until the rolling window released budget: simulated
        // elapsed time must span at least one full window.
        var elapsed = clock.GetUtcNow() - clock.Start;
        Assert.True(elapsed >= WebDavRequestGate.DefaultWindow,
            $"simulated elapsed {elapsed} did not cross the window");
        Assert.True(server.RequestCount > WebDavRequestGate.FreeTierBudget,
            $"requests {server.RequestCount}");

        // No confirmed object retransmitted: every entry version
        // file PUT exactly once.
        var entryPuts = server.RequestLog
            .Where(line => line.StartsWith(
                $"PUT {SyncLayout.EntriesDirectory}/", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(1000, entryPuts.Count);
        Assert.Equal(1000, entryPuts.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(1000, ReadManifest(server).Descriptors
            .Count(d => d.ObjectType == SyncObjectType.Entry));

        // Steady state: a follow-up round uploads nothing.
        var putsBefore = server.RequestLog.Count(
            line => line.StartsWith("PUT ", StringComparison.Ordinal));
        var again = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.True(again.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"again: {again.Outcome} {again.Detail}");
        Assert.Equal(putsBefore, server.RequestLog.Count(
            line => line.StartsWith("PUT ", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WritingSession_30Minutes_BurstsWithPauses_RequestsWithin40()
    {
        var server = new FakeWebDavServer();
        var clock = new AutoAdvanceTimeProvider();
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        var a = await CreateDeviceAsync(server,
            optionsOverride: new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
                TimeProvider = clock,
            },
            directoryOverride: directory);
        using var _a = a;
        var entry = await a.WriteEntryAsync("写作", "<p>0</p>");
        var init = await a.Engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");

        // 30 minutes of writing in six 5-minute bursts: edits
        // during the burst, then a pause lets the debounced
        // trigger push (5 s quiet / 30 s interval). Count
        // every request the session spends.
        var requestsBefore = server.RequestCount;
        for (var burst = 0; burst < 6; burst++)
        {
            for (var edit = 0; edit < 4; edit++)
            {
                entry.Content = $"<p>burst {burst} edit {edit}</p>";
                await a.Diary.SaveAsync(entry);
                clock.Advance(TimeSpan.FromMinutes(1));
                // Debounce tick while still writing: quiet period
                // not met (last edit is "now" on the engine clock).
                await a.Store.SetMetaAsync(
                    SyncMetaKeys.LastEditAtUtc,
                    clock.GetUtcNow().ToString("O"));
                var deferred = await a.Engine.SyncAsync(SyncTrigger.DebouncedEdit);
                Assert.Equal(SyncOutcome.Deferred, deferred.Outcome);
            }

            // Pause: 61 s of quiet (≥ 5 s), burst total ≥ interval.
            clock.Advance(TimeSpan.FromSeconds(61));
            var pushed = await a.Engine.SyncAsync(SyncTrigger.DebouncedEdit);
            Assert.True(
                pushed.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
                $"burst {burst}: {pushed.Outcome} {pushed.Detail}");
        }

        var spent = server.RequestCount - requestsBefore;
        Assert.True(spent <= 40, $"30-min writing session spent {spent} requests: " + string.Join(" | ", server.RequestLog.Skip(requestsBefore)));
    }

    [Fact]
    public async Task RateLimit429_MidPush_NoStorm_BackoffVisible_WritingUnaffected()
    {
        var server = new FakeWebDavServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        await a.WriteEntryAsync("一", "<p>1</p>");
        var init = await a.Engine.InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.Completed, init.Outcome);

        await a.WriteEntryAsync("二", "<p>2</p>");
        server.ForcedStatusByMethod["PUT"] = 429;
        var requestsBefore = server.RequestCount;
        var limited = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.RateLimited, limited.Outcome);
        // Whole round stops at the first 429: a handful of
        // requests (manifest read + the refused PUT), no
        // per-file retry storm.
        Assert.True(server.RequestCount - requestsBefore <= 8,
            $"429 round spent {server.RequestCount - requestsBefore} requests");
        Assert.Equal(1, server.RequestLog.Skip(requestsBefore)
            .Count(line => line.StartsWith("PUT ", StringComparison.Ordinal)));
        var status = await a.Engine.GetStatusAsync();
        Assert.NotNull(status.BackoffUntil);

        // Writing is unaffected while backing off.
        await a.WriteEntryAsync("三", "<p>3</p>");
        var deferred = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Backoff, deferred.Outcome);

        // Backoff expiry (meta cleared, server healthy) resumes
        // and both pending entries land exactly once.
        server.ForcedStatusByMethod.Remove("PUT");
        await a.Store.SetMetaAsync(SyncMetaKeys.BackoffUntilUtc, null);
        var resumed = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, resumed.Outcome);
        Assert.Equal(3, ReadManifest(server).Descriptors
            .Count(d => d.ObjectType == SyncObjectType.Entry));
    }

    // ---- §七.5 offline / kill recovery (fake transport) ----

    [Fact]
    public async Task Offline_MidPush_ThenReconnect_ConvergesNoDuplicates()
    {
        var server = new FakeWebDavServer();
        var client = new FaultInjectingClient(server);
        var a = await CreateDeviceAsync(client);
        using var _a = a;
        for (var i = 0; i < 6; i++)
        {
            await a.WriteEntryAsync($"篇{i}", $"<p>{i}</p>");
        }

        // Network drops after the library marker + first files.
        client.OfflineAfterSuccessfulPuts = 3;
        var failed = await a.Engine.InitializeLibraryAsync();
        Assert.NotEqual(SyncOutcome.Completed, failed.Outcome);

        // Offline editing continues locally.
        await a.WriteEntryAsync("离线新篇", "<p>offline</p>");

        client.OfflineAfterSuccessfulPuts = null;
        var recovered = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.True(
            recovered.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"recovered: {recovered.Outcome} {recovered.Detail}");
        Assert.Equal(7, ReadManifest(server).Descriptors
            .Count(d => d.ObjectType == SyncObjectType.Entry));
        // Immutable version files are content-addressed: even if
        // a pre-drop PUT is repeated, it rewrites identical
        // bytes under the same name — no duplicate objects.
        var entryPuts = client.SuccessfulPutPaths
            .Where(p => p.StartsWith(
                SyncLayout.EntriesDirectory + "/", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(7, entryPuts.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task KillMidPush_RestartEngine_ResumesWithoutRetransmittingCheckpointed()
    {
        var server = new FakeWebDavServer();
        var client = new FaultInjectingClient(server);
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        SyncEngineOptions Options() => new()
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            CheckpointObjectCount = 2,
        };
        var a = await CreateDeviceAsync(
            client, optionsOverride: Options(), directoryOverride: directory);
        using var _a = a;
        for (var i = 0; i < 5; i++)
        {
            await a.WriteEntryAsync($"篇{i}", $"<p>{i}</p>");
        }

        // Die after the first checkpoint manifest is committed
        // (marker + 2 entries + manifest = 4 successful PUTs,
        // plus possibly the book descriptor round).
        client.OfflineAfterSuccessfulPuts = 5;
        var failed = await a.Engine.InitializeLibraryAsync();
        Assert.NotEqual(SyncOutcome.Completed, failed.Outcome);
        var checkpointed = ReadManifest(server).Descriptors
            .Where(d => d.ObjectType == SyncObjectType.Entry)
            .Select(d => SyncLayout.EntryVersionPath(
                Guid.Parse(d.ObjectId), d.SemanticHash))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(checkpointed);
        var putsBeforeRestart = client.SuccessfulPutPaths.Count;

        // Process restart: fresh repository/session/store/engine
        // over the same database directory, same server.
        client.OfflineAfterSuccessfulPuts = null;
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        await session.InitializeAsync();
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        var engine = new SyncEngine(
            new SqliteSyncStore(storage), session, client, Options());
        var resumed = await engine.SyncAsync(SyncTrigger.AppOpen);
        Assert.True(
            resumed.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"resumed: {resumed.Outcome} {resumed.Detail}");
        Assert.Equal(5, ReadManifest(server).Descriptors
            .Count(d => d.ObjectType == SyncObjectType.Entry));
        var retransmitted = client.SuccessfulPutPaths
            .Skip(putsBeforeRestart)
            .Where(checkpointed.Contains)
            .ToList();
        Assert.Empty(retransmitted);
    }


    // ---- §七.14 migration: v13 old database upgrade ----

    [Fact]
    public async Task Migration_V13DatabaseWithData_UpgradesLosslessly_Idempotent()
    {
        var server = new FakeWebDavServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        var entry = await a.WriteEntryAsync("旧库日记", "<p>keep me</p>");

        // Rewind the database to its v13 shape: no sync tables,
        // no attachment ContentHash, user_version 13 (the
        // pre-sync schema a Phase 3 install would carry).
        await using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = a.DatabasePath,
            }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DROP TABLE IF EXISTS SyncState;
                DROP TABLE IF EXISTS SyncTombstones;
                DROP TABLE IF EXISTS SyncConflicts;
                DROP TABLE IF EXISTS SyncMeta;
                DROP INDEX IF EXISTS IX_DiaryAttachments_ContentHash;
                ALTER TABLE DiaryAttachments DROP COLUMN ContentHash;
                PRAGMA user_version = 13;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await DatabaseMigrator.EnsureMigratedAsync(a.DatabasePath);
        await DatabaseMigrator.EnsureMigratedAsync(a.DatabasePath); // idempotent

        await using var verify = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = a.DatabasePath,
            }.ToString());
        await verify.OpenAsync();
        await using var check = verify.CreateCommand();
        check.CommandText = "PRAGMA user_version;";
        Assert.Equal(22, Convert.ToInt32(await check.ExecuteScalarAsync()));
        check.CommandText =
            "SELECT COUNT(*) FROM sqlite_master WHERE type='table' " +
            "AND name IN ('SyncState','SyncTombstones','SyncConflicts','SyncMeta');";
        Assert.Equal(4L, Convert.ToInt64(await check.ExecuteScalarAsync()));
        check.CommandText =
            "SELECT Title FROM DiaryEntries WHERE Id = $id;";
        check.Parameters.AddWithValue("$id", entry.Id.ToString());
        Assert.Equal("旧库日记", await check.ExecuteScalarAsync() as string);
    }

    // ---- §七.10/15 source scans (grep evidence, in-suite) ----

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("repo root not found");
    }

    private static IEnumerable<string> SyncSourceFiles(string root)
    {
        foreach (var dir in new[]
                 {
                     "Shiguang.Core/Sync",
                     "Shiguang.Infrastructure/Sync",
                 })
        {
            var full = Path.Combine(root, dir);
            if (Directory.Exists(full))
            {
                foreach (var file in Directory.GetFiles(
                             full, "*.cs", SearchOption.AllDirectories))
                {
                    yield return file;
                }
            }
        }

        yield return Path.Combine(
            root, "Shiguang.App/Services/SyncCoordinator.cs");
        yield return Path.Combine(
            root, "Shiguang.App/ViewModels/SyncSettingsViewModel.cs");
    }

    [Fact]
    public void Vault_ZeroParticipation_InSyncCodePaths()
    {
        var root = FindRepoRoot();
        var hits = new List<string>();
        foreach (var file in SyncSourceFiles(root))
        {
            foreach (var line in File.ReadLines(file))
            {
                // Sanctioned mentions only: the unified-disclosure
                // line naming the vault line, the VaultJoinPending
                // join-flow flag (coordination vocabulary, no vault
                // data), UnifiedSyncState (the single-switch state
                // model — coordination vocabulary, no vault data or
                // engine participation), and the unified status UI
                // note in SyncSettingsViewModel when the vault line
                // was deferred because the vault is locked. The
                // diary engine and coordinator paths stay zero.
                var isUnifiedUiNote = file.EndsWith(
                        "SyncSettingsViewModel.cs", StringComparison.Ordinal)
                    && (line.Contains("VaultDeferredLocked", StringComparison.Ordinal)
                        || line.Contains("UnifiedSyncIssue.VaultLocked", StringComparison.Ordinal)
                        || line.Contains("Sync.Unified.VaultLockedNote", StringComparison.Ordinal));
                if (line.Contains("Vault", StringComparison.Ordinal)
                    && !line.Contains("VaultIncluded", StringComparison.Ordinal)
                    && !line.Contains("VaultJoinPending", StringComparison.Ordinal)
                    && !file.EndsWith("UnifiedSyncState.cs", StringComparison.Ordinal)
                    && !isUnifiedUiNote)
                {
                    hits.Add($"{Path.GetRelativePath(root, file)}: {line.Trim()}");
                }
            }
        }

        Assert.True(hits.Count == 0,
            "vault references in sync paths:" + Environment.NewLine
            + string.Join(Environment.NewLine, hits));
    }

    [Fact]
    public void Credentials_NoPlaintextPersistencePath_InSyncCode()
    {
        var root = FindRepoRoot();
        // Credential material may only flow into custody; sync
        // code must not write it to settings/meta/logs. Scan for
        // the dangerous sinks naming credential-ish values.
        string[] sinks =
        [
            "AppSettings.", "SyncMetaKeys.Password,", "SyncMetaKeys.AppPassword",
            "CrashLog.WriteCrash(\"sync", "Console.Write",
        ];
        var hits = new List<string>();
        foreach (var file in SyncSourceFiles(root))
        {
            var text = File.ReadAllText(file);
            foreach (var sink in sinks)
            {
                if (text.Contains(sink, StringComparison.Ordinal))
                {
                    hits.Add($"{Path.GetRelativePath(root, file)}: {sink}");
                }
            }
        }

        Assert.True(hits.Count == 0,
            "credential persistence sinks in sync paths:"
            + Environment.NewLine + string.Join(Environment.NewLine, hits));
    }
}
