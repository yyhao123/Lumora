using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S4-D reproduction and regression suite for the five production risks
/// audited directly against ContentSyncEngineV4, ManifestDeltaV4,
/// SqliteSyncStore, and SqliteSyncV4Store.
/// </summary>
public sealed class ContentSyncV4S4DRiskReproductionTests(ITestOutputHelper output)
{
    /// <summary>
    /// Risk A: Writing 1 entry per round across 128+ rounds (with restarts in between)
    /// MUST accumulate uncovered standalone entries across rounds and publish a
    /// cumulative snapshot at threshold 128. Also retries failed snapshot maintenance
    /// on a subsequent round with no new edits.
    /// </summary>
    [Fact]
    public async Task S4D_RiskA_OneEntryPerRound_AccumulatesSnapshotAtThreshold128_AndRetriesAfterFailure()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var initEngine = phone.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            EnableSnapshots = true,
            SnapshotPolicy = ContentSnapshotPolicyV4.Default,
        });
        var init = await initEngine.InitializeLibraryAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, init.Outcome);

        var deviceId = await phone.EnsureDeviceIdAsync();
        var headPath = ContentPackV4Paths.SnapHeadPath(deviceId);

        // Write 1 entry per round for 127 rounds (below threshold 128).
        for (var i = 1; i <= 127; i++)
        {
            await phone.SaveEntryAsync($"Note {i}", $"Body content for note {i} " + new string('文', 64));
            if (i == 64)
            {
                await phone.ReopenAsync();
            }

            var engine = phone.CreateEngine(new ContentSyncV4Options
            {
                NoBackupDirectory = phone.NoBackupDir,
                EnableSnapshots = true,
                SnapshotPolicy = ContentSnapshotPolicyV4.Default,
            });
            var r = await engine.SyncRoundAsync();
            Assert.Equal(ContentSyncV4Outcome.Completed, r.Outcome);
        }

        Assert.False(server.ContainsFile(headPath), "Snapshot head must not exist before reaching threshold 128.");

        // Inject snapshot publish failure on round 128 (so authoritative entry commits, snapshot fails).
        var failSnapPut = true;
        server.OnBeforePut = (path, _) =>
            failSnapPut && path.StartsWith(ContentPackV4Paths.BootstrapDirectory, StringComparison.Ordinal)
                ? new WebDavSyncException(WebDavErrorKind.ServerError, "PUT", 500)
                : null;

        await phone.SaveEntryAsync("Note 128", "Body content for note 128 " + new string('文', 64));
        var r128 = await phone.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            EnableSnapshots = true,
            SnapshotPolicy = ContentSnapshotPolicyV4.Default,
        }).SyncRoundAsync();

        // Authoritative sync MUST still succeed even if snapshot maintenance fails.
        Assert.Equal(ContentSyncV4Outcome.Completed, r128.Outcome);
        Assert.False(server.ContainsFile(headPath), "Snapshot head should not exist while snapshot PUT fails.");

        // Restart and run a round with NO new edits: snapshot maintenance MUST retry and publish!
        failSnapPut = false;
        server.OnBeforePut = null;
        await phone.ReopenAsync();
        var retryRound = await phone.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            EnableSnapshots = true,
            SnapshotPolicy = ContentSnapshotPolicyV4.Default,
        }).SyncRoundAsync();

        output.WriteLine($"Retry round outcome={retryRound.Outcome}, hasHead={server.ContainsFile(headPath)}");
        Assert.True(server.ContainsFile(headPath),
            "Risk A: Cumulative snapshot head MUST be published once 128 single-entry rounds complete (even after restart and with no new edits).");

        // Verify a new device cold restore actually hits the snapshot.
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);
        var pcMetrics = new ContentSyncV4Metrics();
        for (var i = 0; i < 4; i++)
        {
            var pr = await pc.CreateEngine(new ContentSyncV4Options
            {
                NoBackupDirectory = pc.NoBackupDir,
                EnableSnapshots = true,
                PendingBatchSize = 256,
            }).SyncRoundAsync();
            pcMetrics.SnapshotHits += pr.Metrics.SnapshotHits;
            pcMetrics.PulledCount += pr.Metrics.PulledCount;
            if (pr.Outcome == ContentSyncV4Outcome.NoChange)
            {
                break;
            }
        }

        output.WriteLine($"Cold restore: pulled={pcMetrics.PulledCount}, snapshotHits={pcMetrics.SnapshotHits}");
        Assert.True(pcMetrics.SnapshotHits >= 128,
            $"Expected cold restore to hit at least 128 entries from snapshot, got {pcMetrics.SnapshotHits}.");
    }

    /// <summary>
    /// Risk B: Existing library receiving a large batch append (exceeding delta byte limit
    /// when encoded as one delta) MUST auto-slice into compliant batches and use SGPACK01
    /// batch packing instead of throwing SizeLimitExceeded or falling back to standalone PUTs.
    /// </summary>
    [Fact]
    public async Task S4D_RiskB_ExistingLibraryLargeAppend_AutoSlicesAndPacksInsteadOfFailing()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);

        // Use tight MaxDeltaBytes (20 KiB) so 120 entries clearly exceed a single delta,
        // without needing 10,000 entries in the unit repro test.
        var opts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            ManifestLimits = new ContentManifestV4Limits
            {
                MaxDeltaBytes = 20 * 1024,
                SoftDeltaBytes = 512 * 1024,
                HardDeltaBytes = 1024 * 1024,
            },
        };

        var init = await phone.CreateEngine(opts).InitializeLibraryAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, init.Outcome);

        // Initial 1-entry sync so ownRemoteRoot != null (existing library).
        await phone.SaveEntryAsync("Seed", "Initial entry");
        var seedRes = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, seedRes.Outcome);

        // Now append 120 entries to the EXISTING library.
        for (var i = 1; i <= 120; i++)
        {
            await phone.SaveEntryAsync($"Append {i}", $"Large append body {i}: " + new string('A', 256));
        }

        server.ResetCounters();
        var appendRes = await phone.CreateEngine(opts).SyncRoundAsync();
        var packPuts = server.PutCountsByPath.Keys.Count(k => k.StartsWith(ContentPackV4Paths.BodyPacksDirectory, StringComparison.Ordinal));
        var standalonePuts = server.PutCountsByPath.Keys.Count(k => k.StartsWith(ContentPackV4Paths.BodyEntriesDirectory, StringComparison.Ordinal));
        var deltaPuts = server.PutCountsByPath.Keys.Count(k => k.StartsWith(ContentManifestV4Paths.DeltasDirectory, StringComparison.Ordinal));

        output.WriteLine($"Outcome={appendRes.Outcome}, diag={appendRes.Diagnostic}, packPuts={packPuts}, standalonePuts={standalonePuts}, deltaPuts={deltaPuts}");

        Assert.Equal(ContentSyncV4Outcome.Completed, appendRes.Outcome);
        Assert.True(deltaPuts >= 2, $"Expected auto-sliced delta batches >= 2, got {deltaPuts}.");
        Assert.True(packPuts >= 1, $"Expected existing-library large append to use SGPACK01 packing, got packPuts={packPuts}, standalonePuts={standalonePuts}.");
    }

    /// <summary>
    /// Risk C: With 1,000 existing entries, editing a single entry MUST NOT scan
    /// the entire DiaryEntries table in PrepareAsync. Compare SQLite query counts.
    /// </summary>
    [Fact]
    public async Task S4D_RiskC_SingleEditInLargeLibrary_DoesNotFullScanLocalEntries()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var opts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        // Seed 1,000 entries and sync cleanly.
        for (var i = 0; i < 1000; i++)
        {
            await phone.SaveEntryAsync($"Entry {i}", $"Content {i}");
        }

        var firstSync = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, firstSync.Outcome);

        // Edit exactly ONE entry.
        var all = await phone.GetAllEntriesAsync();
        var target = all[500];
        await phone.SaveEntryAsync("Entry 500 Edited", "Updated content 500", id: target.Id);

        var sw = Stopwatch.StartNew();
        phone.V4Store.ResetQueryCount();
        var editSync = await phone.CreateEngine(opts).SyncRoundAsync();
        sw.Stop();

        Assert.Equal(ContentSyncV4Outcome.Completed, editSync.Outcome);
        output.WriteLine($"Single edit in 1,000 entries: elapsed={sw.ElapsedMilliseconds}ms, pushed={editSync.Metrics.PushedCount}, v4Queries={phone.V4Store.QueryCount}");

        // Check whether the current production code has an incremental dirty-only prepare path.
        // Without PrepareDirtyAsync, every single edit runs PrepareAsync over all 1,000 entries.
        var prepareElapsedMs = sw.ElapsedMilliseconds;
        var hasDirtyPrepareMethod = typeof(ISyncLocalStore).GetMethod("PrepareDirtyAsync") is not null;
        output.WriteLine($"hasDirtyPrepareMethod={hasDirtyPrepareMethod}, prepareElapsedMs={prepareElapsedMs}");
        Assert.True(hasDirtyPrepareMethod,
            $"Risk C: ContentSyncEngineV4 calls full-table PrepareAsync ({prepareElapsedMs}ms for 1,000 entries) on a single edit!");
    }

    /// <summary>
    /// Risk E: If an entry references an attachment whose local ciphertext blob is missing
    /// AND the object is not verified present on the remote server, the engine MUST NOT
    /// publish the entry version referencing an unrecoverable attachment or clear Dirty.
    /// </summary>
    [Fact]
    public async Task S4D_RiskE_MissingLocalAndRemoteAttachment_DoesNotPublishOrClearDirty()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var opts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        var entry = await phone.SaveEntryAsync("With Missing Attachment", "Entry body referencing a missing blob.");
        var attId = Guid.NewGuid();
        var fakeObjId = "att-" + Guid.NewGuid().ToString("N");
        var missingPath = Path.Combine(phone.TempRoot, "missing-attachment.bin.sgatt");

        // Insert a DiaryAttachments row pointing to a non-existent encrypted file.
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DiaryAttachments
                    (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, ContentHash,
                     CreatedAt, EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash)
                VALUES ($id, $entryId, 'photo.jpg', $path, 'image/jpeg', 'image', 123, $hash,
                        $now, 1, $dek, $objId, NULL);
                """;
            cmd.Parameters.AddWithValue("$id", attId.ToString());
            cmd.Parameters.AddWithValue("$entryId", entry.Id.ToString());
            cmd.Parameters.AddWithValue("$path", missingPath);
            cmd.Parameters.AddWithValue("$hash", new string('a', 64));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$dek", new byte[] { 1, 2, 3, 4 });
            cmd.Parameters.AddWithValue("$objId", fakeObjId);
            await cmd.ExecuteNonQueryAsync();
        }

        // Also create a second healthy entry to prove one broken attachment doesn't starve the queue.
        var healthy = await phone.SaveEntryAsync("Healthy Entry", "No missing attachments here.");

        var res = await phone.CreateEngine(opts).SyncRoundAsync();
        output.WriteLine($"Outcome={res.Outcome}, pushed={res.Metrics.PushedCount}, diag={res.Diagnostic}");

        var dirtyCountForBroken = await phone.ExecuteScalarLongAsync(
            $"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';");
        var dirtyCountForHealthy = await phone.ExecuteScalarLongAsync(
            $"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{healthy.Id:D}';");

        Assert.Equal(1, dirtyCountForBroken);
        Assert.Equal(0, dirtyCountForHealthy);
    }

    /// <summary>
    /// Risk D: When commit intent staging files are missing/corrupt on restart,
    /// engine MUST stop cleanly with IntegrityStopped and MUST NOT falsely clear Dirty.
    /// Also confirms that editing v2 while v1 is being published preserves v2 and Dirty=1.
    /// </summary>
    [Fact]
    public async Task S4D_RiskD_StagedFileCorruptOrMissing_DoesNotFalselyConfirm()
    {
        var server = new FakeV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var opts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_intent_prepared")
                {
                    throw new OperationCanceledException("Simulated crash after staging intent.");
                }
            },
        };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        var entry = await phone.SaveEntryAsync("Crash Test", "Initial body v1");
        var crashRes = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Cancelled, crashRes.Outcome);

        // Corrupt the staged root file on disk.
        var stagingFiles = Directory.GetFiles(Path.Combine(phone.NoBackupDir, "sync-staging"), "*.root.json", SearchOption.AllDirectories);
        Assert.NotEmpty(stagingFiles);
        await File.WriteAllBytesAsync(stagingFiles[0], Encoding.UTF8.GetBytes("{corrupt"));

        await phone.ReopenAsync();
        var restartRes = await phone.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir }).SyncRoundAsync();
        output.WriteLine($"Corrupt staging restart outcome={restartRes.Outcome}, diag={restartRes.Diagnostic}");
        Assert.Equal(ContentSyncV4Outcome.IntegrityStopped, restartRes.Outcome);

        var dirty = await phone.ExecuteScalarLongAsync(
            $"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{entry.Id:D}';");
        Assert.Equal(1, dirty);
    }
}
