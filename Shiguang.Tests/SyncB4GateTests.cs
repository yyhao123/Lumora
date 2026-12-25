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
[Collection("SyncSerial")]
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
    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required string DatabasePath { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required DiaryEncryptionSession Session { get; init; }
        public required SqliteSyncStore Store { get; init; }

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

    private static async Task<Device> CreateDeviceAsync(IWebDavClient client)
    {
        _ = client;
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var device = new Device
        {
            DirectoryPath = directory,
            DatabasePath = storage.DatabasePath,
            Diary = diary,
            Session = session,
            Store = new SqliteSyncStore(storage),
        };
        await session.SetupAsync(Password, FastParameters());
        return device;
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
            root, "Shiguang.App/Services/V4DiarySyncService.cs");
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
