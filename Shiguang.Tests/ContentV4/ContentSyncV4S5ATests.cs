using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.App.Services;
using Shiguang.App.ViewModels;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S5-A targeted verification tests:
/// 1. Pre-upload persistent commit intent (before first attachment/body PUT) and crash recovery.
/// 2. Real child-process exit simulation and SQLite reopen recovery.
/// 3. Missing attachment + mixed healthy/missing -> PartialCompleted (never false NoChange/success).
/// 4. Shared WebDAV collection cache MKCOL reuse and 404/409 recovery.
/// 5. V4TestSyncService + ScopedV4TestWebDavClient + SyncSettingsViewModel integration & isolation.
/// </summary>
public sealed class ContentSyncV4S5ATests(ITestOutputHelper output)
{
    private sealed class NoOpExportFileService : IExportFileService
    {
        public Task<string?> SaveTextFileAsync(string suggestedFileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class InMemoryCustody : IWebDavCredentialCustodyService
    {
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }
        public Task<WebDavCredentialStoreResult> StoreAsync(WebDavCredentials credentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialStoreResult.Stored);
        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(WebDavCredentialRetrieveResult.Fail(WebDavCredentialRetrieveOutcome.NotStored));
        public Task<bool> ClearAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
    }

    private static async Task InsertAttachmentRowAsync(
        V4TestDevice phone, Guid entryId, string attPath, string objId, byte[] plain, byte[]? encryptedToWrite)
    {
        var attId = Guid.NewGuid();
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrappedDek = phone.Session.WrapAttachmentDek(attId, entryId, dek);

        if (encryptedToWrite is null)
        {
            using var srcMs = new MemoryStream(plain);
            using var dstMs = new MemoryStream();
            await AttachmentCrypto.EncryptAsync(srcMs, dstMs, dek);
            encryptedToWrite = dstMs.ToArray();
            await File.WriteAllBytesAsync(attPath, encryptedToWrite);
        }

        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DiaryAttachments
                (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, ContentHash,
                 CreatedAt, EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash)
            VALUES ($id, $entryId, 'file.bin', $path, 'application/octet-stream', 'file', $size, $hash,
                    $now, 1, $dek, $objId, NULL);
            """;
        cmd.Parameters.AddWithValue("$id", attId.ToString());
        cmd.Parameters.AddWithValue("$entryId", entryId.ToString());
        cmd.Parameters.AddWithValue("$path", attPath);
        cmd.Parameters.AddWithValue("$size", plain.Length);
        cmd.Parameters.AddWithValue("$hash", SyncKeyDerivation.Sha256Hex(plain));
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$dek", wrappedDek);
        cmd.Parameters.AddWithValue("$objId", objId);
        await cmd.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task PreUploadIntent_PersistedBeforeFirstDataPut_AndRecoversAcrossStages()
    {
        using var server = new DiskBackedV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var baseOpts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(baseOpts).InitializeLibraryAsync()).Outcome);
        server.ResetCounters();

        // 1. Verify intent row exists BEFORE the first attachment PUT (no fabricated root/loc!).
        var e1 = await phone.SaveEntryAsync("Intent Att", "Entry with attachment for pre-upload intent check.");
        var attPath = Path.Combine(phone.TempRoot, "intent.bin.sgatt");
        var plain = Encoding.UTF8.GetBytes("s5a-pre-upload-intent-attachment-bytes");
        await InsertAttachmentRowAsync(phone, e1.Id, attPath, "att-" + Guid.NewGuid().ToString("N"), plain, encryptedToWrite: null);

        var sawIntentBeforeDataPut = false;
        var preStatus = "";
        var preRootSha = "unset";
        var prePutCountAtHook = -1L;

        var preOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "before_first_data_put")
                {
                    sawIntentBeforeDataPut = true;
                    prePutCountAtHook = server.PutCount;
                    using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString());
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT Status, RootSha256 FROM SyncCommitIntents LIMIT 1;";
                    using var r = cmd.ExecuteReader();
                    if (r.Read())
                    {
                        preStatus = r.GetString(0);
                        preRootSha = r.GetString(1);
                    }

                    throw new OperationCanceledException("Simulate crash before first data PUT.");
                }
            },
        };

        var rPre = await phone.CreateEngine(preOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Cancelled, rPre.Outcome);
        Assert.True(sawIntentBeforeDataPut);
        Assert.Equal(0, prePutCountAtHook);
        Assert.Equal(SyncV4IntentStatus.Preparing, preStatus);
        Assert.Equal("", preRootSha); // No fabricated root SHA before body read-back!
        Assert.Equal(1, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{e1.Id:D}';"));

        // Reopen DB and recover cleanly.
        await phone.ReopenAsync();
        var rec1 = await phone.CreateEngine(baseOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, rec1.Outcome);
        Assert.True(rec1.Metrics.IntentsReconciled >= 1);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncCommitIntents WHERE Status <> 'acked';"));

        // 2. Interrupt AFTER attachment uploaded, reopen, and finish.
        var e2 = await phone.SaveEntryAsync("Intent After Att", "Entry 2");
        var attPath2 = Path.Combine(phone.TempRoot, "intent2.bin.sgatt");
        await InsertAttachmentRowAsync(phone, e2.Id, attPath2, "att-" + Guid.NewGuid().ToString("N"), plain, encryptedToWrite: null);
        var attCrashOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_attachment_uploaded")
                {
                    throw new OperationCanceledException("Crash after attachment uploaded.");
                }
            },
        };
        Assert.Equal(ContentSyncV4Outcome.Cancelled, (await phone.CreateEngine(attCrashOpts).SyncRoundAsync()).Outcome);
        Assert.Equal(1, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{e2.Id:D}';"));
        await phone.ReopenAsync();
        var rec2 = await phone.CreateEngine(baseOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, rec2.Outcome);
        Assert.True(rec2.Metrics.IntentsReconciled >= 1);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{e2.Id:D}';"));

        // 3. Interrupt AFTER body read-back before delta manifest is generated.
        var e3 = await phone.SaveEntryAsync("Intent After Body", "Entry 3 body read-back crash.");
        var bodyCrashOpts = new ContentSyncV4Options
        {
            NoBackupDirectory = phone.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_body_readback_before_delta")
                {
                    throw new OperationCanceledException("Crash after body read-back before delta.");
                }
            },
        };
        Assert.Equal(ContentSyncV4Outcome.Cancelled, (await phone.CreateEngine(bodyCrashOpts).SyncRoundAsync()).Outcome);
        Assert.Equal(SyncV4IntentStatus.BodiesUploaded,
            await ExecScalarStringAsync(phone.DbPath, "SELECT Status FROM SyncCommitIntents LIMIT 1;") ?? "");
        Assert.Equal(1, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{e3.Id:D}';"));

        await phone.ReopenAsync();
        var rec3 = await phone.CreateEngine(baseOpts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, rec3.Outcome);
        Assert.True(rec3.Metrics.IntentsReconciled >= 1);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));

        // Peer verifies exact decrypted content for all 3 entries.
        using var pc = await V4TestDevice.CreateAsync(server, joinFrom: phone);
        var pull = await pc.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = pc.NoBackupDir }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, pull.Outcome);
        Assert.Equal("Entry with attachment for pre-upload intent check.", (await pc.DiaryRepo.GetByIdAsync(e1.Id))!.Content);
        Assert.Equal("Entry 2", (await pc.DiaryRepo.GetByIdAsync(e2.Id))!.Content);
        Assert.Equal("Entry 3 body read-back crash.", (await pc.DiaryRepo.GetByIdAsync(e3.Id))!.Content);
        output.WriteLine("Pre-upload intent recovery passed across before_first_data_put, after_attachment_uploaded, and after_body_readback_before_delta.");
    }

    [Fact]
    public async Task ChildProcessCrash_ReconcilesPersistedIntentAndConverges()
    {
        var childDir = Environment.GetEnvironmentVariable("SHIGUANG_S5A_CHILD_DIR");
        if (!string.IsNullOrEmpty(childDir))
        {
            // Running inside the spawned child process: crash abruptly via Environment.Exit(42).
            var davDir = Path.Combine(childDir, "dav");
            var dbDir = Path.Combine(childDir, "db");
            // For the child crash test, we need to reopen the existing DB without calling SetupAsync again.
            // So create a fresh session/store directly against dbPath.
            var childDbPath = Path.Combine(dbDir, "device.db");
            var childNoBackup = Path.Combine(dbDir, "no-backup");
            var childStorage = new StorageOptions(childDbPath);
            var childDiary = new SqliteDiaryRepository(childStorage);
            var childSession = new DiaryEncryptionSession(childDiary);
            childDiary.EncryptionSession = childSession;
            Assert.Equal(DiaryUnlockResult.Success, await childSession.UnlockAsync("s4c-synthetic-password"));
            var childLocal = new SqliteSyncStore(childStorage) { EncryptionSession = childSession };
            var childV4 = new SqliteSyncV4Store(childStorage);
            using var childDav = new DiskBackedV4WebDavClient(davDir);
            var crashOpts = new ContentSyncV4Options
            {
                NoBackupDirectory = childNoBackup,
                FaultHook = stage =>
                {
                    if (stage == "after_root_published_before_ack")
                    {
                        Environment.Exit(42);
                    }
                },
            };
            await new ContentSyncEngineV4(childDav, childLocal, childV4, childSession, crashOpts).SyncRoundAsync();
            return;
        }

        // Parent test: seed DB & remote library, spawn child process to crash abruptly, then recover.
        var root = Path.Combine(Path.GetTempPath(), "Shiguang.S5A.Child", Guid.NewGuid().ToString("N"));
        var davDirP = Path.Combine(root, "dav");
        var dbDirP = Path.Combine(root, "db");
        Directory.CreateDirectory(davDirP);
        Directory.CreateDirectory(dbDirP);
        try
        {
            using var server = new DiskBackedV4WebDavClient(davDirP);
            using var phone = await V4TestDevice.CreateAsync(server, sharedTempRoot: dbDirP);
            var opts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
            Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);
            var entry = await phone.SaveEntryAsync("Child Crash Entry", "Must survive abrupt process exit 42.");

            // Flush & close DB handles before spawning child process.
            var entryId = entry.Id;
            phone.Dispose();

            // The child must run the same build configuration as this
            // process: without -c, `dotnet test --no-build` defaults to
            // Debug and fails to even load the assembly when the parent
            // suite runs in Release (the crash then never happens and
            // this test only saw a non-zero exit for the wrong reason).
            var config = AppContext.BaseDirectory.Contains(
                $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                ? "Release" : "Debug";
            var psi = new ProcessStartInfo("dotnet",
                $"test \"{Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Shiguang.Tests.csproj"))}\" -c {config} --no-build --filter \"FullyQualifiedName=Shiguang.Tests.ContentV4.ContentSyncV4S5ATests.ChildProcessCrash_ReconcilesPersistedIntentAndConverges\"")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["SHIGUANG_S5A_CHILD_DIR"] = root;

            using var proc = Process.Start(psi)!;
            var childStdout = proc.StandardOutput.ReadToEndAsync();
            var childStderr = proc.StandardError.ReadToEndAsync();
            var completed = proc.WaitForExit(30_000);
            Assert.True(completed, "Child process test timed out.");
            output.WriteLine($"child exit={proc.ExitCode}");
            output.WriteLine(await childStdout);
            output.WriteLine(await childStderr);
            // Child called Environment.Exit(42) (dotnet test surfaces non-zero exit).
            Assert.NotEqual(0, proc.ExitCode);

            // Reopen the exact same DB & remote directory in the parent process and reconcile!
            var recDbPath = Path.Combine(dbDirP, "device.db");
            var recNoBackup = Path.Combine(dbDirP, "no-backup");
            var recStorage = new StorageOptions(recDbPath);
            var recDiary = new SqliteDiaryRepository(recStorage);
            var recSession = new DiaryEncryptionSession(recDiary);
            recDiary.EncryptionSession = recSession;
            Assert.Equal(DiaryUnlockResult.Success, await recSession.UnlockAsync("s4c-synthetic-password"));
            var recLocal = new SqliteSyncStore(recStorage) { EncryptionSession = recSession };
            var recV4 = new SqliteSyncV4Store(recStorage);

            var pendingBefore = await ExecScalarStringAsync(recDbPath, "SELECT COUNT(*) FROM SyncCommitIntents WHERE Status <> 'acked';");
            Assert.Equal("1", pendingBefore);

            var recRes = await new ContentSyncEngineV4(server, recLocal, recV4, recSession, new ContentSyncV4Options { NoBackupDirectory = recNoBackup }).SyncRoundAsync();
            Assert.Equal(ContentSyncV4Outcome.Completed, recRes.Outcome);
            Assert.True(recRes.Metrics.IntentsReconciled >= 1);
            Assert.Equal("0", await ExecScalarStringAsync(recDbPath, "SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));
            Assert.Equal("0", await ExecScalarStringAsync(recDbPath, "SELECT COUNT(*) FROM SyncCommitIntents WHERE Status <> 'acked';"));
            Assert.Equal("Must survive abrupt process exit 42.", (await recDiary.GetByIdAsync(entryId))!.Content);
            output.WriteLine($"Child crash recovery verified (childExit={proc.ExitCode}, intentsReconciled={recRes.Metrics.IntentsReconciled}).");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MixedHealthyAndMissingAttachment_ReportsPartialCompleted_NotSuccess()
    {
        using var server = new DiskBackedV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);
        var opts = new ContentSyncV4Options { NoBackupDirectory = phone.NoBackupDir };
        Assert.Equal(ContentSyncV4Outcome.Completed, (await phone.CreateEngine(opts).InitializeLibraryAsync()).Outcome);

        var healthy = await phone.SaveEntryAsync("Healthy Note", "Must sync even while sibling attachment is missing.");
        var broken = await phone.SaveEntryAsync("Broken Att Note", "Attachment file missing locally.");
        var missingPath = Path.Combine(phone.TempRoot, "missing.jpg.sgatt");
        var plain = Encoding.UTF8.GetBytes("missing-then-restored-bytes");
        var dek = RandomNumberGenerator.GetBytes(32);
        byte[] encrypted;
        using (var srcMs = new MemoryStream(plain))
        using (var dstMs = new MemoryStream())
        {
            await AttachmentCrypto.EncryptAsync(srcMs, dstMs, dek);
            encrypted = dstMs.ToArray();
        }

        // Insert missing attachment row (file NOT written to disk yet).
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = phone.DbPath }.ToString()))
        {
            await conn.OpenAsync();
            var attId = Guid.NewGuid();
            var wrappedDek = phone.Session.WrapAttachmentDek(attId, broken.Id, dek);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DiaryAttachments
                    (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, ContentHash,
                     CreatedAt, EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash)
                VALUES ($id, $entryId, 'missing.jpg', $path, 'image/jpeg', 'image', $size, $hash,
                        $now, 1, $dek, $objId, NULL);
                """;
            cmd.Parameters.AddWithValue("$id", attId.ToString());
            cmd.Parameters.AddWithValue("$entryId", broken.Id.ToString());
            cmd.Parameters.AddWithValue("$path", missingPath);
            cmd.Parameters.AddWithValue("$size", plain.Length);
            cmd.Parameters.AddWithValue("$hash", SyncKeyDerivation.Sha256Hex(plain));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$dek", wrappedDek);
            cmd.Parameters.AddWithValue("$objId", "att-" + Guid.NewGuid().ToString("N"));
            await cmd.ExecuteNonQueryAsync();
        }

