using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Text;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Phase 2 package C coverage: generic attachments (shared table split
/// by kind, migration v12, 25 MB cap, file-name sanitization,
/// attachment cards in the body and their pipeline degradation) and
/// the photo channel feeding the existing image pipeline. Repository
/// and storage scenarios run against real SQLite databases and real
/// files; the view-level scenario instantiates the real mobile shell.
/// </summary>
public sealed class AttachmentFeatureTests
{
    private const string CardHtml =
        "<p>正文</p><p><a class=\"shiguang-attachment\" data-shiguang-attachment=\"3f2504e0-4f89-41d3-9a0c-0305e82c3301\" href=\"attachments/11111111-2222-3333-4444-555555555555/report_ab12cd.pdf\">季度报告.pdf（1.2 MB）</a></p>";

    // ---- Migration v12 ----

    [Fact]
    public async Task FreshDatabase_AttachmentTable_HasKindAndSizeBytes()
    {
        var databasePath = NewDatabasePath();
        var repository = new SqliteDiaryRepository(new StorageOptions(databasePath));
        await repository.SaveAsync(new DiaryEntry { Title = "t", Content = "x" });

        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)
        var columns = await GetColumnNamesAsync(databasePath, "DiaryAttachments");
        Assert.Contains("Kind", columns);
        Assert.Contains("SizeBytes", columns);
    }

    [Fact]
    public async Task V11Database_MigratesToV12_BackingKindAndSizeFromDisk()
    {
        var root = NewTempDirectory();
        var databasePath = Path.Combine(root, "shiguang.db");
        var imagePath = Path.Combine(root, "attachments", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
        await File.WriteAllBytesAsync(imagePath, new byte[1234]);
        var audioPath = Path.Combine(root, "attachments", "voice.m4a");
        await File.WriteAllBytesAsync(audioPath, new byte[77]);

        // Build a current database through the diary repository, then
        // revert the attachments table to its v11 shape and stamp the
        // version back (the same trick the v6 migration tests use):
        // the next repository call must run the v12 step (and the v13
        // encryption step after it — the version stamp lands on 13).
        var options = new StorageOptions(databasePath);
        var diaryRepository = new SqliteDiaryRepository(options);
        await diaryRepository.SaveAsync(new DiaryEntry { Title = "seed", Content = "x" });
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                ALTER TABLE DiaryAttachments DROP COLUMN Kind;
                ALTER TABLE DiaryAttachments DROP COLUMN SizeBytes;
                PRAGMA user_version = 11;
                INSERT INTO DiaryAttachments (Id, DiaryEntryId, FileName, LocalPath, ContentType, CreatedAt)
                VALUES ('a1', 'e1', 'photo.png', $img, 'image/png', '2026-01-01T00:00:00.0000000+00:00'),
                       ('a2', 'e1', 'voice.m4a', $aud, 'audio/mp4', '2026-01-01T00:00:00.0000000+00:00'),
                       ('a3', 'e1', 'gone.pdf', 'attachments/nope.pdf', 'application/pdf', '2026-01-01T00:00:00.0000000+00:00');
                """;
            command.Parameters.AddWithValue("$img", imagePath);
            command.Parameters.AddWithValue("$aud", audioPath);
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(11L, await GetUserVersionAsync(databasePath));

        // A fresh diary-repository instance runs the migrator on
        // open (the seeding instance already latched its schema-ready
        // flag at version 12 and would not look again).
        await new SqliteDiaryRepository(options).ListAsync();
        var repository = new SqliteAttachmentRepository(options);
        var attachments = await repository.ListByEntryAsync(Guid.Empty);
        Assert.Equal(20L, await GetUserVersionAsync(databasePath)); // v20 = attachment sync object id (stage 2)

        await using var verify = new SqliteConnection($"Data Source={databasePath}");
        await verify.OpenAsync();
        var rows = new Dictionary<string, (string Kind, long? Size)>();
        await using (var command = verify.CreateCommand())
        {
            command.CommandText = "SELECT Id, Kind, SizeBytes FROM DiaryAttachments;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                rows[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2));
            }
        }

        Assert.Equal((AttachmentKind.Image, (long?)1234), rows["a1"]);
        Assert.Equal((AttachmentKind.Audio, (long?)77), rows["a2"]);
        // Missing file: kind still derives from the content type, the
        // size stays unknown instead of failing the migration.
        Assert.Equal((AttachmentKind.File, (long?)null), rows["a3"]);
        Assert.Empty(attachments); // Guid.Empty owns nothing; sanity that the call itself worked.
    }

    // ---- File-name sanitization ----

    [Theory]
    [InlineData("../etc/passwd", "passwd")]
    [InlineData("..\\..\\win.ini", "win.ini")]
    [InlineData("/abs/path/file.txt", "file.txt")]
    [InlineData("C:\\Users\\x\\a.docx", "a.docx")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    [InlineData("a/b\\c.txt", "c.txt")]
    [InlineData("my file?.pdf", "my file_.pdf")]
    [InlineData("report<2026>.pdf", "report_2026_.pdf")]
    [InlineData("  padded.txt  ", "padded.txt")]
    [InlineData("normal-name_1.PDF", "normal-name_1.PDF")]
    public void Sanitize_StripsTraversalAndIllegalCharacters(string raw, string expected)
    {
        Assert.Equal(expected, AttachmentFileName.Sanitize(raw));
    }

    [Fact]
    public void Sanitize_TruncatesLongNames_KeepingTheExtension()
    {
        var raw = new string('a', 200) + ".pdf";
        var sanitized = AttachmentFileName.Sanitize(raw);
        Assert.Equal(120, sanitized.Length);
        Assert.EndsWith(".pdf", sanitized);
    }

    // ---- Storage: cap, naming, kind ----

    [Fact]
    public async Task SaveFileAsync_OverTheCap_ThrowsAndLeavesNoFile()
    {
        var (storage, _, root) = await NewStorageAsync();
        var bytes = new byte[AttachmentLimits.MaxFileSizeBytes + 1];

        await Assert.ThrowsAsync<AttachmentTooLargeException>(
            () => storage.SaveFileAsync(Guid.NewGuid(), new MemoryStream(bytes), "big.zip", "application/zip"));

        Assert.False(Directory.Exists(Path.Combine(root, "attachments")));
    }

    [Fact]
    public async Task SaveFileAsync_ExactlyAtTheCap_Succeeds()
    {
        var (storage, attachments, _) = await NewStorageAsync();
        var entryId = Guid.NewGuid();
        var bytes = new byte[AttachmentLimits.MaxFileSizeBytes];

        var result = await storage.SaveFileAsync(entryId, new MemoryStream(bytes), "full.bin", "application/octet-stream");

        var saved = Assert.Single(await attachments.ListByEntryAsync(entryId));
        Assert.Equal(AttachmentLimits.MaxFileSizeBytes, saved.SizeBytes);
        Assert.True(File.Exists(saved.LocalPath));
        Assert.Equal(result.AttachmentId, saved.Id);
    }

    [Fact]
    public async Task SaveFileAsync_KeepsDisplayName_SeparatesStoredName_RecordsKindAndSize()
    {
        var (storage, attachments, _) = await NewStorageAsync();
        var entryId = Guid.NewGuid();
        var bytes = "hello"u8.ToArray();

        var result = await storage.SaveFileAsync(entryId, new MemoryStream(bytes), "../evil/季度 报告?.pdf", "application/pdf");

        var saved = Assert.Single(await attachments.ListByEntryAsync(entryId));
        Assert.Equal("季度 报告_.pdf", saved.FileName);       // display name: sanitized original
        Assert.Equal("季度 报告_.pdf", result.FileName);
        Assert.NotEqual(saved.FileName, Path.GetFileName(saved.LocalPath)); // stored name carries the GUID suffix
        // Stage 1: on disk it is SGATT ciphertext; the logical
        // reference in RelativePath keeps the .pdf name.
        Assert.EndsWith(".pdf.sgatt", saved.LocalPath);
        Assert.EndsWith(".pdf", result.RelativePath);
        Assert.DoesNotContain("..", saved.LocalPath);
        Assert.Equal(AttachmentKind.File, saved.Kind);
        Assert.Equal(bytes.Length, saved.SizeBytes);
        Assert.NotEqual(bytes, await File.ReadAllBytesAsync(saved.LocalPath));
        Assert.Equal(bytes, await storage.ReadAllBytesAsync(saved));
        Assert.StartsWith($"attachments/{entryId:N}/", result.RelativePath.Replace('\\', '/'));
    }

    [Fact]
    public async Task SaveFileAsync_AudioContentType_RecordsAudioKind()
    {
        var (storage, attachments, _) = await NewStorageAsync();
        var entryId = Guid.NewGuid();

        await storage.SaveFileAsync(entryId, new MemoryStream(new byte[10]), "voice.m4a", "audio/mp4");

        var saved = Assert.Single(await attachments.ListByEntryAsync(entryId));
        Assert.Equal(AttachmentKind.Audio, saved.Kind);
    }

    [Fact]
    public async Task SaveImageAsync_RecordsImageKindAndSize()
    {
        var (storage, attachments, _) = await NewStorageAsync();
        var entryId = Guid.NewGuid();
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");

        await storage.SaveImageAsync(entryId, new MemoryStream(png));

        var saved = Assert.Single(await attachments.ListByEntryAsync(entryId));
        Assert.Equal(AttachmentKind.Image, saved.Kind);
        Assert.Equal(png.Length, saved.SizeBytes);
    }

    // ---- Body pipelines: the card degrades like an image ----

    [Fact]
    public void Card_RoundTripsThroughTheEditorDocumentService()
    {
        var service = new EditorDocumentService(new StorageOptions(NewDatabasePath()));

        var editable = service.ToEditableHtml(CardHtml);
        Assert.Contains("data-shiguang-attachment=\"3f2504e0-4f89-41d3-9a0c-0305e82c3301\"", editable);
        Assert.Contains("季度报告.pdf（1.2 MB）", editable);

        var restored = service.NormalizeStoredHtml(editable);
        Assert.Equal(CardHtml, restored);
    }

    [Fact]
    public void DisplayMarkdown_ResolvesStoredImageAndRoundTrips()
    {
        var databasePath = NewDatabasePath();
        var dataDirectory = Path.GetDirectoryName(databasePath)!;
        var entryFolder = Path.Combine(dataDirectory, "attachments", "abc123");
        Directory.CreateDirectory(entryFolder);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(entryFolder, "photo_deadbeef.png"), png);

        var service = new EditorDocumentService(new StorageOptions(databasePath));
        var stored = "正文\n\n![image](attachments/abc123/photo_deadbeef.png)";
        var display = service.ToDisplayMarkdown(stored);
        Assert.Contains("![image](data:image/png;base64,", display);
        Assert.Equal(stored, service.FromDisplayMarkdown(display));
    }

    [Fact]
    public void DisplayMarkdown_RenamedSyncedFileStillResolves()
    {
        // Entries synced before the landing-name alignment hold the
        // file under a different random stored name than the body
        // references; a single same-shape candidate still resolves.
        var databasePath = NewDatabasePath();
        var dataDirectory = Path.GetDirectoryName(databasePath)!;
        var entryFolder = Path.Combine(dataDirectory, "attachments", "abc123");
        Directory.CreateDirectory(entryFolder);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(entryFolder, "photo_cafef00d.png"), png);

        var service = new EditorDocumentService(new StorageOptions(databasePath));
        var display = service.ToDisplayMarkdown("![image](attachments/abc123/photo_deadbeef.png)");
        Assert.Contains("data:image/png;base64,", display);
    }

    [Fact]
    public void DisplayMarkdown_LandedShapeResolvesDespiteSameSecondSibling()
    {
        // The real pre-alignment shape for a pasted/picked image:
        // body references 20261219_164303_<src-guid>.png, the blob
        // landed as that stem plus a fresh guid. A second image
        // saved in the same second must not make it ambiguous.
        var databasePath = NewDatabasePath();
        var dataDirectory = Path.GetDirectoryName(databasePath)!;
        var entryFolder = Path.Combine(dataDirectory, "attachments", "abc123");
        Directory.CreateDirectory(entryFolder);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        File.WriteAllBytes(
            Path.Combine(entryFolder, "20261219_164303_aaaa1111_bbbb2222.png"), png);
        File.WriteAllBytes(
            Path.Combine(entryFolder, "20261219_164303_cccc3333_dddd4444.png"), png);

        var lines = new List<string>();
        var service = new EditorDocumentService(new StorageOptions(databasePath))
        {
            DiagnosticSink = lines.Add
        };
        var display = service.ToDisplayMarkdown(
            "![image](attachments/abc123/20261219_164303_aaaa1111.png)");
        Assert.Contains("data:image/png;base64,", display);
        Assert.Contains(lines, line => line.Contains("stemCandidates=1"));
    }

    [Fact]
    public void DisplayMarkdown_HtmlImageAndTitledReferenceResolve()
    {
        var databasePath = NewDatabasePath();
        var dataDirectory = Path.GetDirectoryName(databasePath)!;
        var entryFolder = Path.Combine(dataDirectory, "attachments", "abc123");
        Directory.CreateDirectory(entryFolder);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        File.WriteAllBytes(Path.Combine(entryFolder, "photo_deadbeef.png"), png);

        var service = new EditorDocumentService(new StorageOptions(databasePath));
        Assert.Contains(
            "data:image/png;base64,",
            service.ToDisplayMarkdown(
                "<p><img src=\"attachments/abc123/photo_deadbeef.png\" alt=\"image\" /></p>"));
        Assert.Contains(
            "data:image/png;base64,",
            service.ToDisplayMarkdown(
                "![image](attachments/abc123/photo_deadbeef.png \"标题\")"));
    }

    [Fact]
    public void Pipelines_DoNotCountTheCardAsBodyText()
    {
        // ToPlainText does not trim (existing contract); what matters
        // is that nothing of the card — name or size — survives.
        var plain = TextStatistics.ToPlainText(CardHtml);
        Assert.Equal("正文", plain.Trim());
        Assert.DoesNotContain("季度报告", plain);
        Assert.Equal(2, TextStatistics.CountWords(CardHtml));

        var service = new EditorDocumentService(new StorageOptions(NewDatabasePath()));
        Assert.Equal(2, service.GetStatus(CardHtml, false).WordCount);
    }

    [Fact]
    public void MarkdownExport_DegradesTheCardToALabelledLink()
    {
        var entry = new DiaryEntry { Title = "t", DiaryDate = new DateOnly(2026, 4, 13), Content = CardHtml };

        var markdown = EntryMarkdownExporter.Build(entry, []);

        Assert.Contains("[附件: 季度报告.pdf](attachments/11111111-2222-3333-4444-555555555555/report_ab12cd.pdf)", markdown);
        Assert.DoesNotContain("shiguang-attachment", markdown);
        Assert.DoesNotContain("1.2 MB", markdown);
    }

    // ---- Recycle bin: permanent delete clears files, soft delete keeps them ----

    [Fact]
    public async Task PermanentDelete_RemovesAttachmentFiles_SoftDeleteKeepsThem()
    {
        var databasePath = NewDatabasePath();
        var options = new StorageOptions(databasePath);
        var repository = new SqliteDiaryRepository(options);
        var session = new DiaryEncryptionSession(repository);
        repository.EncryptionSession = session;
        await session.SetupAsync("attachment-test-password", FastParameters());
        var storage = new AttachmentStorageService(
            options, new SqliteAttachmentRepository(options), session);
        var entry = new DiaryEntry { Title = "t", Content = "x", DiaryDate = new DateOnly(2026, 6, 1) };
        await repository.SaveAsync(entry);

        var saved = await storage.SaveFileAsync(entry.Id, new MemoryStream(new byte[42]), "keep.pdf", "application/pdf");
        var attachments = new SqliteAttachmentRepository(options);
        var record = Assert.Single(await attachments.ListByEntryAsync(entry.Id));
        Assert.Equal(saved.AttachmentId, record.Id);
        Assert.True(File.Exists(record.LocalPath));

        // Soft delete: the file must survive — a restore needs it.
        await repository.DeleteAsync(entry.Id);
        Assert.True(File.Exists(record.LocalPath));

        // Permanent delete: row and file both go.
        await repository.DeletePermanentlyAsync(entry.Id);
        Assert.False(File.Exists(record.LocalPath));
        Assert.Empty(await attachments.ListByEntryAsync(entry.Id));
    }

    // ---- Editor view-model: insert + open ----

    [Fact]
    public async Task Editor_InsertAttachment_RaisesCardEvent_AndOpenUsesTheFileOpenSeam()
    {
        var storage = new FakeAttachmentStorageService();
        var attachmentRepository = new FakeAttachmentRepository();
        var opener = new RecordingFileOpenService();
        var editor = new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            storage,
            new FakeSettingsService(),
            new FakeCategoryRepository(),
            attachmentRepository: attachmentRepository,
            fileOpenService: opener);
        var entry = new DiaryEntry { Title = "t", Content = "x" };
        editor.LoadEntry(entry);

        EditorAttachmentInsertResult? raised = null;
        editor.AttachmentInsertRequested += (_, result) => raised = result;
        var result = await editor.InsertAttachmentFromFileAsync(new byte[64], "notes.txt");

        Assert.NotNull(result);
        Assert.Equal(result, raised);
        Assert.Equal("notes.txt", result.DisplayName);
        Assert.Equal(64, result.SizeBytes);
        Assert.Equal("text/plain", storage.SavedFiles.Single().ContentType);

        attachmentRepository.ById[result.AttachmentId] = new DiaryAttachment
        {
            Id = result.AttachmentId,
            DiaryEntryId = entry.Id,
            FileName = "notes.txt",
            LocalPath = "/data/notes.txt",
            ContentType = "text/plain",
        };
        Assert.True(await editor.OpenAttachmentAsync(result.AttachmentId));
        Assert.Equal("/data/notes.txt", opener.OpenedPath);
        Assert.False(await editor.OpenAttachmentAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Editor_InsertAttachment_OverTheCap_ThrowsBeforeStoring()
    {
        var storage = new FakeAttachmentStorageService();
        var editor = new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            storage,
            new FakeSettingsService(),
            new FakeCategoryRepository());
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "x" });

        await Assert.ThrowsAsync<AttachmentTooLargeException>(
            () => editor.InsertAttachmentFromFileAsync(new byte[AttachmentLimits.MaxFileSizeBytes + 1], "big.zip"));
        Assert.Empty(storage.SavedFiles);
    }

    // ---- Mobile session: attachment + photo commands ----

    [Fact]
    public async Task Session_InsertAttachment_PicksAnyFile_AndReportsInserted()
    {
        var storage = new FakeAttachmentStorageService();
        var editor = CreateEditor(storage);
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "x" });
        var picker = new FakeFilePickerService { PickedContent = new PickedFileContent("data.csv", new byte[128]) };
        var session = CreateSession(editor, picker);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        await session.InsertAttachmentCommand.ExecuteAsync(null);

        Assert.Equal("data.csv", storage.SavedFiles.Single().FileName);
        Assert.Equal("*.*", picker.LastContentRequest!.FileTypes.Single());
        Assert.Equal("已插入附件", status);
    }

    [Fact]
    public async Task Session_InsertAttachment_OverTheCap_ReportsTheLimit()
    {
        var storage = new FakeAttachmentStorageService();
        var editor = CreateEditor(storage);
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "x" });
        var picker = new FakeFilePickerService
        {
            PickedContent = new PickedFileContent("big.zip", new byte[AttachmentLimits.MaxFileSizeBytes + 1]),
        };
        var session = CreateSession(editor, picker);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        await session.InsertAttachmentCommand.ExecuteAsync(null);

        Assert.Empty(storage.SavedFiles);
        Assert.Equal("文件超过 25 MB 上限，未插入", status);
    }

    [Fact]
    public async Task Session_PhotoCapture_FeedsTheImagePipeline()
    {
        var storage = new FakeAttachmentStorageService();
        var editor = CreateEditor(storage);
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "x" });
        var camera = new FakeCameraCaptureService { NextPhoto = new CapturedPhoto(new byte[999], "capture_1.jpg") };
        var session = CreateSession(editor, new FakeFilePickerService(), camera);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        Assert.True(session.CanCapturePhoto);
        await session.InsertPhotoCommand.ExecuteAsync(null);

        Assert.Equal(999, storage.SavedImages.Single());
        Assert.Equal("已插入图片", status);
    }

    [Fact]
    public async Task Session_PhotoCapture_CancelledStaysSilent()
    {
        var storage = new FakeAttachmentStorageService();
        var editor = CreateEditor(storage);
        editor.LoadEntry(new DiaryEntry { Title = "t", Content = "x" });
        var camera = new FakeCameraCaptureService { NextPhoto = null };
        var session = CreateSession(editor, new FakeFilePickerService(), camera);
        string? status = null;
        session.StatusMessageRequested += message => status = message;

        await session.InsertPhotoCommand.ExecuteAsync(null);

        Assert.Empty(storage.SavedImages);
        Assert.Null(status);
    }

    [Fact]
    public void Session_WithoutCameraService_HidesThePhotoEntry()
    {
        var session = CreateSession(CreateEditor(new FakeAttachmentStorageService()), new FakeFilePickerService());
        Assert.False(session.CanCapturePhoto);
    }

    // ---- View level: the insert bar really carries both entries ----

    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void InsertBar_CarriesAttachmentAndPhotoEntries_BoundToSessionCommands()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 400, Height = 800 };
            window.Show();
            PumpDispatcher(200);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(DateOnly.FromDateTime(DateTime.Today));
            PumpDispatcher(800);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);

            var buttons = view.GetVisualDescendants().OfType<Button>().ToList();
            var attachment = buttons.FirstOrDefault(
                button => ReferenceEquals(button.Command, fixture.Shell.Editor.InsertAttachmentCommand));
            Assert.NotNull(attachment);
            Assert.True(attachment.IsVisible);

            // The fixture wires no camera service (the desktop-like
            // default), so the photo entry exists in the bar but is
            // hidden — the same contract the device build relies on
            // when a camera app is present it becomes visible.
            var photo = buttons.FirstOrDefault(
                button => ReferenceEquals(button.Command, fixture.Shell.Editor.InsertPhotoCommand));
            Assert.NotNull(photo);
            Assert.False(photo.IsVisible);

            window.Close();
        });
    }

    // ---- Helpers ----

    private static DiaryEditorViewModel CreateEditor(FakeAttachmentStorageService storage)
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            storage,
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }

    private static MobileEditorSessionViewModel CreateSession(
        DiaryEditorViewModel editor,
        FakeFilePickerService picker,
        FakeCameraCaptureService? camera = null)
    {
        var repository = new FakeDiaryRepository();
        return new MobileEditorSessionViewModel(
            editor,
            new DiaryListViewModel(repository),
            repository,
            picker,
            new MobileCardActionsViewModel(repository, new FakeTagRepository(), new RecordingShareService(), new RecordingClipboardService()),
            cameraCaptureService: camera);
    }

    private static async Task<(AttachmentStorageService Storage, SqliteAttachmentRepository Attachments, string Root)> NewStorageAsync()
    {
        var root = NewTempDirectory();
        var options = new StorageOptions(Path.Combine(root, "shiguang.db"));
        // The attachment repository does not migrate on its own (the
        // diary repository owns startup migration in production), so
        // trigger it through the diary repository, as app code does.
        await new SqliteDiaryRepository(options).ListAsync();

        var diaryRepository = new SqliteDiaryRepository(options);
        var session = new DiaryEncryptionSession(diaryRepository);
        diaryRepository.EncryptionSession = session;
        await session.SetupAsync("attachment-test-password", FastParameters());
        var attachments = new SqliteAttachmentRepository(options);
        return (new AttachmentStorageService(options, attachments, session), attachments, root);
    }

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192,
        Iterations: 1,
        DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "shiguang-att-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static string NewDatabasePath() => Path.Combine(NewTempDirectory(), "shiguang.db");

    private static async Task<long> GetUserVersionAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<HashSet<string>> GetColumnNamesAsync(string databasePath, string tableName)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({tableName});";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void PumpDispatcher(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    private sealed class RecordingFileOpenService : IFileOpenService
    {
        public string? OpenedPath { get; private set; }

        public Task<bool> OpenFileAsync(string localPath, string? contentType = null, CancellationToken cancellationToken = default)
        {
            OpenedPath = localPath;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeCameraCaptureService : ICameraCaptureService
    {
        public CapturedPhoto? NextPhoto { get; set; }

        public bool CanCapture => true;

        public Task<CapturedPhoto?> CapturePhotoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(NextPhoto);
    }
}
