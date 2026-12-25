using System.Text;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Shiguang.App.Services;
using Shiguang.Core.Accounting;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Reader;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;
using Shiguang.Infrastructure.Reader;

namespace Shiguang.Tests;

[Collection("SyncSerial")]
public sealed class DataPackageTests
{
    private const string Password = "correct horse battery staple";
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a9KkAAAAASUVORK5CYII=");

    [Fact]
    public async Task DefaultPackageMovesIntoItsOwnFolderWithoutMovingAppState()
    {
        using var home = new Fixture();
        await new DataPackageService(home.Package).PrepareStartupAsync();
        var entry = new DiaryEntry { Title = "existing package" };
        await new SqliteDiaryRepository(home.Package).SaveAsync(entry);
        File.WriteAllText(Path.Combine(home.Root.FullName, "language.json"), """{"LanguageType":"en"}""");

        var target = new StorageOptions(StorageOptions.DefaultPackagePath(home.Root.FullName))
        {
            ApplicationDirectory = home.Root.FullName,
        };
        // The earlier app has exited, releasing its SQLite connections.
        using (var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = home.Package.DatabasePath }.ToString()))
        {
            SqliteConnection.ClearPool(connection);
        }

        var packages = new DataPackageService(target);
        await packages.PrepareStartupAsync();
        await packages.PrepareStartupAsync();
        Assert.False(File.Exists(home.Package.DatabasePath));
        Assert.True(File.Exists(Path.Combine(home.Root.FullName, "language.json")));
        Assert.Equal(target.DatabasePath, Assert.Single(Directory.GetFileSystemEntries(target.DatabaseDirectory)));
        using var moved = DataPackageService.Open(target.DatabasePath, SqliteOpenMode.ReadOnly);
        using var command = moved.CreateCommand();
        command.CommandText = "SELECT Title FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", entry.Id.ToString());
        Assert.Equal("existing package", command.ExecuteScalar());
    }

    [Fact]
    public async Task UpgradesOldLibraryAndOpensSnapshotOnCleanInstallation()
    {
        using var home = new Fixture();
        using var clean = new Fixture();
        var diary = new SqliteDiaryRepository(home.Legacy);
        var session = await SetUpAsync(diary);
        var entry = new DiaryEntry { Title = "旧日记", EditorMode = EntryEditorMode.Markdown };
        await diary.SaveAsync(entry);
        var attachments = new SqliteAttachmentRepository(home.Legacy);
        var attachmentStorage = new AttachmentStorageService(home.Legacy, attachments, session);
        var image = await attachmentStorage.SaveImageAsync(entry.Id, new MemoryStream(Png));
        var imageRow = (await attachments.GetByIdAsync(image.AttachmentId))!;
        var ciphertext = await File.ReadAllBytesAsync(imageRow.LocalPath);
        var folder = Path.GetDirectoryName(imageRow.LocalPath)!;
        var legacyAttachment = new DiaryAttachment
        {
            DiaryEntryId = entry.Id, FileName = "旧账单.txt", LocalPath = Path.Combine(folder, "old.txt"),
            ContentType = "text/plain", Kind = AttachmentKind.File,
        };
        await File.WriteAllBytesAsync(legacyAttachment.LocalPath, "账单附件"u8.ToArray());
        await attachments.SaveAsync(legacyAttachment);
        entry.Content = $"![日记图片]({image.RelativePath})\n[旧账单](attachments/{entry.Id:N}/old.txt)";
        await diary.SaveAsync(entry);
        var snapshots = new SqliteEntrySnapshotRepository(home.Legacy) { EncryptionSession = session };
        await snapshots.CreateAsync(entry.Id, default, entry.EditorMode, "历史标题", entry.Content);

        var reader = new SqliteReaderRepository(home.Legacy);
        var library = new ReaderLibraryService(reader, home.Legacy);
        var original = "第一章 开始\n\n这一章来自原件。\n"u8.ToArray();
        var staged = await library.StagePickedFileAsync("小说.txt", original);
        var book = await library.ImportAsync(staged, "小说.txt", new ReaderImportOptions());
        await reader.SaveProgressAsync(new ReaderProgressRecord
        {
            BookId = book.Id, ChapterIndex = 0, CharOffset = 4, UpdatedAt = DateTimeOffset.UtcNow,
        });
        var chapter = await library.ReadChapterTextAsync(book.Id, 0);
        var epub = ReaderCorpus.EpubBooks().Single(item => item.Name == "epub-headings-no-toc");
        var epubPath = Path.Combine(home.Root.FullName, epub.FileName);
        epub.Write(epubPath);
        var epubBytes = await File.ReadAllBytesAsync(epubPath);
        var epubStaged = await library.StagePickedFileAsync(epub.FileName, epubBytes);
        var epubBook = await library.ImportAsync(epubStaged, epub.FileName, new ReaderImportOptions());

        var accounting = new AccountingService(new SqliteAccountingStore(home.Legacy), session);
        var record = await accounting.SaveAsync(AccountingRecordKind.Transaction, null, new AccountingPayloadDto
        {
            LedgerId = AccountingService.DefaultLedgerId, TxType = AccountingTxType.Expense, AmountMinor = 1234,
            OccurredOn = "2026-12-23", CategoryId = AccountingService.SeedCategoryId("food"),
            AccountId = AccountingService.DefaultAccountId,
        });
        var vaultRepo = new SqlitePasswordVaultRepository(home.Legacy);
        var vault = new VaultSession(vaultRepo);
        await vault.CreateVaultAsync(Password);
        var passwordEntry = new PasswordEntryRecord { CipherBlob = vault.EncryptPayload("保险库记录"u8) };
        await vaultRepo.SaveEntryAsync(passwordEntry);
        var preferences = new SqliteSettingsService(home.Legacy);
        await preferences.SetAsync(SettingKeys.EditorFontSize, 23);
        await preferences.SetAsync(SettingKeys.AppLockBiometricEnabled, true);
        await File.WriteAllTextAsync(Path.Combine(home.Root.FullName, "language.json"), """{"LanguageType":"en"}""");

        using (var connection = DataPackageService.Open(home.Legacy.DatabasePath, SqliteOpenMode.ReadWrite))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP TABLE DataPackage;
                ALTER TABLE DiaryAttachments DROP COLUMN Payload;
                ALTER TABLE DiaryAttachments DROP COLUMN RemoteMissing;
                ALTER TABLE ReaderBooks DROP COLUMN SourcePayload;
                ALTER TABLE ReaderChapterIndex DROP COLUMN ChapterText;
                PRAGMA user_version = 20;
                """;
            command.ExecuteNonQuery();
        }

        var service = new DataPackageService(home.Package);
        await Assert.ThrowsAsync<DataPackagePasswordRequiredException>(() => service.PrepareStartupAsync());
        Assert.False(File.Exists(home.Package.DatabasePath));
        await service.PrepareStartupAsync(Password);
        Assert.True(File.Exists(home.Legacy.DatabasePath));
        Assert.True(File.Exists(legacyAttachment.LocalPath));

        using (var connection = DataPackageService.Open(home.Package.DatabasePath, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal(ciphertext, AttachmentFileReader.ReadStoredBytes(connection, imageRow.Id));
            Assert.NotEqual("账单附件"u8.ToArray(), AttachmentFileReader.ReadStoredBytes(connection, legacyAttachment.Id));
        }

        // Active transaction has a new preference value. The copy sees only
        // the prior committed value, and copying does not commit the writer.
        using (var connection = DataPackageService.Open(home.Package.DatabasePath, SqliteOpenMode.ReadWrite))
        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE AppSettings SET Value = '25' WHERE Key = 'EditorFontSize';";
            command.ExecuteNonQuery();
            var snapshot = Path.Combine(home.Root.FullName, "backup.shiguang");
            service.SaveCopy(snapshot);
            transaction.Commit();
            File.Copy(snapshot, clean.Package.DatabasePath);
        }

        await new DataPackageService(clean.Package).PrepareStartupAsync();
        var cleanDiary = new SqliteDiaryRepository(clean.Package);
        var cleanSession = await UnlockAsync(cleanDiary);
        var restored = (await cleanDiary.GetByIdAsync(entry.Id))!;
        Assert.Equal(entry.Content, restored.Content);
        var cleanAttachments = new SqliteAttachmentRepository(clean.Package);
        var cleanStorage = new AttachmentStorageService(clean.Package, cleanAttachments, cleanSession);
        var landedImage = (await cleanAttachments.GetByIdAsync(image.AttachmentId))!;
        Assert.Equal(imageRow.WrappedDek, landedImage.WrappedDek);
        Assert.Equal(imageRow.ContentHash, landedImage.ContentHash);
        Assert.Equal(Png, await cleanStorage.ReadAllBytesAsync(landedImage));
        Assert.Equal("账单附件"u8.ToArray(),
            await cleanStorage.ReadAllBytesAsync((await cleanAttachments.GetByIdAsync(legacyAttachment.Id))!));
        var documents = new EditorDocumentService(clean.Package, cleanSession);
        Assert.Contains("data:image/png;base64,", documents.ToDisplayMarkdown(restored.Content));
        var oldImageUri = new Uri(AttachmentCrypto.LogicalName(imageRow.LocalPath)).AbsoluteUri;
        Assert.Contains("data:image/png;base64,", documents.ToEditableHtml($"<p><img src=\"{oldImageUri}\" /></p>"));
        // Logical attachment name only — never an absolute legacy
        // path (Path.GetPathRoot is "/" on Linux, which every
        // relative "attachments/..." name contains).
        Assert.False(Path.IsPathRooted(landedImage.LocalPath));
        var exported = new ExportCapture();
        var markdownExport = new AttachmentExportFileService(exported, cleanAttachments, cleanStorage);
        Assert.Equal("diary.zip", await markdownExport.SaveTextFileAsync("diary.md", restored.Content));
        using (var archive = new ZipArchive(new MemoryStream(exported.Bytes!)))
        using (var source = archive.GetEntry(image.RelativePath)!.Open())
        using (var buffer = new MemoryStream())
        {
            await source.CopyToAsync(buffer);
            Assert.Equal(Png, buffer.ToArray());
            Assert.NotNull(archive.GetEntry("diary.md"));
        }

        var cleanReader = new SqliteReaderRepository(clean.Package);
        var cleanLibrary = new ReaderLibraryService(cleanReader, clean.Package);
        Assert.Equal(chapter, await cleanLibrary.ReadChapterTextAsync(book.Id, 0));
        Assert.Equal(4, (await cleanReader.GetProgressAsync(book.Id))!.CharOffset);
        await cleanLibrary.ReprocessAsync(book.Id);
        Assert.Equal(chapter, await cleanLibrary.ReadChapterTextAsync(book.Id, 0));
        Assert.Equal(3, (await cleanLibrary.ReprocessAsync(epubBook.Id)).ChapterCount);
        using (var connection = DataPackageService.Open(clean.Package.DatabasePath, SqliteOpenMode.ReadOnly))
        using (var source = connection.CreateCommand())
        {
            source.CommandText = "SELECT SourcePayload FROM ReaderBooks WHERE Id = $book;";
            source.Parameters.AddWithValue("$book", epubBook.Id.ToString());
            Assert.Equal(epubBytes, Assert.IsType<byte[]>(source.ExecuteScalar()));
        }

        Assert.False(Directory.Exists(Path.Combine(clean.Root.FullName, "ReaderBooks", book.Id.ToString("N"))));

        var cleanSnapshots = new SqliteEntrySnapshotRepository(clean.Package) { EncryptionSession = cleanSession };
        Assert.Equal("历史标题", Assert.Single(await cleanSnapshots.ListByEntryAsync(entry.Id)).Title);
        var cleanAccounting = await new AccountingService(new SqliteAccountingStore(clean.Package), cleanSession).LoadAsync();
        Assert.Contains(cleanAccounting.Transactions, item => item.Id == record.Id && item.Payload.AmountMinor == 1234);
        var cleanVaultRepo = new SqlitePasswordVaultRepository(clean.Package);
        var cleanVault = new VaultSession(cleanVaultRepo);
        await cleanVault.InitializeAsync();
        Assert.Equal(VaultUnlockResult.Success, await cleanVault.UnlockAsync(Password));
        Assert.Equal("保险库记录", Encoding.UTF8.GetString(
            cleanVault.DecryptPayload((await cleanVaultRepo.GetEntryAsync(passwordEntry.Id))!.CipherBlob)));
        var cleanSettings = new SqliteSettingsService(clean.Package);
        Assert.Equal(23, await cleanSettings.GetAsync(SettingKeys.EditorFontSize, 0));
        Assert.Equal("en", await cleanSettings.GetAsync(SettingKeys.UiLanguage, "zh"));
        Assert.False(await cleanSettings.GetAsync(SettingKeys.AppLockBiometricEnabled, false));

        restored.Title = "在新机器编辑";
        await cleanDiary.SaveAsync(restored);
        var added = await cleanStorage.SaveFileAsync(entry.Id, new MemoryStream("new"u8.ToArray()), "new.txt", "text/plain");
        var afterRestart = new SqliteDiaryRepository(clean.Package);
        await UnlockAsync(afterRestart);
        Assert.Equal("在新机器编辑", (await afterRestart.GetByIdAsync(entry.Id))!.Title);
        await cleanAttachments.DeleteAsync(added.AttachmentId);
        Assert.Null(await cleanAttachments.GetByIdAsync(added.AttachmentId));
        Assert.False(Directory.Exists(Path.Combine(clean.Root.FullName, "attachments")));
    }

    [Fact]
    public async Task RetryAfterMissingFileAndInterruptedUpgradeKeepsLegacy()
    {
        using var home = new Fixture();
        var diary = new SqliteDiaryRepository(home.Legacy);
        var session = await SetUpAsync(diary);
        var entry = new DiaryEntry { Title = "legacy" };
        await diary.SaveAsync(entry);
        var repo = new SqliteAttachmentRepository(home.Legacy);
        var saved = await new AttachmentStorageService(home.Legacy, repo, session)
            .SaveFileAsync(entry.Id, new MemoryStream("hello"u8.ToArray()), "old.bin", "application/octet-stream");
        var row = (await repo.GetByIdAsync(saved.AttachmentId))!;
        var bytes = await File.ReadAllBytesAsync(row.LocalPath);
        File.Delete(row.LocalPath);
        File.WriteAllText(home.Package.DatabasePath + ".upgrading", "interrupted");

        var service = new DataPackageService(home.Package);
        await Assert.ThrowsAsync<FileNotFoundException>(() => service.PrepareStartupAsync());
        Assert.False(File.Exists(home.Package.DatabasePath));
        Assert.False(File.Exists(home.Package.DatabasePath + ".upgrading"));
        Assert.Equal("legacy", (await diary.GetByIdAsync(entry.Id))!.Title);
        await File.WriteAllBytesAsync(row.LocalPath, bytes);
        Directory.CreateDirectory(home.Package.DatabasePath);
        await Assert.ThrowsAnyAsync<IOException>(() => service.PrepareStartupAsync());
        Assert.True(File.Exists(home.Legacy.DatabasePath));
        Assert.False(File.Exists(home.Package.DatabasePath));
        Directory.Delete(home.Package.DatabasePath);
        await service.PrepareStartupAsync();
        service.ValidateFile(home.Package.DatabasePath);
    }

    [Fact]
    public async Task UpgradedDeviceKeepsWebDavObjectsAndSyncsWithFreshPackage()
    {
        using var home = new Fixture();
        using var other = new Fixture();
        var server = new FakeWebDavServer();
        var diary = new SqliteDiaryRepository(home.Legacy);
        var session = await SetUpAsync(diary);
        var legacyStore = new SqliteSyncStore(home.Legacy) { EncryptionSession = session };
        var legacyEngine = Engine(home.Legacy, legacyStore, session, server);
        // V4: creating an empty library pushes/pulls nothing yet,
        // so the outcome is NoChange (old engine said Completed);
        // both are success, the entry sync below is the real check.
        Assert.Contains(
            (await legacyEngine.InitializeLibraryAsync(null)).Outcome,
            new[] { SyncOutcome.Completed, SyncOutcome.NoChange });
        var entry = new DiaryEntry { Title = "同步记录" };
        await diary.SaveAsync(entry);
        var repo = new SqliteAttachmentRepository(home.Legacy);
        await new AttachmentStorageService(home.Legacy, repo, session)
            .SaveFileAsync(entry.Id, new MemoryStream("old"u8.ToArray()), "old.txt", "text/plain");
        Assert.Equal(SyncOutcome.Completed, (await legacyEngine.SyncMultiRoundAsync(SyncTrigger.Manual)).Outcome);
        var oldDevice = await legacyStore.GetMetaAsync(SyncMetaKeys.DeviceId);
        var uploaded = server.RequestLog.Count(line => line.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"));

        await new DataPackageService(home.Package).PrepareStartupAsync();
        var upgradedDiary = new SqliteDiaryRepository(home.Package);
        var upgradedSession = await UnlockAsync(upgradedDiary);
        var upgradedStore = new SqliteSyncStore(home.Package) { EncryptionSession = upgradedSession };
        var upgradedEngine = Engine(home.Package, upgradedStore, upgradedSession, server);
        Assert.Equal(oldDevice, await upgradedStore.EnsureDeviceIdAsync(Path.Combine(home.Root.FullName, "no-backup")));
        Assert.Equal(SyncOutcome.NoChange, (await upgradedEngine.SyncMultiRoundAsync(SyncTrigger.Manual)).Outcome);
        Assert.Equal(uploaded, server.RequestLog.Count(line => line.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/")));

        // Ship only the package and run the normal WebDAV adoption on
        // another installation.
        File.Copy(home.Package.DatabasePath, other.Package.DatabasePath);
        await new DataPackageService(other.Package).PrepareStartupAsync();
        var peerDiary = new SqliteDiaryRepository(other.Package);
        var peerSession = await UnlockAsync(peerDiary);
        var peerStore = new SqliteSyncStore(other.Package) { EncryptionSession = peerSession };
        Assert.Null(await peerStore.GetMetaAsync(SyncMetaKeys.DeviceId));
        var peerEngine = Engine(other.Package, peerStore, peerSession, server);
        // Same-key merge of an already-synced package copy moves
        // nothing: NoChange is the honest V4 outcome (the old
        // engine reported Completed); attachment checks below
        // and the new-attachment round are the real assertions.
        Assert.Contains(
            (await peerEngine.MergeSameKeyAsync(null)).Outcome,
            new[] { SyncOutcome.Completed, SyncOutcome.NoChange });
        await peerEngine.SyncMultiRoundAsync(SyncTrigger.Manual);
        Assert.NotEqual(oldDevice, await peerStore.GetMetaAsync(SyncMetaKeys.DeviceId));
        var peerRepo = new SqliteAttachmentRepository(other.Package);
        var peerStorage = new AttachmentStorageService(other.Package, peerRepo, peerSession);
        Assert.Equal("old"u8.ToArray(), await peerStorage.ReadAllBytesAsync(Assert.Single(await peerRepo.ListByEntryAsync(entry.Id))));

        var added = await peerStorage.SaveFileAsync(entry.Id, new MemoryStream("new"u8.ToArray()), "new.txt", "text/plain");
        Assert.Equal(SyncOutcome.Completed, (await peerEngine.SyncMultiRoundAsync(SyncTrigger.Manual)).Outcome);
        Assert.Equal(SyncOutcome.Completed, (await upgradedEngine.SyncMultiRoundAsync(SyncTrigger.Manual)).Outcome);
        var upgradedRepo = new SqliteAttachmentRepository(home.Package);
        var upgradedStorage = new AttachmentStorageService(home.Package, upgradedRepo, upgradedSession);
        Assert.Equal("new"u8.ToArray(), await upgradedStorage.ReadAllBytesAsync((await upgradedRepo.GetByIdAsync(added.AttachmentId))!));
    }

    private static V4DiarySyncService Engine(StorageOptions options, SqliteSyncStore store, DiaryEncryptionSession session, FakeWebDavServer server) =>
        new(server, store, new SqliteSyncV4Store(options), session,
            new WebDavRequestGate(), Path.Combine(options.DataDirectory, "no-backup"));

    private static async Task<DiaryEncryptionSession> SetUpAsync(SqliteDiaryRepository diary)
    {
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        await session.SetupAsync(Password, new VaultKdfParameters(8192, 1, 1, new byte[VaultKdfParameters.SaltSizeBytes]));
        return session;
    }

    private static async Task<DiaryEncryptionSession> UnlockAsync(SqliteDiaryRepository diary)
    {
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        await session.InitializeAsync();
        Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        return session;
    }

    private sealed class ExportCapture : IExportFileService
    {
        public byte[]? Bytes { get; private set; }

        public Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(fileName);

        public Task<string?> SaveBinaryFileAsync(string fileName, byte[] bytes, string mimeType,
            CancellationToken cancellationToken = default)
        {
            Bytes = bytes;
            return Task.FromResult<string?>(fileName);
        }
    }

    // ---- 2026-12-23 black-screen startup fix (synthetic data only) ----

    [Fact]
    public void InstallationLockConflictRetriesThenSurfacesAsIOException()
    {
        using var home = new Fixture();
        using var held = DataPackageService.LockInstallation(home.Root.FullName);
        // A still-exiting previous process holding the lock must not
        // hang or blank startup: bounded retries, then a visible
        // IOException for the recovery surface.
        Assert.ThrowsAny<IOException>(() =>
            DataPackageService.LockInstallationWithRetry(
                home.Root.FullName, maxAttempts: 2, delayMilliseconds: 10));
    }

    [Fact]
    public async Task OlderPackageMigratesInPlaceOnStartup()
    {
        using var home = new Fixture();
        var service = new DataPackageService(home.Package);
        await service.PrepareStartupAsync();

        // Simulate a package written before the v21 single-file
        // schema: older user_version and no DataPackage row. The
        // old startup path refused it outright (Validate demanded
        // exact CurrentVersion), leaving no in-app way back.
        using (var connection = DataPackageService.Open(home.Package.DatabasePath, SqliteOpenMode.ReadWrite))
        using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"DELETE FROM DataPackage; PRAGMA user_version = {DatabaseMigrator.CurrentVersion - 1};";
            command.ExecuteNonQuery();
        }

        await service.PrepareStartupAsync();
        using var check = DataPackageService.Open(home.Package.DatabasePath, SqliteOpenMode.ReadOnly);
        using var query = check.CreateCommand();
        query.CommandText = "PRAGMA user_version;";
        Assert.Equal((long)DatabaseMigrator.CurrentVersion, query.ExecuteScalar());
        query.CommandText = "SELECT COUNT(*) FROM DataPackage WHERE Id = 1;";
        Assert.Equal(1L, query.ExecuteScalar());
    }

    [Fact]
    public async Task StartupUsesLightValidationButOpeningAFileValidatesFully()
    {
        using var home = new Fixture();
        var service = new DataPackageService(home.Package);
        await service.PrepareStartupAsync();

        // An attachment row whose payload is missing: full
        // validation (integrity_check + payload scans) rejects it,
        // but startup must not re-run that scan on every launch —
        // on a real package it was slow enough to look like a dead
        // black screen. Explicitly opening a file still validates.
        using (var connection = DataPackageService.Open(home.Package.DatabasePath, SqliteOpenMode.ReadWrite))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                INSERT INTO DiaryAttachments
                    (Id, DiaryEntryId, FileName, LocalPath, ContentType, CreatedAt,
                     Payload, RemoteMissing, EncryptionVersion)
                VALUES ($id, $entry, 'x.png',
                        'attachments/' || replace(lower($entry), '-', '') || '/x.png.sgatt',
                        'image/png', '2026-12-23T00:00:00Z', NULL, 0, 1);
                """;
            command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("$entry", Guid.NewGuid().ToString());
            command.ExecuteNonQuery();
        }

        await service.PrepareStartupAsync();
        Assert.Throws<InvalidDataException>(
            () => service.ValidateFile(home.Package.DatabasePath));
    }

    private sealed class Fixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("shiguang-package-");
        public StorageOptions Package => new(Path.Combine(Root.FullName, "shiguang.shiguang"));
        public StorageOptions Legacy => new(Path.Combine(Root.FullName, "shiguang.db"));

        public void Dispose()
        {
            foreach (var options in new[] { Package, Legacy, new StorageOptions(Package.DatabasePath + ".upgrading") })
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString());
                SqliteConnection.ClearPool(connection);
            }

            Root.Delete(recursive: true);
        }
    }
}
