using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Shiguang.App.Services;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Xunit;
using Xunit.Abstractions;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// S5 one-pass acceptance: the V4 engine driven through the
/// production application path — SyncCoordinator in candidate
/// mode (the same routing the candidate build uses), normal
/// business SQLite databases, real encryption, mock WebDAV.
/// No AttachV4TestSync, no copied key metadata / database /
/// device id, no preset joined state: the second device joins
/// with the diary password alone, exactly like onboarding.
/// Entries are written through the diary repository save path
/// (the editor view-model itself is not driven headlessly).
/// </summary>
public sealed class ContentSyncV4S5OnePassTests(ITestOutputHelper output)
{
    private const string DiaryPassword = "s5-synthetic-diary-password";
    private static readonly WebDavCredentials Credentials = new(
        "https://dav.example.test/dav/shiguang-v4-test/", "synthetic-user",
        "synthetic-app-password");

    private sealed class MemoryCustody : IWebDavCredentialCustodyService
    {
        private WebDavCredentials? _stored;
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }

        public Task<WebDavCredentialStoreResult> StoreAsync(
            WebDavCredentials credentials, CancellationToken cancellationToken = default)
        {
            _stored = credentials;
            return Task.FromResult(WebDavCredentialStoreResult.Stored);
        }

        public Task<WebDavCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_stored is null
                ? WebDavCredentialRetrieveResult.Fail(
                    WebDavCredentialRetrieveOutcome.NotStored)
                : new WebDavCredentialRetrieveResult(
                    WebDavCredentialRetrieveOutcome.Retrieved, _stored));

        public Task<bool> ClearAsync(CancellationToken cancellationToken = default)
        {
            _stored = null;
            return Task.FromResult(true);
        }
    }

    private static SyncCoordinator CandidateCoordinator(
        ISyncLocalStore store,
        IDiaryEncryptionSession session,
        ISyncV4LocalStore v4Store,
        string noBackupDir,
        IWebDavClient client) =>
        new(
            store, session, new MemoryCustody(), new WebDavRequestGate(),
            noBackupDir,
            (_, _) => client,
            v4Store: v4Store,
            useV4Candidate: true);

    private static SyncCoordinator CoordinatorFor(
        V4TestDevice device, IWebDavClient client) =>
        CandidateCoordinator(
            device.LocalStore, device.Session, device.V4Store,
            device.NoBackupDir, client);

    private static async Task<(string Path, byte[] Encrypted)> InsertAttachmentAsync(
        V4TestDevice device, Guid entryId, string objectId, byte[] plain,
        bool writeFile = true)
    {
        var attId = Guid.NewGuid();
        var dek = RandomNumberGenerator.GetBytes(32);
        var wrappedDek = device.Session.WrapAttachmentDek(attId, entryId, dek);
        var attPath = Path.Combine(device.TempRoot, $"att-{objectId}.sgatt");
        byte[] encrypted;
        using (var src = new MemoryStream(plain))
        using (var dst = new MemoryStream())
        {
            await AttachmentCrypto.EncryptAsync(src, dst, dek);
            encrypted = dst.ToArray();
        }

        if (writeFile)
        {
            await File.WriteAllBytesAsync(attPath, encrypted);
        }

        await using var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = device.DbPath }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO DiaryAttachments
                (Id, DiaryEntryId, FileName, LocalPath, ContentType, Kind, SizeBytes, ContentHash,
                 CreatedAt, EncryptionVersion, WrappedDek, SyncObjectId, SyncObjectHash)
            VALUES ($id, $entryId, 'photo.png', $path, 'image/png', 'image', $size, $hash,
                    $now, 1, $dek, $objId, $hash);
            """;
        cmd.Parameters.AddWithValue("$id", attId.ToString());
        cmd.Parameters.AddWithValue("$entryId", entryId.ToString());
        cmd.Parameters.AddWithValue("$path", attPath);
        cmd.Parameters.AddWithValue("$size", plain.Length);
        cmd.Parameters.AddWithValue("$hash", SyncKeyDerivation.Sha256Hex(plain));
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$dek", wrappedDek);
        cmd.Parameters.AddWithValue("$objId", objectId);
        await cmd.ExecuteNonQueryAsync();
        return (attPath, encrypted);
    }

    [Fact]
    public async Task DualInstance_CreateJoinModifyConvergeDeleteRestart()
    {
        var serverDir = Path.Combine(
            Path.GetTempPath(), "Shiguang.S5.Dav", Guid.NewGuid().ToString("N"));
        using var pcClient = new DiskBackedV4WebDavClient(serverDir);
        using var phoneClient = new DiskBackedV4WebDavClient(serverDir);
        using var pc = await V4TestDevice.CreateAsync(pcClient, DiaryPassword);

        // PC: write three diaries (Chinese, Markdown, one image
        // attachment) through the normal repository save path,
        // then configure + initialize the fresh library.
        var e1 = await pc.SaveEntryAsync(
            "第一篇", "# 标题\n\n中文正文，**加粗**与列表：\n\n- 甲\n- 乙");
        var e2 = await pc.SaveEntryAsync("第二篇", "普通日记内容，带 emoji 🌙 与标点。");
        var e3 = await pc.SaveEntryAsync("第三篇", "带附件的一篇。");
        var imageBytes = RandomNumberGenerator.GetBytes(4096);
        await InsertAttachmentAsync(pc, e3.Id, "5a110000000000000000000000000001", imageBytes);

        using var pcSync = CoordinatorFor(pc, pcClient);
        Assert.True(pcSync.UsesV4Candidate);
        var configured = await pcSync.ConfigureAsync(Credentials, false);
        Assert.True(configured.Success, configured.ErrorDetail);
        Assert.Equal(SyncJoinCase.Initialize, configured.Assessment?.Case);

        var initialized = await pcSync.InitializeLibraryAsync();
        Assert.NotNull(initialized);
        Assert.True(
            initialized!.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"initialize: {initialized.Outcome} {initialized.Detail}");
        Assert.Equal(0, initialized.PendingCount);

        // Marker carries wrapped key material, never the password.
        var markerPath = Path.Combine(serverDir, "shiguang-sync", "library.json");
        var markerText = await File.ReadAllTextAsync(markerPath);
        Assert.Contains("keyMaterial", markerText);
        Assert.DoesNotContain(DiaryPassword, markerText);
        Assert.DoesNotContain("synthetic-app-password", markerText);

        // Phone: brand-new install, no book, no copied anything.
        var phoneRoot = Path.Combine(
            Path.GetTempPath(), "Shiguang.S5.Phone", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(phoneRoot);
        var phoneDb = Path.Combine(phoneRoot, "device.db");
        var phoneNoBackup = Path.Combine(phoneRoot, "no-backup");
        Directory.CreateDirectory(phoneNoBackup);
        var phoneStorage = new StorageOptions(phoneDb);
        var phoneDiary = new SqliteDiaryRepository(phoneStorage);
        var phoneSession = new DiaryEncryptionSession(phoneDiary);
        phoneDiary.EncryptionSession = phoneSession;
        Assert.False(phoneSession.HasEncryption);
        var phoneStore = new SqliteSyncStore(phoneStorage)
        {
            EncryptionSession = phoneSession,
        };
        var phoneV4Store = new SqliteSyncV4Store(phoneStorage);
        await phoneV4Store.EnsureSchemaAsync();

        using var phoneSync = CandidateCoordinator(
            phoneStore, phoneSession, phoneV4Store, phoneNoBackup, phoneClient);
        var phoneConfigured = await phoneSync.ConfigureAsync(Credentials, false);
        Assert.True(phoneConfigured.Success, phoneConfigured.ErrorDetail);
        Assert.Equal(SyncJoinCase.EmptyBookJoin, phoneConfigured.Assessment?.Case);

        // Wrong diary password: refused, nothing adopted.
        var wrong = await phoneSync.JoinEmptyBookAsync("wrong-password");
        Assert.Equal(SyncOutcome.WrongLibraryPassword, wrong?.Outcome);
        Assert.False(phoneSession.IsUnlocked);
        Assert.Empty(await phoneDiary.ListAsync());

        // Correct password joins and pulls all three + attachment.
        var joined = await phoneSync.JoinEmptyBookAsync(DiaryPassword);
        Assert.NotNull(joined);
        Assert.True(
            joined!.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"join: {joined.Outcome} {joined.Detail}");
        Assert.True(phoneSession.IsUnlocked);
        var phoneEntries = await phoneDiary.ListAsync();
        Assert.Equal(3, phoneEntries.Count);
        Assert.Equal(
            new[] { e1.Id, e2.Id, e3.Id }.OrderBy(id => id),
            phoneEntries.Select(e => e.Id).OrderBy(id => id));
        Assert.Contains("中文正文", phoneEntries.Single(e => e.Id == e1.Id).Content);
        var phoneBlob = await phoneStore.ReadAttachmentBlobAsync("5a110000000000000000000000000001");
        var pcBlob = await pc.LocalStore.ReadAttachmentBlobAsync("5a110000000000000000000000000001");
        Assert.NotNull(phoneBlob);
        Assert.Equal(pcBlob, phoneBlob);

        // Independent, stable device ids; same library identity.
        var pcDeviceId = await pc.EnsureDeviceIdAsync();
        var phoneDeviceId = await phoneStore.EnsureDeviceIdAsync(phoneNoBackup);
        Assert.NotEqual(pcDeviceId, phoneDeviceId);
        var pcStatus = await pcSync.GetStatusAsync();
        var phoneStatus = await phoneSync.GetStatusAsync();
        Assert.NotNull(pcStatus?.LibraryId);
        Assert.Equal(pcStatus!.LibraryId, phoneStatus?.LibraryId);
        Assert.Equal(V4DiarySyncService.ModeName, phoneStatus?.Mode);

        // Phone modifies all three; PC receives the edits.
        foreach (var entry in phoneEntries.OrderBy(e => e.Title))
        {
            entry.Content += "\n\n手机改过。";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            await phoneDiary.SaveAsync(entry);
        }

        var phonePush = await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        Assert.True(
            phonePush?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"phone push: {phonePush?.Outcome} {phonePush?.Detail}");
        var pcPull = await pcSync.SyncNowAsync(SyncTrigger.Manual);
        Assert.True(
            pcPull?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"pc pull: {pcPull?.Outcome} {pcPull?.Detail}");
        var pcEntries = await pc.DiaryRepo.ListAsync();
        Assert.Equal(3, pcEntries.Count);
        Assert.All(pcEntries, e => Assert.Contains("手机改过", e.Content));

        // Both add one while "offline" (no sync in between),
        // then converge to five with original ids intact.
        var pcNew = await pc.SaveEntryAsync("电脑新增", "电脑离线写的。");
        var phoneNewEntry = new DiaryEntry
        {
            Id = Guid.NewGuid(),
            BookId = phoneEntries[0].BookId,
            DirectoryId = DirectoryDefaults.LifeDiaryId,
            DiaryDate = new DateOnly(2026, 12, 25),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Title = "手机新增",
            Content = "手机离线写的。",
        };
        await phoneDiary.SaveAsync(phoneNewEntry);
        await pcSync.SyncNowAsync(SyncTrigger.Manual);
        await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        await pcSync.SyncNowAsync(SyncTrigger.Manual);
        var pcFive = await pc.DiaryRepo.ListAsync();
        var phoneFive = await phoneDiary.ListAsync();
        Assert.Equal(5, pcFive.Count);
        Assert.Equal(5, phoneFive.Count);
        Assert.Equal(
            pcFive.Select(e => e.Id).OrderBy(id => id),
            phoneFive.Select(e => e.Id).OrderBy(id => id));
        Assert.Contains(pcFive, e => e.Id == pcNew.Id);
        Assert.Contains(pcFive, e => e.Id == phoneNewEntry.Id);

        // Idle re-sync: no change, nothing pending, no duplicates.
        var idlePc = await pcSync.SyncNowAsync(SyncTrigger.Manual);
        var idlePhone = await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        output.WriteLine($"idle pc={idlePc?.Outcome} phone={idlePhone?.Outcome}");
        Assert.Equal(0, idlePc?.PendingCount);
        Assert.Equal(0, idlePhone?.PendingCount);
        Assert.Equal(5, (await pc.DiaryRepo.ListAsync()).Count);
        Assert.Equal(5, (await phoneDiary.ListAsync()).Count);

        // Hot single edit request count (target <= 12).
        pcClient.ResetCounters();
        var hot = pcFive.Single(e => e.Id == e2.Id);
        hot.Content += "\n热路径编辑。";
        hot.UpdatedAt = DateTimeOffset.UtcNow;
        await pc.DiaryRepo.SaveAsync(hot);
        var hotResult = await pcSync.SyncNowAsync(SyncTrigger.Manual);
        output.WriteLine(
            $"hot edit requests={pcClient.TotalRequests} get={pcClient.GetCount} "
            + $"put={pcClient.PutCount} list={pcClient.ListCount} "
            + $"mkcol={pcClient.MkcolCount} head={pcClient.HeadCount} "
            + $"outcome={hotResult?.Outcome}");
        Assert.True(
            pcClient.TotalRequests <= 12,
            $"hot single edit used {pcClient.TotalRequests} requests");
        await phoneSync.SyncNowAsync(SyncTrigger.Manual);

        // Concurrent edit of the same entry converges to one
        // version on both sides, still five entries.
        var pcCopy = (await pc.DiaryRepo.ListAsync()).Single(e => e.Id == e1.Id);
        pcCopy.Content = "电脑并发版本";
        pcCopy.UpdatedAt = DateTimeOffset.UtcNow;
        await pc.DiaryRepo.SaveAsync(pcCopy);
        var phoneCopy = (await phoneDiary.ListAsync()).Single(e => e.Id == e1.Id);
        phoneCopy.Content = "手机并发版本";
        phoneCopy.UpdatedAt = DateTimeOffset.UtcNow;
        await phoneDiary.SaveAsync(phoneCopy);
        await pcSync.SyncNowAsync(SyncTrigger.Manual);
        await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        await pcSync.SyncNowAsync(SyncTrigger.Manual);
        await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        var pcFinal = (await pc.DiaryRepo.ListAsync()).Single(e => e.Id == e1.Id);
        var phoneFinal = (await phoneDiary.ListAsync()).Single(e => e.Id == e1.Id);
        Assert.Equal(pcFinal.Content, phoneFinal.Content);
        Assert.Equal(5, (await pc.DiaryRepo.ListAsync()).Count);
        Assert.Equal(5, (await phoneDiary.ListAsync()).Count);

        // Soft delete -> recycle bin on the other side; restore;
        // permanent delete -> tombstone everywhere.
        await phoneDiary.DeleteAsync(e3.Id);
        _ = await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        _ = await pcSync.SyncNowAsync(SyncTrigger.Manual);
        Assert.DoesNotContain(await pc.DiaryRepo.ListAsync(), e => e.Id == e3.Id);
        Assert.Contains(await pc.DiaryRepo.ListDeletedAsync(), e => e.Id == e3.Id);

        await phoneDiary.RestoreAsync(e3.Id);
        await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        await pcSync.SyncNowAsync(SyncTrigger.Manual);
        Assert.Contains(await pc.DiaryRepo.ListAsync(), e => e.Id == e3.Id);

        await phoneDiary.DeleteAsync(e3.Id);
        await phoneDiary.DeletePermanentlyAsync(e3.Id);
        await phoneSync.SyncNowAsync(SyncTrigger.Manual);
        await pcSync.SyncNowAsync(SyncTrigger.Manual);
        Assert.DoesNotContain(await pc.DiaryRepo.ListAsync(), e => e.Id == e3.Id);
        Assert.DoesNotContain(await pc.DiaryRepo.ListDeletedAsync(), e => e.Id == e3.Id);
        Assert.Equal(4, (await pc.DiaryRepo.ListAsync()).Count);
        Assert.Equal(4, (await phoneDiary.ListAsync()).Count);

        // Phone restart: reopen the same database file, unlock
        // with the diary password, reconfigure, sync clean.
        phoneSync.Dispose();
        var reopenedStorage = new StorageOptions(phoneDb);
        var reopenedDiary = new SqliteDiaryRepository(reopenedStorage);
        var reopenedSession = new DiaryEncryptionSession(reopenedDiary);
        reopenedDiary.EncryptionSession = reopenedSession;
        Assert.Equal(
            DiaryUnlockResult.Success,
            await reopenedSession.UnlockAsync(DiaryPassword));
        var reopenedStore = new SqliteSyncStore(reopenedStorage)
        {
            EncryptionSession = reopenedSession,
        };
        var reopenedV4 = new SqliteSyncV4Store(reopenedStorage);
        using var reopenedSync = CandidateCoordinator(
            reopenedStore, reopenedSession, reopenedV4, phoneNoBackup, phoneClient);
        var reconfigured = await reopenedSync.ConfigureAsync(Credentials, false);
        Assert.True(reconfigured.Success, reconfigured.ErrorDetail);
        Assert.Equal(SyncJoinCase.SameKeyMerge, reconfigured.Assessment?.Case);
        var afterRestart = await reopenedSync.SyncNowAsync(SyncTrigger.Manual);
        Assert.True(
            afterRestart?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"after restart: {afterRestart?.Outcome} {afterRestart?.Detail}");
        await using (var conn = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = phoneDb }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT ObjectType, substr(ObjectId,1,13), ChangeKind, "
                + "substr(COALESCE(SemanticHash,'NULL'),1,13), "
                + "substr(COALESCE(LastSyncedHash,'NULL'),1,13) FROM SyncState WHERE Dirty = 1;";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                output.WriteLine(
                    $"restart dirty: {reader.GetString(0)} {reader.GetString(1)} {reader.GetString(2)} "
                    + $"hash={reader.GetString(3)} baseline={reader.GetString(4)}");
            }
        }

        Assert.Equal(0, afterRestart?.PendingCount);
        Assert.Equal(4, (await reopenedDiary.ListAsync()).Count);
        Assert.Equal(
            phoneDeviceId,
            await reopenedStore.EnsureDeviceIdAsync(phoneNoBackup));

        try { Directory.Delete(phoneRoot, recursive: true); } catch { }
        try { Directory.Delete(serverDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task SecondDeviceEditThenSoftDelete_Propagates()
    {
        var serverDir = Path.Combine(
            Path.GetTempPath(), "Shiguang.S5.Dav", Guid.NewGuid().ToString("N"));
        using var clientA = new DiskBackedV4WebDavClient(serverDir);
        using var clientB = new DiskBackedV4WebDavClient(serverDir);
        using var a = await V4TestDevice.CreateAsync(clientA, DiaryPassword);
        var entry = await a.SaveEntryAsync("原篇", "原始内容");
        using var syncA = CoordinatorFor(a, clientA);
        await syncA.ConfigureAsync(Credentials, false);
        var init = await syncA.InitializeLibraryAsync();
        Assert.True(init?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init {init?.Outcome} {init?.Detail}");

        using var b = await V4TestDevice.CreateAsync(clientB, DiaryPassword, joinFrom: a);
        using var syncB = CoordinatorFor(b, clientB);
        await syncB.ConfigureAsync(Credentials, false);
        var join = await syncB.MergeSameKeyAsync();
        Assert.True(join?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"join {join?.Outcome} {join?.Detail}");
        Assert.Single(await b.DiaryRepo.ListAsync());

        var bEntry = (await b.DiaryRepo.ListAsync())[0];
        bEntry.Content = "B 改过";
        bEntry.UpdatedAt = DateTimeOffset.UtcNow;
        await b.DiaryRepo.SaveAsync(bEntry);
        await syncB.SyncNowAsync(SyncTrigger.Manual);
        await syncA.SyncNowAsync(SyncTrigger.Manual);
        Assert.Equal("B 改过", (await a.DiaryRepo.ListAsync())[0].Content);

        await b.DiaryRepo.DeleteAsync(entry.Id);
        output.WriteLine(
            $"before delete-sync bLive={(await b.DiaryRepo.ListAsync()).Count} "
            + $"bDeleted={(await b.DiaryRepo.ListDeletedAsync()).Count}");
        var del = await syncB.SyncNowAsync(SyncTrigger.Manual);
        output.WriteLine(
            $"repro delete sync={del?.Outcome} bLive={(await b.DiaryRepo.ListAsync()).Count} "
            + $"bDeleted={(await b.DiaryRepo.ListDeletedAsync()).Count}");
        Assert.Empty(await b.DiaryRepo.ListAsync());
        Assert.Single(await b.DiaryRepo.ListDeletedAsync());
        await syncA.SyncNowAsync(SyncTrigger.Manual);
        Assert.Empty(await a.DiaryRepo.ListAsync());
        Assert.Single(await a.DiaryRepo.ListDeletedAsync());

        try { Directory.Delete(serverDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task EngineLevel_EditThenSoftDelete_Loop()
    {
        for (var i = 0; i < 8; i++)
        {
            var serverDir = Path.Combine(
                Path.GetTempPath(), "Shiguang.S5.Dav", Guid.NewGuid().ToString("N"));
            using var clientA = new DiskBackedV4WebDavClient(serverDir);
            using var clientB = new DiskBackedV4WebDavClient(serverDir);
            using var a = await V4TestDevice.CreateAsync(clientA, DiaryPassword);
            var entry = await a.SaveEntryAsync("原篇", "原始内容");
            var engA = a.CreateEngine();
            await engA.InitializeLibraryAsync();
            await engA.SyncRoundAsync();

            using var b = await V4TestDevice.CreateAsync(clientB, DiaryPassword, joinFrom: a);
            var applies = new List<string>();
            ContentSyncV4Options Opts(V4TestDevice d) => new()
            {
                NoBackupDirectory = d.NoBackupDir,
                FaultHook = stage =>
                {
                    if (stage.StartsWith("after_apply", StringComparison.Ordinal))
                    {
                        applies.Add(stage);
                    }
                },
            };
            var engB = b.CreateEngine(Opts(b));
            await engB.SyncRoundAsync();
            var bEntry = (await b.DiaryRepo.ListAsync())[0];
            bEntry.Content = "B 改过";
            bEntry.UpdatedAt = DateTimeOffset.UtcNow;
            await b.DiaryRepo.SaveAsync(bEntry);
            await engB.SyncRoundAsync();
            await a.CreateEngine(Opts(a)).SyncRoundAsync();
            Assert.Equal("B 改过", (await a.DiaryRepo.ListAsync())[0].Content);

            applies.Clear();
            await b.DiaryRepo.DeleteAsync(entry.Id);
            var del = await b.CreateEngine(Opts(b)).SyncRoundAsync();
            var bLive = await b.DiaryRepo.ListAsync();
            var bDeleted = await b.DiaryRepo.ListDeletedAsync();
            output.WriteLine(
                $"iter{i}: outcome={del.Outcome} pulled={del.Metrics.PulledCount} "
                + $"pushed={del.Metrics.PushedCount} applies=[{string.Join(",", applies)}] "
                + $"bLive={bLive.Count} bDeleted={bDeleted.Count} "
                + $"content={(bLive.Count > 0 ? bLive[0].Content : "-")}");
            Assert.Empty(bLive);
            Assert.Single(bDeleted);
            try { Directory.Delete(serverDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MissingAttachment_PartialNotSuccess_ThenRefillCompletes()
    {
        var serverDir = Path.Combine(
            Path.GetTempPath(), "Shiguang.S5.Dav", Guid.NewGuid().ToString("N"));
        using var client = new DiskBackedV4WebDavClient(serverDir);
        using var pc = await V4TestDevice.CreateAsync(client, DiaryPassword);
        var healthy = await pc.SaveEntryAsync("健康篇", "这篇没问题。");
        var broken = await pc.SaveEntryAsync("缺附件篇", "附件文件丢了。");
        var (missingPath, missingEncrypted) = await InsertAttachmentAsync(
            pc, broken.Id, "5a110000000000000000000000000002", RandomNumberGenerator.GetBytes(1024),
            writeFile: false);

        using var sync = CoordinatorFor(pc, client);
        var configured = await sync.ConfigureAsync(Credentials, false);
        Assert.True(configured.Success, configured.ErrorDetail);
        var initialized = await sync.InitializeLibraryAsync();
        output.WriteLine(
            $"missing-att init: {initialized?.Outcome} pending={initialized?.PendingCount} "
            + $"detail={initialized?.Detail}");
        // Partial must never read as full success.
        Assert.Equal(SyncOutcome.Deferred, initialized?.Outcome);
        Assert.True(initialized!.PendingCount > 0);
        _ = healthy;

        // Refill the exact encrypted file, retry completes.
        await File.WriteAllBytesAsync(missingPath, missingEncrypted);

        var retried = await sync.SyncNowAsync(SyncTrigger.Manual);
        output.WriteLine(
            $"missing-att retry: {retried?.Outcome} pending={retried?.PendingCount} "
            + $"detail={retried?.Detail}");
        Assert.True(
            retried?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"retry: {retried?.Outcome} {retried?.Detail}");
        Assert.Equal(0, retried?.PendingCount);

        try { Directory.Delete(serverDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task ForeignLibrary_RefusedAndUntouched()
    {
        var serverDir = Path.Combine(
            Path.GetTempPath(), "Shiguang.S5.Dav", Guid.NewGuid().ToString("N"));
        var syncRoot = Path.Combine(serverDir, "shiguang-sync");
        Directory.CreateDirectory(syncRoot);
        var legacyMarker = """{"schemaVersion":3,"mode":"sharded","libraryId":"legacy"}""";
        await File.WriteAllTextAsync(
            Path.Combine(syncRoot, "library.json"), legacyMarker);
        await File.WriteAllTextAsync(
            Path.Combine(syncRoot, "keep-me.txt"), "do not touch");

        using var client = new DiskBackedV4WebDavClient(serverDir);
        using var pc = await V4TestDevice.CreateAsync(client, DiaryPassword);
        await pc.SaveEntryAsync("本地篇", "不应上传到异库。");
        using var sync = CoordinatorFor(pc, client);
        var configured = await sync.ConfigureAsync(Credentials, false);
        Assert.True(configured.Success, configured.ErrorDetail);
        Assert.Equal(
            SyncJoinCase.ForeignLibraryRefused, configured.Assessment?.Case);

        var initialized = await sync.InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.LibraryInconsistent, initialized?.Outcome);
        Assert.Equal(
            legacyMarker,
            await File.ReadAllTextAsync(Path.Combine(syncRoot, "library.json")));
        Assert.Equal(
            "do not touch",
            await File.ReadAllTextAsync(Path.Combine(syncRoot, "keep-me.txt")));
        Assert.False(Directory.Exists(Path.Combine(syncRoot, "content")));

        // Wipe is refused outright in candidate mode.
        var wipe = await sync.WipeServerAndInitializeAsync();
        Assert.Equal(SyncOutcome.LibraryInconsistent, wipe?.Outcome);
        Assert.Equal(
            "do not touch",
            await File.ReadAllTextAsync(Path.Combine(syncRoot, "keep-me.txt")));

        try { Directory.Delete(serverDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task IntentRecovery_VerifiedBodiesNotReuploaded()
    {
        var serverDir = Path.Combine(
            Path.GetTempPath(), "Shiguang.S5.Dav", Guid.NewGuid().ToString("N"));
        using var client = new DiskBackedV4WebDavClient(serverDir);
        using var pc = await V4TestDevice.CreateAsync(client, DiaryPassword);
        var engine = pc.CreateEngine();
        var init = await engine.InitializeLibraryAsync();
        Assert.Equal(ContentSyncV4Outcome.Completed, init.Outcome);
        await pc.SaveEntryAsync("恢复篇一", "崩溃恢复正文一。");
        await pc.SaveEntryAsync("恢复篇二", "崩溃恢复正文二。");

        var crashing = pc.CreateEngine(new ContentSyncV4Options
        {
            NoBackupDirectory = pc.NoBackupDir,
            FaultHook = stage =>
            {
                if (stage == "after_body_readback_before_delta")
                {
                    throw new InvalidOperationException("simulated crash");
                }
            },
        });
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => crashing.SyncRoundAsync());
        var bodyPutsBefore =
            client.PutCountsByCategory.GetValueOrDefault("body_entry")
            + client.PutCountsByCategory.GetValueOrDefault("body_pack");
        Assert.True(bodyPutsBefore > 0);
        var bytesBefore = client.BytesUploaded;

        // Restart: new engine instance, same database + server.
        var recovered = pc.CreateEngine();
        var result = await recovered.SyncRoundAsync();
        output.WriteLine(
            $"recovery outcome={result.Outcome} bodyPuts {bodyPutsBefore}->"
            + $"{client.PutCountsByCategory.GetValueOrDefault("body_entry") + client.PutCountsByCategory.GetValueOrDefault("body_pack")} "
            + $"bytesUp {bytesBefore}->{client.BytesUploaded}");
        Assert.True(
            result.Outcome is ContentSyncV4Outcome.Completed
                or ContentSyncV4Outcome.NoChange,
            $"recovery: {result.Outcome} {result.Diagnostic}");
        var bodyPutsAfter =
            client.PutCountsByCategory.GetValueOrDefault("body_entry")
            + client.PutCountsByCategory.GetValueOrDefault("body_pack");
        Assert.Equal(bodyPutsBefore, bodyPutsAfter);

        try { Directory.Delete(serverDir, recursive: true); } catch { }
    }
}