        var res = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.PartialCompleted, res.Outcome);
        Assert.False(res.IsFullSuccess);
        Assert.Equal(1, res.Metrics.MissingAttachmentFileCount);
        Assert.Equal(1, res.Metrics.SkippedMissingAttachmentObjects);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{healthy.Id:D}';"));
        Assert.Equal(1, await phone.ExecuteScalarLongAsync($"SELECT Dirty FROM SyncState WHERE ObjectType='entry' AND ObjectId='{broken.Id:D}';"));

        // Peer receives healthy entry, NOT broken entry.
        using var peer = await V4TestDevice.CreateAsync(server, joinFrom: phone);
        var p1 = await peer.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = peer.NoBackupDir }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, p1.Outcome);
        Assert.NotNull(await peer.DiaryRepo.GetByIdAsync(healthy.Id));
        Assert.Null(await peer.DiaryRepo.GetByIdAsync(broken.Id));

        // Restore missing file -> retry completes cleanly.
        await File.WriteAllBytesAsync(missingPath, encrypted);
        var r2 = await phone.CreateEngine(opts).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, r2.Outcome);
        Assert.True(r2.IsFullSuccess);
        Assert.Equal(0, await phone.ExecuteScalarLongAsync("SELECT COUNT(*) FROM SyncState WHERE Dirty = 1;"));

        var p2 = await peer.CreateEngine(new ContentSyncV4Options { NoBackupDirectory = peer.NoBackupDir }).SyncRoundAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, p2.Outcome);
        Assert.NotNull(await peer.DiaryRepo.GetByIdAsync(broken.Id));
    }

    [Fact]
    public async Task WebDavCollectionCache_ReusesDirectories_AndRecoversOn404()
    {
        using var server = new DiskBackedV4WebDavClient();
        var cache = new WebDavCollectionCache(server.ServerBindingFingerprint);
        var dir = "shiguang-sync/content/v4/body/packs";

        await cache.EnsureDirectoryAsync(server, dir, CancellationToken.None);
        var firstMkcol = server.MkcolCount;
        Assert.True(firstMkcol >= 4);

        // Second call hits cache -> 0 new MKCOLs.
        await cache.EnsureDirectoryAsync(server, dir, CancellationToken.None);
        Assert.Equal(firstMkcol, server.MkcolCount);

        // Simulate server returning 404 once on PUT (directory vanished), verify cache invalidates and retries.
        var failOnce = true;
        server.OnBeforePut = (_, _) =>
        {
            if (failOnce)
            {
                failOnce = false;
                return new WebDavSyncException(WebDavErrorKind.NotFound, "PUT", 404);
            }

            return null;
        };

        var (session, cleanup) = await FakeV4EncryptionSession.CreateRealSessionAsync();
        using var _ = cleanup;
        var transport = new ManifestDeltaTransportV4(server, collectionCache: cache);
        var devId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var libId = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var signed = ContentManifestV4.SignRoot(new ContentRootV4
        {
            LibraryId = libId, DeviceId = devId, KeyFingerprint = session.SyncKeyFingerprint,
            RootRevision = 1, Deltas = [], Hmac = "",
        }, session);
        var rootBytes = ContentManifestV4.SerializeRoot(signed);
        var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);
        await transport.UploadRootAndVerifyAsync(devId, rootBytes, rootSha);

        Assert.True(server.MkcolCount > firstMkcol);
        Assert.True(server.ContainsFile(ContentManifestV4Paths.RootPath(devId)));
    }

    [Fact]
    public async Task V4TestSyncService_Isolation_PathJail_And_SettingsViewModel_EndToEnd()
    {
        using var server = new DiskBackedV4WebDavClient();
        using var phone = await V4TestDevice.CreateAsync(server);

        // Path jail MUST reject formal sync paths, accounting, vault, and traversal.
        Assert.Throws<InvalidOperationException>(() => ScopedV4TestWebDavClient.ValidateAndNormalizePrefix(""));
        Assert.Throws<InvalidOperationException>(() => ScopedV4TestWebDavClient.ValidateAndNormalizePrefix("shiguang-sync"));
        Assert.Throws<InvalidOperationException>(() => ScopedV4TestWebDavClient.ValidateAndNormalizePrefix("accounting/v2"));
        Assert.Throws<InvalidOperationException>(() => ScopedV4TestWebDavClient.ValidateAndNormalizePrefix("vault/v1"));
        Assert.Throws<InvalidOperationException>(() => ScopedV4TestWebDavClient.ValidateAndNormalizePrefix("test/../shiguang-sync"));

        var jailed = new ScopedV4TestWebDavClient(server, "v4-sandbox-isolated");
        await Assert.ThrowsAsync<InvalidOperationException>(() => jailed.GetAsync("../shiguang-sync/library.json"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => jailed.DeleteAsync("shiguang-sync/library.json"));

        // Wire real V4TestSyncService into real SyncSettingsViewModel.
        var v4Service = new V4TestSyncService(
            () => new V4TestSyncBinding(
                TestRootPrefix: "v4-sandbox-isolated",
                TestNoBackupDirectory: phone.NoBackupDir,
                TestLocalStore: phone.LocalStore,
                TestV4Store: phone.V4Store,
                TestSession: phone.Session,
                RawTestClient: server),
            entryAvailable: true);

        var formalCoordinator = new SyncCoordinator(
            phone.LocalStore, phone.Session, new InMemoryCustody(), new WebDavRequestGate(),
            phone.NoBackupDir, (_, _) => server);
        var vm = new SyncSettingsViewModel(
            formalCoordinator, phone.Session, phone.DiaryRepo, new SqliteDiaryTagRepository(phone.Storage), new NoOpExportFileService());
        vm.AttachV4TestSync(v4Service);

        // Default OFF — no requests fired!
        Assert.True(vm.ShowV4TestEntry);
        Assert.False(vm.IsV4TestModeEnabled);
        Assert.Equal(0, server.TotalRequests);

        // Enabling toggle alone MUST NOT trigger any WebDAV request or library creation.
        vm.IsV4TestModeEnabled = true;
        Assert.True(vm.IsV4TestModeEnabled);
        Assert.Equal(0, server.TotalRequests);

        // Seed 1 entry in the isolated test DB, run StartV4TestSyncCommand via real ViewModel!
        await phone.SaveEntryAsync("UI Test Entry", "Synced via SyncSettingsViewModel -> V4TestSyncService -> ContentSyncEngineV4.");
        await vm.StartV4TestSyncCommand.ExecuteAsync(null);

        Assert.True(vm.ShowV4TestFullSuccessBadge);
        Assert.True(vm.HasV4TestLastSuccess);
        Assert.True(server.ContainsFile("v4-sandbox-isolated/shiguang-sync/library.json"));
        Assert.False(server.ContainsFile("shiguang-sync/library.json")); // Formal root untouched!

        // Foreign non-empty test root MUST be refused before writing library.json.
        await server.PutAsync("foreign-nonempty/readme.txt", Encoding.UTF8.GetBytes("do-not-touch"), WebDavWriteCondition.None);
        var foreignSvc = new V4TestSyncService(
            () => new V4TestSyncBinding(
                "foreign-nonempty", phone.NoBackupDir, phone.LocalStore, phone.V4Store, phone.Session, server),
            entryAvailable: true);
        foreignSvc.SetTestModeEnabled(true);
        var foreignSnap = await foreignSvc.StartAsync();
        Assert.Equal(V4TestSyncPhase.Error, foreignSnap.Phase);
        Assert.False(foreignSnap.AllowsFullSuccessBadge);
        Assert.False(server.ContainsFile("foreign-nonempty/shiguang-sync/library.json"));

        // Turning off test mode preserves recoverable local state and disables active UI badge.
        vm.IsV4TestModeEnabled = false;
        Assert.False(vm.IsV4TestModeEnabled);
        Assert.False(vm.ShowV4TestFullSuccessBadge);
        formalCoordinator.Dispose();
        v4Service.Dispose();
        foreignSvc.Dispose();
        output.WriteLine("V4TestSyncService + SyncSettingsViewModel + path jail isolation verified.");
    }

    private static async Task<string?> ExecScalarStringAsync(string dbPath, string sql)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var res = await cmd.ExecuteScalarAsync();
        return res is null || res is DBNull ? null : Convert.ToString(res);
    }
}
