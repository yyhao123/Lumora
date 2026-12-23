using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiguang.App.Services;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Attachment encryption stage 2: sync carries SGATT ciphertext
/// under random object ids with encrypted metadata (the drive
/// sees neither content, file name nor plaintext hash), the
/// receiver lands ciphertext directly, legacy plaintext objects
/// are deleted after the encrypted replacement commits, and
/// tampering / metadata loss stops sync explicitly. External
/// open serves decrypted bytes from memory on Android; desktop
/// honestly returns false (no plaintext temp file).
/// </summary>
[Collection("SyncEngineB2")]
public sealed class AttachmentEncryptionStage2Tests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed record Device(
        string DirectoryPath,
        StorageOptions Storage,
        SqliteDiaryRepository Diary,
        DiaryEncryptionSession Session,
        SqliteAttachmentRepository Attachments,
        SqliteSyncStore Store,
        SyncEngine Engine) : IDisposable
    {
        public async Task<DiaryEntry> WriteEntryAsync(string title)
        {
            var entry = new DiaryEntry
            {
                Title = title,
                Content = "<p>正文</p>",
                DiaryDate = new DateOnly(2026, 12, 23),
            };
            await Diary.SaveAsync(entry);
            return entry;
        }

        public Task<SyncResult> SyncAsync() => Engine.SyncAsync(SyncTrigger.Manual);

        public void Dispose()
        {
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch
            {
                // Temp cleanup best-effort.
            }
        }
    }

    private static async Task<Device> CreateDeviceAsync(
        IWebDavClient server, Device? copyKeyFrom = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage) { EncryptionSession = session };
        var device = new Device(
            directory, storage, diary, session,
            new SqliteAttachmentRepository(storage), store,
            new SyncEngine(store, session, server, new SyncEngineOptions
            {
                NoBackupDirectory = Path.Combine(directory, "no-backup"),
                DelayAsync = (_, _) => Task.CompletedTask,
            }));
        if (copyKeyFrom is null)
        {
            await session.SetupAsync(Password, FastParameters());
        }
        else
        {
            await diary.SaveMetaAsync((await copyKeyFrom.Diary.GetMetaAsync())!);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        }

        return device;
    }

    private static async Task<(Device A, Device B)> CreatePairAsync(FakeWebDavServer server)
    {
        var a = await CreateDeviceAsync(server);
        var init = await a.Engine.InitializeLibraryAsync();
        Assert.True(init.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"init: {init.Outcome} {init.Detail}");
        var b = await CreateDeviceAsync(server, copyKeyFrom: a);
        Assert.Equal(SyncOutcome.Completed,
            (await b.Engine.AdoptLibraryBindingAsync()).Outcome);
        var sync = await b.SyncAsync();
        Assert.True(sync.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange,
            $"b first sync: {sync.Outcome} {sync.Detail}");
        await a.SyncAsync();
        return (a, b);
    }

    private static string AttachmentObjectPath(FakeWebDavServer server) =>
        server.RequestLog
            .Where(r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"))
            .Select(r => r[4..]).Last();

    private static async Task<byte[]> ReadPlaintextAsync(Device device, DiaryAttachment row) =>
        await new AttachmentStorageService(device.Storage, device.Attachments, device.Session)
            .ReadAllBytesAsync(row);

    [Fact]
    public async Task Sync_CiphertextRandomObjectEncryptedMetadata_ReceiverLandsCiphertext()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("体检");
        var bytes = new byte[5000];
        new Random(11).NextBytes(bytes);
        var storage = new AttachmentStorageService(a.Storage, a.Attachments, a.Session);
        await storage.SaveFileAsync(
            entry.Id, new MemoryStream(bytes), "体检报告.pdf", "application/pdf");
        var aRow = Assert.Single(await a.Attachments.ListByEntryAsync(entry.Id));
        var plaintextHash = SyncKeyDerivation.Sha256Hex(bytes);
        Assert.Equal(plaintextHash, aRow.ContentHash);

        // A pre-stage-2 plaintext object under the content hash.
        var legacyPath = SyncLayout.AttachmentPath(plaintextHash);
        server.SeedCollection(SyncLayout.Root);
        server.SeedCollection(SyncLayout.AttachmentsDirectory);
        server.SeedFile(legacyPath, bytes);
        Assert.True(server.Exists(legacyPath));

        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);

        // Ciphertext under a random object id; legacy plaintext gone.
        var objectPath = AttachmentObjectPath(server);
        Assert.DoesNotContain(plaintextHash, objectPath);
        var objectName = objectPath[(objectPath.LastIndexOf('/') + 1)..];
        Assert.Equal(32, objectName.Length);
        var serverBytes = server.ReadRaw(objectPath)!;
        Assert.True(AttachmentCrypto.HasEncryptedMagic(serverBytes));
        Assert.NotEqual(bytes, serverBytes);
        Assert.False(server.Exists(legacyPath),
            "legacy plaintext object must be deleted after the encrypted replacement commits");

        // The version file leaks neither name, hash nor wrapped DEK.
        var versionPath = server.RequestLog
            .Where(r => r.StartsWith($"PUT {SyncLayout.EntriesDirectory}/"))
            .Select(r => r[4..]).Last();
        var versionText = Encoding.UTF8.GetString(server.ReadRaw(versionPath)!);
        Assert.DoesNotContain("体检报告", versionText);
        Assert.DoesNotContain(plaintextHash, versionText);
        Assert.DoesNotContain(Convert.ToBase64String(aRow.WrappedDek!), versionText);
        Assert.Contains(objectName, versionText);

        // Receiver lands ciphertext directly, adopting identity.
        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        var bRow = Assert.Single(await b.Attachments.ListByEntryAsync(entry.Id));
        Assert.Equal(aRow.Id, bRow.Id);
        Assert.Equal(1, bRow.EncryptionVersion);
        Assert.EndsWith(".sgatt", bRow.LocalPath);
        Assert.True(File.Exists(bRow.LocalPath));
        Assert.False(File.Exists(AttachmentCrypto.LogicalName(bRow.LocalPath)),
            "no plaintext sibling may land on the receiver");
        Assert.Equal(bytes, await ReadPlaintextAsync(b, bRow));

        // Converged: no ping-pong re-push on either side.
        Assert.Equal(SyncOutcome.NoChange, (await b.SyncAsync()).Outcome);
        Assert.Equal(SyncOutcome.NoChange, (await a.SyncAsync()).Outcome);
    }

    [Fact]
    public async Task Sync_PlaintextRowEncryptedBeforeUpload_NeverSendsPlaintext()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("旧附件");
        var bytes = "legacy plaintext attachment"u8.ToArray();
        var folder = Path.Combine(a.DirectoryPath, "attachments", entry.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        var plainPath = Path.Combine(folder, "old.bin");
        await File.WriteAllBytesAsync(plainPath, bytes);
        await a.Attachments.SaveAsync(new DiaryAttachment
        {
            DiaryEntryId = entry.Id,
            FileName = "old.bin",
            LocalPath = plainPath,
            ContentType = "application/octet-stream",
            Kind = "file",
            SizeBytes = bytes.Length,
            EncryptionVersion = 0,
        });

        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);

        // Local row encrypted in place, plaintext file gone.
        var aRow = Assert.Single(await a.Attachments.ListByEntryAsync(entry.Id));
        Assert.Equal(1, aRow.EncryptionVersion);
        Assert.False(File.Exists(plainPath));
        Assert.EndsWith(".sgatt", aRow.LocalPath);

        var serverBytes = server.ReadRaw(AttachmentObjectPath(server))!;
        Assert.True(AttachmentCrypto.HasEncryptedMagic(serverBytes));
        Assert.NotEqual(bytes, serverBytes);

        Assert.Equal(SyncOutcome.Completed, (await b.SyncAsync()).Outcome);
        var bRow = Assert.Single(await b.Attachments.ListByEntryAsync(entry.Id));
        Assert.Equal(bytes, await ReadPlaintextAsync(b, bRow));
    }

    [Fact]
    public async Task Sync_TamperedCiphertextOnServer_StopsExplicitly()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("带附件");
        var storage = new AttachmentStorageService(a.Storage, a.Attachments, a.Session);
        await storage.SaveFileAsync(
            entry.Id, new MemoryStream(new byte[2000]), "a.bin", "application/octet-stream");
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);

        var objectPath = AttachmentObjectPath(server);
        var tampered = server.ReadRaw(objectPath)!;
        tampered[^10] ^= 0xFF;
        server.SeedFile(objectPath, tampered);

        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Empty(await b.Attachments.ListByEntryAsync(entry.Id));
    }

    [Fact]
    public async Task Sync_TamperedMetadataOnServer_StopsExplicitly()
    {
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("带附件");
        var storage = new AttachmentStorageService(a.Storage, a.Attachments, a.Session);
        await storage.SaveFileAsync(
            entry.Id, new MemoryStream(new byte[100]), "secret-name.bin",
            "application/octet-stream");
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);

        var versionPath = server.RequestLog
            .Where(r => r.StartsWith($"PUT {SyncLayout.EntriesDirectory}/"))
            .Select(r => r[4..]).Last();
        var payload = JsonSerializer.Deserialize(
            server.ReadRaw(versionPath)!, SyncJsonContext.Default.SyncEntryPayload)!;
        var reference = Assert.Single(payload.Attachments);
        var enc = reference.Enc!.ToCharArray();
        enc[10] = enc[10] == 'A' ? 'B' : 'A';
        var tamperedPayload = payload with
        {
            Attachments = [reference with { Enc = new string(enc) }],
        };
        server.SeedFile(versionPath, JsonSerializer.SerializeToUtf8Bytes(
            tamperedPayload, SyncJsonContext.Default.SyncEntryPayload));

        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Empty(await b.Diary.ListAsync());
    }

    [Fact]
    public async Task Sync_PlaintextObjectOnServer_Refused()
    {
        // A plaintext object where ciphertext is expected (downgrade
        // / corruption) is refused, never landed as the attachment.
        var server = new FakeWebDavServer();
        var (a, b) = await CreatePairAsync(server);
        using var _a = a;
        using var _b = b;

        var entry = await a.WriteEntryAsync("带附件");
        var bytes = new byte[500];
        new Random(5).NextBytes(bytes);
        var storage = new AttachmentStorageService(a.Storage, a.Attachments, a.Session);
        await storage.SaveFileAsync(
            entry.Id, new MemoryStream(bytes), "a.bin", "application/octet-stream");
        Assert.Equal(SyncOutcome.Completed, (await a.SyncAsync()).Outcome);

        server.SeedFile(AttachmentObjectPath(server), bytes);
        var result = await b.SyncAsync();
        Assert.Equal(SyncOutcome.IntegrityStopped, result.Outcome);
        Assert.Empty(await b.Attachments.ListByEntryAsync(entry.Id));
    }

    [Fact]
    public async Task ExternalOpen_DesktopHasNoEquivalent_ReturnsFalse()
    {
        // Desktop cannot serve decrypted bytes to a system handler
        // without a plaintext temp file, so it honestly refuses;
        // Android's content provider is the memory-serving path
        // (device verification still owed).
        var device = await CreateDeviceAsync(new FakeWebDavServer());
        using var _device = device;
        var service = new TopLevelFileOpenService();
        var opened = await service.OpenEncryptedAttachmentAsync(
            new EncryptedAttachmentOpenRequest(
                Guid.NewGuid(), Guid.NewGuid(), "nowhere.sgatt", "a.pdf",
                "application/pdf", 3, new byte[60], device.Session));
        Assert.False(opened);

        // The interface default is likewise an honest false.
        IFileOpenService stub = new PlainOnlyFileOpenService();
        Assert.False(await stub.OpenEncryptedAttachmentAsync(
            new EncryptedAttachmentOpenRequest(
                Guid.NewGuid(), Guid.NewGuid(), "nowhere.sgatt", "a.pdf",
                "application/pdf", 3, new byte[60], device.Session)));
    }

    private sealed class PlainOnlyFileOpenService : IFileOpenService
    {
        public Task<bool> OpenFileAsync(
            string localPath, string? contentType = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
