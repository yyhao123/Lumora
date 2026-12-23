using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

// B2 device harnesses run Argon2id unlocks per device; under full parallel
// load that CPU pressure starves Avalonia dispatcher tests into thread-
// ownership races. Serialize this collection against the rest of the suite.
[CollectionDefinition("SyncEngineB2", DisableParallelization = true)]
public sealed class SyncEngineB2Collection
{
}

/// <summary>
/// WebDAV sync B2 engine + storage core (plan §五 B2): dual-
/// database fake-transport tests. Every write path on the
/// M11 enumeration is exercised as "edit here, sync, visible
/// on the other device", plus conflict/tombstone/horizon/
/// integrity/backoff paths.
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncEngineB2Tests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class Device : IDisposable
    {
        public required string DirectoryPath { get; init; }
        public required StorageOptions Storage { get; init; }
        public required SqliteDiaryRepository Diary { get; init; }
        public required SqliteDiaryCategoryRepository Categories { get; init; }
        public required SqliteDiaryTagRepository Tags { get; init; }
        public required SqliteAttachmentRepository Attachments { get; init; }
        public required SqliteTemplateService Templates { get; init; }
        public required SqliteSettingsService Settings { get; init; }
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

        public async Task<SyncResult> SyncAsync() =>
            await Engine.SyncAsync(SyncTrigger.Manual);

        public string RawScalar(string sql)
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = Storage.DatabasePath }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar()?.ToString() ?? "";
        }

        public void RawExecute(string sql)
        {
            using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = Storage.DatabasePath }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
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
        IWebDavClient server,
        Device? copyKeyFrom = null,
        SyncEngineOptions? optionsOverride = null,
        IWebDavRequestGate? gate = null,
        bool diarySnapshotEnabled = true)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage) { EncryptionSession = session };
        var options = optionsOverride ?? new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            EngineOwnsGating = gate is not null,
            DiarySnapshotEnabled = diarySnapshotEnabled,
        };
        var device = new Device
        {
            DirectoryPath = directory,
            Storage = storage,
            Diary = diary,
            Categories = new SqliteDiaryCategoryRepository(storage),
            Tags = new SqliteDiaryTagRepository(storage),
            Attachments = new SqliteAttachmentRepository(storage),
            Templates = new SqliteTemplateService(storage),
            Settings = new SqliteSettingsService(storage),
            Session = session,
            Store = store,
            Engine = new SyncEngine(store, session, server, options, gate),
        };

        if (copyKeyFrom is null)
        {
            await session.SetupAsync(Password, FastParameters());
        }
        else
        {
            // Same-key join (backup restore): same wrapped
            // material, unlock with the same password.
            var meta = await copyKeyFrom.Diary.GetMetaAsync();
            await diary.SaveMetaAsync(meta!);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        }

        return device;
    }

    private static async Task<(Device A, Device B)> CreatePairAsync(
        IWebDavClient server, bool diarySnapshotEnabled = true)
    {
        var a = await CreateDeviceAsync(server, diarySnapshotEnabled: diarySnapshotEnabled);
        var init = await a.Engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        var b = await CreateDeviceAsync(server, copyKeyFrom: a, diarySnapshotEnabled: diarySnapshotEnabled);
        var adopt = await b.Engine.AdoptLibraryBindingAsync();
        Assert.Equal(SyncOutcome.Completed, adopt.Outcome);
        var sync = await b.SyncAsync();
        Assert.True(sync.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"b first sync: {sync.Outcome} {sync.Detail}");
        await a.SyncAsync();
        return (a, b);
    }

    private static async Task<byte[]> ReadAttachmentPlaintextAsync(
        Device device, DiaryAttachment attachment) =>
        await new AttachmentStorageService(device.Storage, device.Attachments, device.Session)
            .ReadAllBytesAsync(attachment);

    private static SyncManifest ReadManifest(FakeWebDavServer server) =>
        SyncManifestCodec.Deserialize(server.ReadRaw(SyncLayout.ManifestPath)!);

    // ---- migration ----

    private static void ReleaseDatabase(string directory)
    {
        // Windows keeps pooled SQLite file handles open after Dispose.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "shiguang.db"),
        }.ToString());
        SqliteConnection.ClearPool(connection);
    }

    [Fact]
    public async Task MigrationV14_FreshAndUpgrade_Idempotent()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "shiguang.db");
            await DatabaseMigrator.EnsureMigratedAsync(path);
            await DatabaseMigrator.EnsureMigratedAsync(path); // idempotent
            Assert.Equal(20, DatabaseMigrator.CurrentVersion);

            await using var connection = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*) FROM sqlite_master WHERE type='table'
                AND name IN ('SyncState','SyncTombstones','SyncConflicts','SyncMeta');
                """;
            Assert.Equal(4L, Convert.ToInt64(await command.ExecuteScalarAsync()));
            command.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('DiaryAttachments') WHERE name='ContentHash';";
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
            command.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='IX_DiaryAttachments_ContentHash';";
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync()));
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(20, Convert.ToInt32(await command.ExecuteScalarAsync()));
        }
        finally
        {
            ReleaseDatabase(directory);
            System.IO.Directory.Delete(directory, recursive: true);
        }
    }

    // ---- write-path enumeration: edit here, visible there ----

    [Fact]
    public async Task WritePaths_EntryCategoryTagAttachmentTemplateSettingBookPointer_SyncToOtherDevice()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var category = await a.Categories.CreateAsync("工作");
        var entry = await a.WriteEntryAsync("第一篇", "<p>正文一</p>");
        entry.CategoryId = category.Id;
        entry.Mood = "平静";
        entry.IsPinned = true;
        await a.Diary.UpdateMetadataAsync(entry); // metadata path bypassing SaveAsync
        var tag = await a.Tags.GetOrCreateAsync("重要");
        await a.Tags.AssignAsync(entry.Id, tag.Id);

        var attachmentPath = Path.Combine(a.DirectoryPath, "photo.bin");
        await File.WriteAllBytesAsync(attachmentPath, [1, 2, 3, 4, 5]);
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entry.Id,
            FileName = "photo.bin",
            LocalPath = attachmentPath,
            ContentType = "application/octet-stream",
            Kind = "file",
            SizeBytes = 5,
        };
        await a.Attachments.SaveAsync(attachment);

        var template = await a.Templates.CreateAsync("晨间页", "<p>模板正文秘密</p>");
        await a.Templates.SetDefaultAsync(template.Id);
        await a.Settings.SetAsync(SettingKeys.EditorFontSize, 18);
        await a.Settings.SetAsync(SettingKeys.ProfileNickname, "不应同步的昵称");
        var book = await a.Diary.GetDefaultBookAsync();
        await a.Diary.RenameBookAsync(book.Id, "时光手记");

        var push = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Completed, push.Outcome);
        var pull = await b.SyncAsync();
        Assert.Equal(SyncOutcome.Completed, pull.Outcome);

        var bEntries = await b.Diary.ListAsync();
        var bEntry = Assert.Single(bEntries);
        Assert.Equal("第一篇", bEntry.Title);
        Assert.Equal("<p>正文一</p>", bEntry.Content);
        Assert.Equal(category.Id, bEntry.CategoryId);
        Assert.Equal("平静", bEntry.Mood);
        Assert.True(bEntry.IsPinned);
        var bTags = await b.Tags.GetTagNamesByEntryAsync();
        Assert.Contains("重要", bTags[entry.Id]);
        var bCategories = await b.Categories.ListAsync();
        Assert.Contains(bCategories, c => c.Id == category.Id && c.Name == "工作");
        var bAttachments = await b.Attachments.ListByEntryAsync(entry.Id);
        var bAttachment = Assert.Single(bAttachments);
        Assert.Equal("photo.bin", bAttachment.FileName);
        Assert.True(File.Exists(bAttachment.LocalPath));
        Assert.Equal(1, bAttachment.EncryptionVersion);
        Assert.EndsWith(".sgatt", bAttachment.LocalPath);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 },
            await ReadAttachmentPlaintextAsync(b, bAttachment));
        var bTemplate = await b.Templates.GetAsync(template.Id);
        Assert.NotNull(bTemplate);
        Assert.Equal("<p>模板正文秘密</p>", bTemplate!.Content);
        var bDefault = await b.Templates.GetDefaultAsync();
        Assert.Equal(template.Id, bDefault?.Id);
        Assert.Equal(18, await b.Settings.GetAsync(SettingKeys.EditorFontSize, 15));
        Assert.Equal(SettingKeys.DefaultProfileNickname,
            await b.Settings.GetAsync(SettingKeys.ProfileNickname, SettingKeys.DefaultProfileNickname));
        Assert.Equal("时光手记",
            b.RawScalar($"SELECT Name FROM DiaryBooks WHERE Id = '{book.Id}';"));

        // Server-side: template body encrypted, entry envelope
        // verbatim, nickname nowhere in the manifest.
        var manifest = ReadManifest(server);
        Assert.DoesNotContain(manifest.Descriptors,
            d => d.ObjectId == SettingKeys.ProfileNickname);
        var templateDescriptor = manifest.Descriptors.Single(
            d => d.ObjectType == SyncObjectType.Template);
        var templateBytes = server.ReadRaw(SyncLayout.TemplateVersionPath(
            template.Id, templateDescriptor.SemanticHash))!;
        Assert.DoesNotContain("模板正文秘密", Encoding.UTF8.GetString(templateBytes));
        var entryDescriptor = manifest.Descriptors.Single(
            d => d.ObjectType == SyncObjectType.Entry);
        var entryBytes = server.ReadRaw(SyncLayout.EntryVersionPath(
            entry.Id, entryDescriptor.SemanticHash))!;
        var payload = JsonSerializer.Deserialize(
            entryBytes, SyncJsonContext.Default.SyncEntryPayload)!;
        Assert.Equal(
            a.RawScalar($"SELECT Content FROM DiaryEntries WHERE Id = '{entry.Id}';"),
            payload.ContentEnvelope);

        // Echo suppression: B syncing again sends nothing.
        var putsBefore = server.RequestLog.Count(r => r.StartsWith("PUT"));
        var again = await b.SyncAsync();
        Assert.Equal(SyncOutcome.NoChange, again.Outcome);
        Assert.Equal(putsBefore, server.RequestLog.Count(r => r.StartsWith("PUT")));
    }

    private static async Task<DiaryEntry> WriteImageEntryAsync(Device device, string title, byte[] bytes)
    {
        var entry = await device.WriteEntryAsync(title, "正文");
        var storage = new AttachmentStorageService(device.Storage, device.Attachments, device.Session);
        using var stream = new MemoryStream(bytes);
        var image = await storage.SaveImageAsync(entry.Id, stream);
        entry.EditorMode = EntryEditorMode.Markdown;
        entry.Content = $"正文\n\n![image]({image.RelativePath})";
        await device.Diary.SaveAsync(entry);
        return entry;
    }

    [Fact]
    public async Task SyncedImage_ReadingPageEmbedsLocalBytes()
    {
        var (a, b) = await CreatePairAsync(new FakeWebDavServer());
        using var _a = a;
        using var _b = b;
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=";
        var original = await WriteImageEntryAsync(a, "带图", Convert.FromBase64String(png));
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        var entry = Assert.Single(await b.Diary.ListAsync());
        var page = ReadingViewModel.Create(entry, new EditorDocumentService(b.Storage, b.Session),
            new MarkdownRenderService(), EditorPalette.Light, "Default", 16);
        Assert.Contains($"src=\"data:image/png;base64,{png}\"", page.DocumentHtml);
        Assert.Equal(original.Content, entry.Content);
        var attachment = Assert.Single(await b.Attachments.ListByEntryAsync(entry.Id));
        File.Delete(attachment.LocalPath);
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        Assert.Equal(png, Convert.ToBase64String(
            await ReadAttachmentPlaintextAsync(b, attachment)));
        Assert.Equal(SyncOutcome.NoChange, (await b.SyncAsync()).Outcome);
    }

    [Fact]
    public async Task SyncedImage_ReusedAcrossEntriesLandsInBothFoldersAndRepairsOldMissingCopy()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;
        byte[] bytes = [1, 2, 3];
        var first = await WriteImageEntryAsync(a, "第一篇", bytes);
        var second = await WriteImageEntryAsync(a, "第二篇", bytes);
        var editor = new EditorDocumentService(a.Storage, a.Session);
        foreach (var note in new[] { first, second })
        {
            var display = editor.ToDisplayMarkdown(note.Content);
            Assert.Equal(note.Content, editor.FromDisplayMarkdown(display, note.Id));
        }
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        var one = Assert.Single(await b.Attachments.ListByEntryAsync(first.Id));
        var two = Assert.Single(await b.Attachments.ListByEntryAsync(second.Id));
        Assert.Equal(bytes, await ReadAttachmentPlaintextAsync(b, one));
        Assert.Equal(bytes, await ReadAttachmentPlaintextAsync(b, two));
        File.Delete(one.LocalPath);
        await b.SyncAsync();
        Assert.Equal(bytes, await ReadAttachmentPlaintextAsync(b, one));
        Assert.Empty(await b.Store.GetMissingAttachmentsAsync());
    }

    [Fact]
    public async Task SyncedImage_MissingRemoteBlobDoesNotCommitBrokenEntry()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;
        byte[] bytes = [1, 2, 3];
        await WriteImageEntryAsync(a, "带图", bytes);
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);
        // Stage 2: the object lives under a random id, not the
        // plaintext hash; find it from the upload log.
        var path = server.RequestLog
            .Where(r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"))
            .Select(r => r[4..]).Single();
        Assert.DoesNotContain(SyncKeyDerivation.Sha256Hex(bytes), path);
        var ciphertext = server.ReadRaw(path)!;
        await server.DeleteAsync(path);
        Assert.Equal(SyncOutcome.IntegrityStopped, (await b.SyncAsync()).Outcome);
        Assert.Empty(await b.Diary.ListAsync());
        server.SeedFile(path, ciphertext);
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        Assert.Empty(await b.Store.GetMissingAttachmentsAsync());
    }

    [Fact]
    public async Task AttachmentImage_BodyReferenceResolvesOnReceivingDevice()
    {
        // Regression (2026-12-19): PC entry with an image synced to
        // the phone, entry visible, image broken. The blob landed
        // under a fresh random stored name while the body kept
        // referencing the source device's stored path.
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("带图", "占位");
        var storedName = $"photo_{Guid.NewGuid():N}.png";
        var relative = $"attachments/{entry.Id:N}/{storedName}";
        entry.Content = $"正文\n\n![image]({relative})";
        await a.Diary.SaveAsync(entry);

        var folder = Path.Combine(a.DirectoryPath, "attachments", entry.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        var sourcePath = Path.Combine(folder, storedName);
        await File.WriteAllBytesAsync(sourcePath, [9, 8, 7, 6]);
        await a.Attachments.SaveAsync(new DiaryAttachment
        {
            DiaryEntryId = entry.Id,
            FileName = "photo.png",
            LocalPath = sourcePath,
            ContentType = "image/png",
            Kind = "image",
            SizeBytes = 4,
        });

        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);

        var bEntry = Assert.Single(await b.Diary.ListAsync());
        Assert.Contains(relative, bEntry.Content);
        // Stage 2: ciphertext lands at the referenced name plus
        // .sgatt; display resolution maps the body reference to it.
        var landed = Path.Combine(
            b.DirectoryPath, "attachments", entry.Id.ToString("N"), storedName + ".sgatt");
        Assert.True(File.Exists(landed), "ciphertext must land beside the path the body references");
        var bAttachment = Assert.Single(await b.Attachments.ListByEntryAsync(entry.Id));
        Assert.Equal(landed, bAttachment.LocalPath);
        Assert.Equal(new byte[] { 9, 8, 7, 6 },
            await ReadAttachmentPlaintextAsync(b, bAttachment));
    }

    [Fact]
    public async Task WritePaths_SoftDeleteRestoreAttachmentRenameDeleteCategoryRename_Sync()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var category = await a.Categories.CreateAsync("旧名");
        var entry = await a.WriteEntryAsync("篇", "<p>x</p>");
        var attachmentPath = Path.Combine(a.DirectoryPath, "a.bin");
        await File.WriteAllBytesAsync(attachmentPath, [9]);
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entry.Id, FileName = "a.bin", LocalPath = attachmentPath,
            ContentType = "application/octet-stream", Kind = "file", SizeBytes = 1,
        };
        await a.Attachments.SaveAsync(attachment);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());

        await a.Categories.RenameAsync(category.Id, "新名");
        attachment.FileName = "renamed.bin";
        await a.Attachments.SaveAsync(attachment); // rename path
        await a.Diary.DeleteAsync(entry.Id); // soft delete
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Single(await b.Diary.ListDeletedAsync());
        Assert.Contains(await b.Categories.ListAsync(), c => c.Name == "新名");

        await a.Diary.RestoreAsync(entry.Id);
        await a.Attachments.DeleteAsync(attachment.Id);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());
        Assert.Empty(await b.Attachments.ListByEntryAsync(entry.Id));
    }

    [Fact]
    public async Task CategoryDelete_TombstoneForcesEntryCategoryNullAcrossDevices()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var category = await a.Categories.CreateAsync("待删分类");
        var entry = await a.WriteEntryAsync("篇", "<p>x</p>");
        entry.CategoryId = category.Id;
        await a.Diary.UpdateMetadataAsync(entry);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Equal(category.Id, (await b.Diary.ListAsync())[0].CategoryId);

        await a.Categories.DeleteAsync(category.Id);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.DoesNotContain(await b.Categories.ListAsync(), c => c.Id == category.Id);
        Assert.Null((await b.Diary.ListAsync())[0].CategoryId);
        // And it stays deleted after another round both ways.
        await b.SyncAsync();
        await a.SyncAsync();
        Assert.DoesNotContain(await a.Categories.ListAsync(), c => c.Id == category.Id);
    }

    [Fact]
    public async Task TemplateDelete_TombstoneAndDefaultPointerCleared()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var template = await a.Templates.CreateAsync("模板", "<p>t</p>");
        await a.Templates.SetDefaultAsync(template.Id);
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Equal(template.Id, (await b.Templates.GetDefaultAsync())?.Id);

        await a.Templates.DeleteAsync(template.Id);
        var deleteRound = await a.SyncAsync();
        Assert.Equal(0, deleteRound.PendingCount);
        await b.SyncAsync();
        Assert.Equal(0, await b.Store.PendingCountAsync());
        Assert.Null(await b.Templates.GetAsync(template.Id));
        Assert.Null(await b.Templates.GetDefaultAsync());
    }

    [Fact]
    public async Task PermanentDelete_TombstonePropagatesNeverResurrects_GcAfterGrace()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("彻底删", "<p>gone</p>");
        // removed=0: permanent delete of a live entry raises no tombstone.
        await a.Diary.DeletePermanentlyAsync(entry.Id);
        Assert.Equal("0", a.RawScalar("SELECT COUNT(*) FROM SyncTombstones;"));
        Assert.Single(await a.Diary.ListAsync());

        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());
        var descriptor = ReadManifest(server).Descriptors.Single(
            d => d.ObjectType == SyncObjectType.Entry);
        var versionPath = SyncLayout.EntryVersionPath(entry.Id, descriptor.SemanticHash);
        Assert.True(server.Exists(versionPath));

        await a.Diary.DeleteAsync(entry.Id);
        await a.Diary.DeletePermanentlyAsync(entry.Id);
        Assert.Equal("1", a.RawScalar("SELECT COUNT(*) FROM SyncTombstones;"));
        var deleteRound = await a.SyncAsync();
        // The tombstone's dirty mark must clear once published:
        // the object is gone locally, so nothing else ever acks
        // it and 待同步 would stick above zero forever
        // (2026-12-20 user report: 10 项一直同步不成功）.
        Assert.Equal(0, deleteRound.PendingCount);
        Assert.Equal(0, await a.Store.PendingCountAsync());
        await b.SyncAsync();
        Assert.Equal(0, await b.Store.PendingCountAsync());
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Empty(await b.Diary.ListDeletedAsync());

        // Grace round: next successful syncs GC the version file.
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        Assert.False(server.Exists(versionPath));
        // Never resurrects.
        await b.SyncAsync();
        await a.SyncAsync();
        Assert.Empty(await a.Diary.ListAsync());
        Assert.Empty(await b.Diary.ListAsync());
    }

    // ---- conflicts / convergence ----

    [Fact]
    public async Task Conflict_BothEdit_LastSyncWins_LoserCollected()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("原题", "<p>原文</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        var aEntry = (await a.Diary.ListAsync())[0];
        aEntry.Content = "<p>A 版</p>";
        await a.Diary.SaveAsync(aEntry);
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 版</p>";
        await b.Diary.SaveAsync(bEntry);

        // A publishes first, B syncs later and wins by
        // publish order; no conflict record anywhere and the
        // losing version file is collected (central orphan GC).
        await a.SyncAsync();
        var aHash = ReadManifest(server).Descriptors
            .Single(d => d.ObjectId == entry.Id.ToString("D")).SemanticHash;
        await b.SyncAsync();
        await a.SyncAsync();

        Assert.Equal("<p>B 版</p>", (await a.Diary.ListAsync())[0].Content);
        Assert.Equal("<p>B 版</p>", (await b.Diary.ListAsync())[0].Content);
        var manifest = ReadManifest(server);
        Assert.Empty(manifest.Conflicts);
        Assert.Empty(await a.Store.LoadConflictsAsync());
        Assert.Empty(await b.Store.LoadConflictsAsync());
        Assert.False(server.Exists(
            SyncLayout.EntryVersionPath(entry.Id, aHash)),
            "loser version file collected");
    }

    [Fact]
    public async Task DoubleSameEdit_ConvergesWithoutConflict()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>原文</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        foreach (var device in new[] { a, b })
        {
            var entry = (await device.Diary.ListAsync())[0];
            entry.Content = "<p>改成一样</p>";
            await device.Diary.SaveAsync(entry);
        }

        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Empty(ReadManifest(server).Conflicts);
        Assert.Equal("<p>改成一样</p>", (await b.Diary.ListAsync())[0].Content);
    }

    [Fact]
    public async Task ThreeDevices_RandomOrder_Converge()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;
        var c = await CreateDeviceAsync(server, copyKeyFrom: a);
        using var _c = c;
        await c.Engine.AdoptLibraryBindingAsync();
        await c.SyncAsync();

        await a.WriteEntryAsync("A篇", "<p>a</p>");
        await b.WriteEntryAsync("B篇", "<p>b</p>");
        await c.WriteEntryAsync("C篇", "<p>c</p>");

        // Random-ish order, several rounds.
        foreach (var device in new[] { c, a, b, c, b, a, b, c, a })
        {
            await device.SyncAsync();
        }

        foreach (var device in new[] { a, b, c })
        {
            var titles = (await device.Diary.ListAsync())
                .Select(e => e.Title).OrderBy(t => t).ToList();
            Assert.Equal(new[] { "A篇", "B篇", "C篇" }, titles);
        }
    }

    [Fact]
    public async Task ClockSkew_PlusOneDay_PublishOrderStillConverges()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("题", "<p>原文</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        // B's clock is a day ahead: its HLC watermark jumps.
        var futureHlc = (DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds() << 16);
        await b.Store.SetMetaAsync(SyncMetaKeys.LastHlc, futureHlc.ToString());
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>B 未来版</p>";
        await b.Diary.SaveAsync(bEntry);
        var aEntry = (await a.Diary.ListAsync())[0];
        aEntry.Content = "<p>A 现在版</p>";
        await a.Diary.SaveAsync(aEntry);

        // Publish order ignores the skewed edit clock: B
        // syncs later, so B wins on both devices and no
        // conflict is recorded.
        await a.SyncAsync();
        await b.SyncAsync();
        await a.SyncAsync();
        Assert.Equal("<p>B 未来版</p>", (await a.Diary.ListAsync())[0].Content);
        Assert.Equal("<p>B 未来版</p>", (await b.Diary.ListAsync())[0].Content);
        Assert.Empty(ReadManifest(server).Conflicts);
        _ = entry;
    }

    [Fact]
    public async Task SemanticSuppression_ResaveSameContent_ZeroPuts()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>不变</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        var entry = (await a.Diary.ListAsync())[0];
        await a.Diary.SaveAsync(entry); // autosave, new nonce, same plaintext
        var putsBefore = server.RequestLog.Count(r => r.StartsWith("PUT"));
        var result = await a.SyncAsync();
        Assert.Equal(SyncOutcome.NoChange, result.Outcome);
        Assert.Equal(putsBefore, server.RequestLog.Count(r => r.StartsWith("PUT")));
    }

    [Fact]
    public async Task Reconciliation_RawSqlBypassJournal_IsDiscovered()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("旧题", "<p>x</p>");
        await a.SyncAsync();
        await b.SyncAsync();

        // Old build writing around the journal.
        a.RawExecute($"UPDATE DiaryEntries SET Title = '绕过journal的新题' WHERE Id = '{entry.Id}';");
        var result = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        await b.SyncAsync();
        Assert.Equal("绕过journal的新题", (await b.Diary.ListAsync())[0].Title);
    }

    // ---- integrity interceptions ----

    [Fact]
    public async Task ReplayOldManifest_Rejected()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("一", "<p>1</p>");
        await a.SyncAsync();
        var oldManifest = server.ReadRaw(SyncLayout.ManifestPath)!;
        await a.WriteEntryAsync("二", "<p>2</p>");
        await a.SyncAsync();
        await b.SyncAsync(); // B watermark advances

        server.Corrupt(SyncLayout.ManifestPath, oldManifest);
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Equal(2, (await b.Diary.ListAsync()).Count); // local data intact
    }

    [Fact]
    public async Task TamperedDescriptor_HmacRejected()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>x</p>");
        await a.SyncAsync();
        var manifest = ReadManifest(server);
        var tampered = manifest with
        {
            Descriptors = manifest.Descriptors
                .Select(d => d with { SemanticHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" })
                .ToList(),
        };
        server.Corrupt(SyncLayout.ManifestPath, SyncManifestCodec.Serialize(tampered));
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Empty(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task UnknownSchema_RefusesWrite()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>x</p>");
        await a.SyncAsync();
        var manifest = ReadManifest(server) with
        {
            SchemaVersion = SyncManifest.MaxSupportedSchemaVersion + 1,
            ManifestRevision = ReadManifest(server).ManifestRevision + 1,
            PrevManifestHash = SyncKeyDerivation.Sha256Hex(
                server.ReadRaw(SyncLayout.ManifestPath)!),
        };
        manifest = manifest with
        {
            Hmac = a.Session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(manifest)),
        };
        server.Corrupt(SyncLayout.ManifestPath, SyncManifestCodec.Serialize(manifest));

        await b.WriteEntryAsync("B新篇", "<p>b</p>");
        var putsBefore = server.RequestLog.Count(r => r.StartsWith("PUT"));
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.UpgradeRequired, result.Outcome);
        Assert.Equal(putsBefore, server.RequestLog.Count(r => r.StartsWith("PUT")));
    }

    [Fact]
    public async Task AlgNonePayload_RefusedOnPull()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("题", "<p>x</p>");
        await a.SyncAsync();
        var manifest = ReadManifest(server);
        var descriptor = manifest.Descriptors.Single(
            d => d.ObjectType == SyncObjectType.Entry);
        var payload = JsonSerializer.Deserialize(
            server.ReadRaw(SyncLayout.EntryVersionPath(entry.Id, descriptor.SemanticHash))!,
            SyncJsonContext.Default.SyncEntryPayload)!;
        var downgraded = payload with
        {
            ContentEnvelope = "<p>明文</p>",
            Encryption = new SyncEncryptionInfo { Alg = "none", KeyVersion = 1 },
        };
        server.Corrupt(
            SyncLayout.EntryVersionPath(entry.Id, descriptor.SemanticHash),
            JsonSerializer.SerializeToUtf8Bytes(
                downgraded, SyncJsonContext.Default.SyncEntryPayload));

        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Empty(await b.Diary.ListAsync());
    }

    // ---- gates / lock / backoff / debounce ----

    [Fact]
    public async Task EncryptionGate_PlaintextRowBlocksSync()
    {
        var server = new FakeWebDavServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        await a.WriteEntryAsync("密文", "<p>x</p>");
        a.RawExecute("UPDATE DiaryEntries SET Encryption = 0;");
        var result = await a.Engine.InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.EncryptionGateBlocked, result.Outcome);
    }

    [Fact]
    public async Task LockedSession_PausesWithPendingCount_UnlockResumes()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("待同步", "<p>x</p>");
        a.Session.Lock();
        var requestsBefore = server.RequestCount;
        var locked = await a.SyncAsync();
        Assert.Equal(SyncOutcome.LockedPaused, locked.Outcome);
        Assert.True(locked.PendingCount >= 1);
        Assert.Equal(requestsBefore, server.RequestCount); // zero network

        Assert.Equal(DiaryUnlockResult.Success, await a.Session.UnlockAsync(Password));
        var resumed = await a.Engine.SyncAsync(SyncTrigger.UnlockResume);
        Assert.Equal(SyncOutcome.Completed, resumed.Outcome);
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task RateLimit429_BackoffPersisted_401NoRetry()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>x</p>");
        server.ForcedStatusByMethod["GET"] = 429;
        var limited = await a.SyncAsync();
        Assert.Equal(SyncOutcome.RateLimited, limited.Outcome);
        Assert.NotNull(limited.NextEligibleAt);
        var status = await a.Engine.GetStatusAsync();
        Assert.NotNull(status.BackoffUntil);
        // Next round inside backoff: deferred without requests.
        server.ForcedStatusByMethod.Clear();
        var requestsBefore = server.RequestCount;
        var deferred = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Backoff, deferred.Outcome);
        Assert.Equal(requestsBefore, server.RequestCount);

        await a.Store.SetMetaAsync(SyncMetaKeys.BackoffUntilUtc, null);
        server.ForcedStatusByMethod["GET"] = 401;
        var unauthorized = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Unauthorized, unauthorized.Outcome);
        server.ForcedStatusByMethod.Clear();
    }

    [Fact]
    public async Task SlowHead_RefillsButAppliesInOrder()
    {
        var meter = new MeasuredDavClient(new FakeWebDavServer());
        // P2-C snapshot off: this test exercises the per-entry
        // pull pipeline the snapshot cache bypasses (covered
        // separately by DiarySnapshotTests).
        var (a, b) = await CreatePairAsync(meter, diarySnapshotEnabled: false);
        using var source = a;
        using var target = b;
        for (var i = 0; i < 12; i++) await a.WriteEntryAsync($"e{i}", "test");
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<Guid>();
        meter.Before = async (method, path, token) =>
        {
            if (method != "GET" || !path.StartsWith(SyncLayout.EntriesDirectory + "/")) return;
            order.Add(Guid.Parse(path.Split('/')[^2]));
            if (order.Count == 1) await release.Task.WaitAsync(token);
            else if (order.Count == 8) filled.SetResult();
        };
        var round = b.SyncAsync();
        try
        {
            await filled.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(await b.Diary.ListAsync());
            Assert.Equal(8, order.Count);
        }
        finally { release.TrySetResult(); }
        Assert.Equal(SyncOutcome.Completed, (await round).Outcome);
        Assert.Equal(12, order.Count);
        var applied = b.RawScalar("SELECT group_concat(Id) FROM (SELECT Id FROM DiaryEntries ORDER BY rowid)");
        Assert.Equal(order, applied.Split(',').Select(Guid.Parse));
        Assert.Equal(0, meter.Active);
    }

    [Fact]
    public async Task SlowUpload_RefillsAndDrainsWithoutPublishingOnFailure()
    {
        var server = new FakeWebDavServer();
        var meter = new MeasuredDavClient(server);
        using var a = await CreateDeviceAsync(meter);
        await a.Engine.InitializeLibraryAsync();
        var previous = server.ReadRaw(SyncLayout.ManifestPath);
        for (var i = 0; i < 9; i++) await a.WriteEntryAsync($"e{i}", "test");
        var fifth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var puts = 0;
        meter.Before = async (method, path, token) =>
        {
            if (method != "PUT" || !path.StartsWith(SyncLayout.EntriesDirectory + "/")) return;
            switch (Interlocked.Increment(ref puts))
            {
                case 1:
                    await fifth.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                    throw new WebDavSyncException(WebDavErrorKind.Unauthorized, "PUT", 401);
                case 5:
                    fifth.SetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    break;
            }
        };
        Assert.Equal(SyncOutcome.Unauthorized, (await a.SyncAsync()).Outcome);
        Assert.Equal(0, meter.Active);
        Assert.Equal(previous, server.ReadRaw(SyncLayout.ManifestPath));
        meter.Before = null;
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);
        Assert.Equal(9, ReadManifest(server).Descriptors.Count(d => d.ObjectType == SyncObjectType.Entry));
    }

    [Fact]
    public async Task NestedAttachments_CancellationDrainsAndRetryRestoresAll()
    {
        var meter = new MeasuredDavClient(new FakeWebDavServer());
        var (a, b) = await CreatePairAsync(meter);
        using var source = a;
        using var target = b;
        for (byte i = 0; i < 6; i++) await WriteImageEntryAsync(a, $"e{i}", [i, 2, 3]);
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var downloads = 0;
        meter.Before = async (method, path, token) =>
        {
            if (method != "GET" || !path.StartsWith(SyncLayout.AttachmentsDirectory + "/")) return;
            if (Interlocked.Increment(ref downloads) == 4) cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            b.Engine.SyncAsync(SyncTrigger.Manual, cancellationToken: cancel.Token));
        Assert.Equal(4, downloads);
        Assert.Equal(4, meter.Peak);
        Assert.Equal(0, meter.Active);
        Assert.Empty(await b.Diary.ListAsync());
        meter.Before = null;
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        Assert.Equal(6, (await b.Diary.ListAsync()).Count);
    }

    [Fact]
    public async Task ConcurrentPull_ManyEntries_OverlapAndAllArrive()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server, diarySnapshotEnabled: false);
        using var _a = a;
        using var _b = b;

        for (var i = 0; i < 12; i++)
        {
            await a.WriteEntryAsync($"题{i}", $"<p>{i}</p>");
        }

        await a.SyncAsync();
        // Slow every entry download so overlap is observable;
        // serial pull would cap MaxInFlightGets at 1.
        server.BeforeGetAsync = async (path, token) =>
        {
            if (path.StartsWith(SyncLayout.EntriesDirectory + "/", StringComparison.Ordinal))
            {
                await Task.Delay(50, token);
            }
        };
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        Assert.Equal(12, (await b.Diary.ListAsync()).Count);
        Assert.InRange(server.MaxInFlightGets, 3, 4);
    }

    [Fact]
    public async Task ConcurrentPull_RateLimitedMidPull_StopsWholeRound()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server, diarySnapshotEnabled: false);
        using var _a = a;
        using var _b = b;

        for (var i = 0; i < 12; i++)
        {
            await a.WriteEntryAsync($"题{i}", $"<p>{i}</p>");
        }

        await a.SyncAsync();
        var entryGets = 0;
        server.BeforeGetAsync = (path, _) =>
        {
            if (path.StartsWith(SyncLayout.EntriesDirectory + "/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref entryGets);
                throw new WebDavSyncException(
                    WebDavErrorKind.TooManyRequests, "GET", 429);
            }

            return Task.CompletedTask;
        };
        var limited = await b.SyncAsync();
        Assert.Equal(SyncOutcome.RateLimited, limited.Outcome);
        // Whole round stops: only the download window spent
        // entry requests, not all 12.
        Assert.InRange(entryGets, 1, 4);
        Assert.Empty(await b.Diary.ListAsync());
    }

    [Fact]
    public void DebouncePolicy_DoubleParameter()
    {
        // Retuned 2026-12-19: 5 s quiet / 30 s interval (was
        // 60 s / 2 min, which read as "sync is broken").
        Assert.Equal(TimeSpan.FromSeconds(5), SyncDebouncePolicy.EditQuietPeriod);
        Assert.Equal(TimeSpan.FromSeconds(30), SyncDebouncePolicy.MinimumPushInterval);

        var now = DateTimeOffset.UtcNow;
        var (allowed, next) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.DebouncedEdit, now, now.AddSeconds(-2), null, null);
        Assert.False(allowed);
        Assert.Equal(now.AddSeconds(3), next);

        (allowed, next) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.DebouncedEdit, now, now.AddSeconds(-6), now.AddSeconds(-10), null);
        Assert.False(allowed); // minimum interval
        Assert.Equal(now.AddSeconds(20), next);

        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.DebouncedEdit, now, now.AddSeconds(-6), now.AddSeconds(-31), null);
        Assert.True(allowed); // quiet + interval both met

        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.Manual, now, now, now, null);
        Assert.True(allowed); // manual crosses interval

        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.Manual, now, null, null, now.AddMinutes(5));
        Assert.False(allowed); // nothing crosses backoff

        // Foreground and app-open pulls cross the push
        // interval (the coordinator throttles foreground):
        // opening the app must always pull the other device's
        // edit, never defer it behind the last push.
        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.Foreground, now, null, now, null);
        Assert.True(allowed);
        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.AppOpen, now, null, now, null);
        Assert.True(allowed);
        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.AppOpen, now, null, null, now.AddMinutes(5));
        Assert.False(allowed); // backoff still binds app-open

        // Editor-exit sync crosses the interval (leaving the
        // editor is the sync moment in the silent-editing
        // scheme) but not a rate-limit backoff.
        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.EditorExit, now, now, now, null);
        Assert.True(allowed);
        (allowed, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.EditorExit, now, null, null, now.AddMinutes(5));
        Assert.False(allowed);
    }

    [Fact]
    public async Task DeviceIdDrift_CopiedDatabaseRegenerates()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;
        var originalId = await a.Store.GetMetaAsync(SyncMetaKeys.DeviceId);
        Assert.NotNull(originalId);

        // Whole-database copy to a new device: no no-backup copy.
        var copyDirectory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(copyDirectory);
        try
        {
            var copyStorage = new StorageOptions(Path.Combine(copyDirectory, "shiguang.db"));
            File.Copy(a.Storage.DatabasePath, copyStorage.DatabasePath);
            var copyStore = new SqliteSyncStore(copyStorage);
            var newId = await copyStore.EnsureDeviceIdAsync(
                Path.Combine(copyDirectory, "no-backup"));
            Assert.NotEqual(originalId, newId);
            // Stable afterwards.
            Assert.Equal(newId, await copyStore.EnsureDeviceIdAsync(
                Path.Combine(copyDirectory, "no-backup")));
        }
        finally
        {
            ReleaseDatabase(copyDirectory);
            System.IO.Directory.Delete(copyDirectory, recursive: true);
        }
    }

    // ---- horizon / expired / key material ----

    [Fact]
    public async Task ExpiredDevice_SuspectedDeletedBlocks_ResolveDiscard()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("将被彻底删", "<p>x</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());

        await a.Diary.DeleteAsync(entry.Id);
        await a.Diary.DeletePermanentlyAsync(entry.Id);
        await a.SyncAsync();

        // Simulate 91 days: tombstone cleared, horizon advanced.
        var manifest = ReadManifest(server);
        var tombstone = Assert.Single(manifest.Tombstones);
        var aged = manifest with
        {
            Tombstones = [],
            TombstoneHorizon = tombstone.DeletedHlc,
            ManifestRevision = manifest.ManifestRevision + 1,
            PrevManifestHash = SyncKeyDerivation.Sha256Hex(
                server.ReadRaw(SyncLayout.ManifestPath)!),
        };
        aged = aged with
        {
            Hmac = a.Session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(aged)),
        };
        server.Corrupt(SyncLayout.ManifestPath, SyncManifestCodec.Serialize(aged));

        // B edited it offline meanwhile.
        var bEntry = (await b.Diary.ListAsync())[0];
        bEntry.Content = "<p>离线编辑</p>";
        await b.Diary.SaveAsync(bEntry);

        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.ExpiredDevice, result.Outcome);
        Assert.Contains(result.SuspectedDeleted!,
            s => s.ObjectType == SyncObjectType.Entry);

        await b.Engine.ResolveExpiredAsync(
            keep: [], discard: result.SuspectedDeleted!);
        var after = await b.SyncAsync();
        Assert.True(after.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"{after.Outcome} {after.Detail}");
        // Discarded to recycle bin, never re-uploaded.
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Single(await b.Diary.ListDeletedAsync());
        Assert.DoesNotContain(ReadManifest(server).Descriptors,
            d => d.ObjectType == SyncObjectType.Entry);
    }

    [Fact]
    public async Task PasswordChange_GenerationIncrements_OldDeviceCarriesForward()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        await a.WriteEntryAsync("题", "<p>x</p>");
        await a.SyncAsync();
        await b.SyncAsync();
        var generationBefore = ReadManifest(server).KeyMaterial!.WrappedKeyGeneration;

        Assert.True(await a.Session.ChangePasswordAsync(
            Password, "a brand new password", FastParameters()));
        await a.SyncAsync();
        var manifest = ReadManifest(server);
        Assert.Equal(generationBefore + 1,
            manifest.KeyMaterial!.WrappedKeyGeneration);

        await b.SyncAsync();
        var status = await b.Engine.GetStatusAsync();
        Assert.True(status.PasswordChangedElsewhere);
        // B syncing again must not push the old material back.
        await b.WriteEntryAsync("B篇", "<p>b</p>");
        await b.SyncAsync();
        Assert.Equal(generationBefore + 1,
            ReadManifest(server).KeyMaterial!.WrappedKeyGeneration);
        await a.SyncAsync();
        Assert.Equal(2, (await a.Diary.ListAsync()).Count);
    }

    // ---- baseline / missing / checkpoint / counters ----

    [Fact]
    public async Task MissingAttachment_AnnotatedEntryStillSyncs()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("带附件", "<p>x</p>");
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entry.Id, FileName = "gone.bin",
            LocalPath = Path.Combine(a.DirectoryPath, "gone.bin"),
            ContentType = "application/octet-stream", Kind = "file", SizeBytes = 3,
        };
        await a.Attachments.SaveAsync(attachment);
        var result = await a.SyncAsync();
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        var status = await a.Engine.GetStatusAsync();
        Assert.Contains(status.MissingAttachments, m => m.FileName == "gone.bin");
        await b.SyncAsync();
        Assert.Single(await b.Diary.ListAsync());
        var bAttachment = Assert.Single(await b.Attachments.ListByEntryAsync(entry.Id));
        Assert.Equal("gone.bin", bAttachment.FileName);
    }

    [Fact]
    public async Task Checkpoint_BulkPushCommitsManifestPerBatch()
    {
        var server = new FakeWebDavServer();
        var directory = Path.Combine(Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        var a = await CreateDeviceAsync(server, optionsOverride: new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            CheckpointObjectCount = 2,
            DelayAsync = (_, _) => Task.CompletedTask,
        });
        using var _a = a;
        for (var i = 0; i < 5; i++)
        {
            await a.WriteEntryAsync($"篇{i}", $"<p>{i}</p>");
        }

        var result = await a.Engine.InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        // 5 entries + book = 6 objects, checkpoint 2 → ≥3 revisions.
        Assert.True(ReadManifest(server).ManifestRevision >= 3,
            $"revision {ReadManifest(server).ManifestRevision}");
        var status = await a.Engine.GetStatusAsync();
        Assert.True(status.UploadedBytesThisMonth > 0);
    }

    [Fact]
    public async Task CapabilityBits_PersistedForStatusPage()
    {
        var server = new FakeWebDavServer();
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        await a.Engine.SaveProbeResultAsync(new WebDavProbeResult(
            "binding", IfMatchEnforced: true, IfNoneMatchEnforced: false,
            PropFindDepth1Works: true, DeleteWorks: true, StrongETags: false,
            FailureStage: null, CheckedAtUtc: DateTimeOffset.UtcNow));
        var status = await a.Engine.GetStatusAsync();
        Assert.Equal(true, status.Capabilities.IfMatchEnforced);
        Assert.Equal(false, status.Capabilities.IfNoneMatchEnforced);
        Assert.Equal(false, status.Capabilities.StrongETags);
    }

    [Fact]
    public async Task RateWindow_PersistedAcrossRestart()
    {
        var server = new FakeWebDavServer();
        var gate = new WebDavRequestGate(budget: 500, maxConcurrency: 3);
        var a = await CreateDeviceAsync(server, gate: gate);
        using var _a = a;
        await a.WriteEntryAsync("题", "<p>x</p>");
        await a.Engine.InitializeLibraryAsync();
        Assert.True(gate.RequestsInWindow > 0);
        // Spend hook persists asynchronously; wait for it.
        string? raw = null;
        for (var i = 0; i < 50 && string.IsNullOrEmpty(raw); i++)
        {
            await Task.Delay(20);
            raw = await a.Store.GetMetaAsync(SyncMetaKeys.RateLimitWindow);
        }

        Assert.False(string.IsNullOrEmpty(raw));
        var restored = new WebDavRequestGate(budget: 500, maxConcurrency: 3);
        restored.RestoreTimestamps(raw!.Split(',')
            .Select(p => DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(p))));
        Assert.Equal(gate.RequestsInWindow, restored.RequestsInWindow);
    }

    // ---- B1 review small fixes ----

    [Fact]
    public void MaterialHash_ExtensionBagOrderIndependent()
    {
        SyncKeyMaterial Material(params (string Key, string Json)[] extension) => new()
        {
            WrappedKeyGeneration = 2,
            FormatVersion = 1,
            KeyVersion = 1,
            KdfParameters = "argon2id",
            WrappedDiaryKey = "AA==",
            VerificationBlob = "BB==",
            ChangedByDeviceId = "dev-a",
            ChangedAt = "2026-12-14T00:00:00.0000000Z",
            ExtensionData = extension.ToDictionary(
                e => e.Key,
                e => JsonDocument.Parse(e.Json).RootElement.Clone()),
        };

        var first = Material(("zeta", "1"), ("alpha", "\"x\""));
        var second = Material(("alpha", "\"x\""), ("zeta", "1"));
        Assert.Equal(
            SyncMergeCore.MaterialHash(first), SyncMergeCore.MaterialHash(second));
    }

    [Fact]
    public async Task LibraryMarker_ReadBackCatchesRacedInitialization()
    {
        var server = new FakeWebDavServer { IgnoreIfNoneMatch = true };
        var a = await CreateDeviceAsync(server);
        using var _a = a;
        server.AfterPut = path =>
        {
            if (path == SyncLayout.LibraryMarkerPath)
            {
                // Another device overwrote the marker after our
                // create-only PUT was ignored by the server.
                var other = new SyncLibraryMarker
                {
                    LibraryId = Guid.NewGuid().ToString(),
                    KeyFingerprint = a.Session.SyncKeyFingerprint,
                    Mode = SyncMode.Central,
                };
                server.Corrupt(path, SyncManifestCodec.SerializeLibraryMarker(other));
            }
        };
        var result = await a.Engine.InitializeLibraryAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
    }
}
