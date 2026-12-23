using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Attachment encryption stage 1: SGATT chunked format, per-attachment
/// DEK wrapping, encrypted-at-save storage with transparent in-memory
/// reads, background migration of plaintext attachments (resumable),
/// password change leaving attachments untouched, and honest failure
/// on tampering / metadata loss.
/// </summary>
public sealed class AttachmentEncryptionTests
{
    private const string Password = "attachment-encryption-password";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    // ---- Core format ----

    [Fact]
    public async Task Crypto_RoundTrip_MultiChunkAndEmpty()
    {
        var dek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        foreach (var size in new[] { 0, 1, AttachmentCrypto.ChunkSizeBytes, AttachmentCrypto.ChunkSizeBytes * 2 + 123 })
        {
            var plain = new byte[size];
            new Random(size).NextBytes(plain);
            using var cipher = new MemoryStream();
            var result = await AttachmentCrypto.EncryptAsync(
                new MemoryStream(plain), cipher, dek);
            Assert.Equal(size, result.PlaintextLength);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(plain)).ToLowerInvariant(),
                result.PlaintextSha256Hex);
            Assert.True(AttachmentCrypto.HasEncryptedMagic(cipher.ToArray()));
            cipher.Position = 0;
            var roundTrip = await AttachmentCrypto.DecryptToBytesAsync(cipher, dek);
            Assert.Equal(plain, roundTrip);
        }
    }

    [Fact]
    public async Task Crypto_TamperTruncateWrongKey_AllFailClearly()
    {
        var dek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        var plain = new byte[AttachmentCrypto.ChunkSizeBytes + 10];
        new Random(7).NextBytes(plain);
        using var cipher = new MemoryStream();
        await AttachmentCrypto.EncryptAsync(new MemoryStream(plain), cipher, dek);
        var bytes = cipher.ToArray();

        var tampered = (byte[])bytes.Clone();
        tampered[^20] ^= 0xFF;
        await Assert.ThrowsAsync<AttachmentDecryptionException>(
            () => AttachmentCrypto.DecryptToBytesAsync(new MemoryStream(tampered), dek));

        var headerTampered = (byte[])bytes.Clone();
        headerTampered[20] ^= 0xFF; // inside the plaintext hash
        await Assert.ThrowsAsync<AttachmentDecryptionException>(
            () => AttachmentCrypto.DecryptToBytesAsync(new MemoryStream(headerTampered), dek));

        await Assert.ThrowsAsync<AttachmentDecryptionException>(
            () => AttachmentCrypto.DecryptToBytesAsync(
                new MemoryStream(bytes[..^30]), dek));

        var wrongDek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        await Assert.ThrowsAsync<AttachmentDecryptionException>(
            () => AttachmentCrypto.DecryptToBytesAsync(new MemoryStream(bytes), wrongDek));
    }

    [Fact]
    public void WrapDek_TransplantedMetadataFails()
    {
        var diaryKey = RandomNumberGenerator.GetBytes(32);
        var dek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        var attachmentId = Guid.NewGuid();
        var entryId = Guid.NewGuid();
        var wrapped = AttachmentCrypto.WrapDek(diaryKey, attachmentId, entryId, dek);
        Assert.Equal(dek, AttachmentCrypto.UnwrapDek(diaryKey, attachmentId, entryId, wrapped));
        Assert.Throws<AttachmentDecryptionException>(
            () => AttachmentCrypto.UnwrapDek(diaryKey, Guid.NewGuid(), entryId, wrapped));
        Assert.Throws<AttachmentDecryptionException>(
            () => AttachmentCrypto.UnwrapDek(
                RandomNumberGenerator.GetBytes(32), attachmentId, entryId, wrapped));
    }

    // ---- Storage ----

    [Fact]
    public async Task Save_EncryptsAtRest_ReadsTransparently()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var bytes = new byte[300_000];
        new Random(3).NextBytes(bytes);

        var saved = await fixture.Storage.SaveFileAsync(
            entryId, new MemoryStream(bytes), "报告.pdf", "application/pdf");

        var row = Assert.Single(await fixture.Attachments.ListByEntryAsync(entryId));
        Assert.Equal(1, row.EncryptionVersion);
        Assert.NotNull(row.WrappedDek);
        Assert.EndsWith(".sgatt", row.LocalPath);
        Assert.EndsWith(".pdf", saved.RelativePath);
        Assert.Equal(bytes.Length, row.SizeBytes);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), row.ContentHash);
        var onDisk = await File.ReadAllBytesAsync(row.LocalPath);
        Assert.True(AttachmentCrypto.HasEncryptedMagic(onDisk));
        Assert.NotEqual(bytes, onDisk);
        Assert.Equal(bytes, await fixture.Storage.ReadAllBytesAsync(row));
    }

    [Fact]
    public async Task Save_WhileLocked_RefusedAndLeavesNoFile()
    {
        var fixture = await NewFixtureAsync();
        fixture.Session.Lock();
        await Assert.ThrowsAsync<DiaryEncryptionLockedException>(
            () => fixture.Storage.SaveFileAsync(
                Guid.NewGuid(), new MemoryStream(new byte[10]), "a.pdf", "application/pdf"));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "attachments")));
    }

    [Fact]
    public async Task SaveFile_UnseekableOverCap_LeavesNoPartialFile()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var bytes = new byte[AttachmentLimits.MaxFileSizeBytes + 1];
        await Assert.ThrowsAsync<AttachmentTooLargeException>(
            () => fixture.Storage.SaveFileAsync(
                entryId, new NonSeekableStream(bytes), "big.zip", "application/zip"));
        var folder = Path.Combine(fixture.Root, "attachments", entryId.ToString("N"));
        Assert.True(!Directory.Exists(folder) || !Directory.EnumerateFiles(folder).Any());
        Assert.Empty(await fixture.Attachments.ListByEntryAsync(entryId));
    }

    [Fact]
    public async Task Read_MetadataLostOrTampered_FailsClearly()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        await fixture.Storage.SaveFileAsync(
            entryId, new MemoryStream("hello"u8.ToArray()), "a.txt", "text/plain");
        var row = Assert.Single(await fixture.Attachments.ListByEntryAsync(entryId));

        var noMetadata = new DiaryAttachment
        {
            Id = row.Id,
            DiaryEntryId = row.DiaryEntryId,
            LocalPath = row.LocalPath,
            EncryptionVersion = 1,
            WrappedDek = null,
        };
        await Assert.ThrowsAsync<AttachmentDecryptionException>(
            () => fixture.Storage.ReadAllBytesAsync(noMetadata));

        var onDisk = await File.ReadAllBytesAsync(row.LocalPath);
        onDisk[^5] ^= 0xFF;
        await File.WriteAllBytesAsync(row.LocalPath, onDisk);
        await Assert.ThrowsAsync<AttachmentDecryptionException>(
            () => fixture.Storage.ReadAllBytesAsync(row));
    }

    [Fact]
    public async Task ChangePassword_AttachmentsStillOpen_WrappedDekUntouched()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var bytes = "secret photo bytes"u8.ToArray();
        await fixture.Storage.SaveFileAsync(
            entryId, new MemoryStream(bytes), "a.bin", "application/octet-stream");
        var before = Assert.Single(await fixture.Attachments.ListByEntryAsync(entryId));

        Assert.True(await fixture.Session.ChangePasswordAsync(
            Password, "a brand new password", FastParameters()));
        fixture.Session.Lock();
        Assert.Equal(
            DiaryUnlockResult.Success,
            await fixture.Session.UnlockAsync("a brand new password"));

        var after = Assert.Single(await fixture.Attachments.ListByEntryAsync(entryId));
        Assert.Equal(before.WrappedDek, after.WrappedDek);
        Assert.Equal(bytes, await fixture.Storage.ReadAllBytesAsync(after));
    }

    [Fact]
    public async Task EditorDisplay_EncryptedImageInlinesAndRoundTrips()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8Xw8AAwMCAO+ip1sAAAAASUVORK5CYII=");
        var saved = await fixture.Storage.SaveImageAsync(entryId, new MemoryStream(png));

        var editor = new EditorDocumentService(fixture.Options, fixture.Session);
        var stored = $"正文\n\n![image]({saved.RelativePath})";
        var display = editor.ToDisplayMarkdown(stored);
        Assert.Contains($"![image](data:image/png;base64,{Convert.ToBase64String(png)})", display);
        Assert.Equal(stored, editor.FromDisplayMarkdown(display, entryId));
    }

    [Fact]
    public async Task SyncBlobRead_ReturnsCiphertextUnderRandomObjectId()
    {
        // Stage 2: the sync blob is the SGATT ciphertext verbatim,
        // addressed by a random object id minted at prepare — the
        // plaintext and its hash never leave the device.
        var fixture = await NewFixtureAsync();
        var diary = new SqliteDiaryRepository(fixture.Options)
        {
            EncryptionSession = fixture.Session,
        };
        var entry = new DiaryEntry
        {
            Title = "带附件",
            Content = "<p>x</p>",
            DiaryDate = new DateOnly(2026, 12, 23),
        };
        await diary.SaveAsync(entry);
        var bytes = new byte[1000];
        new Random(9).NextBytes(bytes);
        await fixture.Storage.SaveFileAsync(
            entry.Id, new MemoryStream(bytes), "体检报告.pdf", "application/pdf");
        var row = Assert.Single(await fixture.Attachments.ListByEntryAsync(entry.Id));

        var store = new SqliteSyncStore(fixture.Options)
        {
            EncryptionSession = fixture.Session,
        };
        var prepared = await store.PrepareAsync(fixture.Session, "device-a");
        var local = Assert.Single(prepared.Objects,
            o => o.ObjectType == SyncObjectType.Entry);
        var attachmentObject = Assert.Single(local.AttachmentObjects);
        Assert.Equal(32, attachmentObject.ObjectId.Length);
        Assert.NotEqual(row.ContentHash, attachmentObject.ObjectId);
        Assert.Equal(row.ContentHash, attachmentObject.LegacyContentHash);

        // The version file carries only obj + encrypted metadata:
        // no file name, no plaintext hash, no wrapped DEK in clear.
        var versionText = System.Text.Encoding.UTF8.GetString(local.VersionFileBytes!);
        Assert.DoesNotContain("体检报告", versionText);
        Assert.DoesNotContain(row.ContentHash!, versionText);
        Assert.DoesNotContain(Convert.ToBase64String(row.WrappedDek!), versionText);
        Assert.Contains(attachmentObject.ObjectId, versionText);

        var blob = await store.ReadAttachmentBlobAsync(attachmentObject.ObjectId);
        Assert.NotNull(blob);
        Assert.True(AttachmentCrypto.HasEncryptedMagic(blob!));
        Assert.NotEqual(bytes, blob);
        // Reading by plaintext hash finds nothing in stage 2.
        Assert.Null(await store.ReadAttachmentBlobAsync(row.ContentHash!));
    }

    [Fact]
    public void MetadataEnvelope_RoundTripAndTamperFails()
    {
        var diaryKey = RandomNumberGenerator.GetBytes(32);
        var entryId = Guid.NewGuid();
        var objectId = Guid.NewGuid().ToString("N");
        var envelope = AttachmentCrypto.EncryptMetadata(
            diaryKey, entryId, objectId, "metadata-json"u8);
        Assert.Equal(
            "metadata-json",
            System.Text.Encoding.UTF8.GetString(AttachmentCrypto.DecryptMetadata(
                diaryKey, entryId, objectId, envelope)));
        // Transplant to another entry/object fails (AAD-bound).
        Assert.Throws<AttachmentDecryptionException>(() =>
            AttachmentCrypto.DecryptMetadata(diaryKey, Guid.NewGuid(), objectId, envelope));
        Assert.Throws<AttachmentDecryptionException>(() =>
            AttachmentCrypto.DecryptMetadata(
                diaryKey, entryId, Guid.NewGuid().ToString("N"), envelope));
        // Missing / malformed metadata fails explicitly.
        Assert.Throws<AttachmentDecryptionException>(() =>
            AttachmentCrypto.DecryptMetadata(diaryKey, entryId, objectId, null));
        Assert.Throws<AttachmentDecryptionException>(() =>
            AttachmentCrypto.DecryptMetadata(diaryKey, entryId, objectId, "not-base64!!"));
    }

    // ---- Migration ----

    [Fact]
    public async Task Migration_EncryptsPlaintext_VerifiesAndDeletesPlaintext()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var first = await SeedPlaintextAsync(fixture, entryId, "photo.png", new byte[5000]);
        var second = await SeedPlaintextAsync(
            fixture, entryId, "doc.pdf", "pdf bytes"u8.ToArray());

        // Viewing works before migration (plaintext read as-is).
        Assert.Equal(5000, (await fixture.Storage.ReadAllBytesAsync(first)).Length);

        var job = new AttachmentEncryptionMigrationJob(fixture.Options, fixture.Session);
        var result = await job.RunAsync();
        Assert.Equal(2, result.Migrated);
        Assert.Equal(0, result.Failed);
        Assert.Equal(0, result.Remaining);

        foreach (var seeded in new[] { first, second })
        {
            Assert.False(File.Exists(seeded.LocalPath));
            var row = await fixture.Attachments.GetByIdAsync(seeded.Id);
            Assert.NotNull(row);
            Assert.Equal(1, row!.EncryptionVersion);
            Assert.EndsWith(".sgatt", row.LocalPath);
            Assert.True(File.Exists(row.LocalPath));
            var plain = await fixture.Storage.ReadAllBytesAsync(row);
            Assert.Equal(seeded.SizeBytes, plain.Length);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(plain)).ToLowerInvariant(),
                row.ContentHash);
        }

        // Re-run is a no-op.
        var again = await job.RunAsync();
        Assert.Equal(0, again.Migrated);
        Assert.Equal(0, again.Remaining);
    }

    [Fact]
    public async Task Migration_InterruptedAndCrashLeftovers_ResumeCleanly()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var seeded = await SeedPlaintextAsync(
            fixture, entryId, "photo.png", new byte[1234]);

        // Crash leftovers: orphan ciphertext + temp beside the
        // still-authoritative plaintext.
        await File.WriteAllBytesAsync(seeded.LocalPath + ".sgatt", new byte[99]);
        await File.WriteAllBytesAsync(seeded.LocalPath + ".sgatt.tmp-deadbeef", new byte[10]);

        var job = new AttachmentEncryptionMigrationJob(fixture.Options, fixture.Session);

        // Interrupted before starting: nothing changes, plaintext viewable.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var paused = await job.RunAsync(cancelled.Token);
        Assert.True(paused.Paused);
        Assert.True(File.Exists(seeded.LocalPath));

        // Resume completes and cleans the leftovers.
        var result = await job.RunAsync();
        Assert.Equal(1, result.Migrated);
        Assert.Equal(0, result.Remaining);
        Assert.False(File.Exists(seeded.LocalPath));
        var folder = Path.GetDirectoryName(seeded.LocalPath)!;
        Assert.DoesNotContain(
            Directory.EnumerateFiles(folder),
            file => file.Contains(".tmp-", StringComparison.Ordinal));
        var row = await fixture.Attachments.GetByIdAsync(seeded.Id);
        Assert.Equal(1234, (await fixture.Storage.ReadAllBytesAsync(row!)).Length);

        // Crash after row update, before plaintext delete: the next
        // run removes the plaintext sibling.
        await File.WriteAllBytesAsync(seeded.LocalPath, new byte[1234]);
        var cleanup = await job.RunAsync();
        Assert.Equal(0, cleanup.Migrated);
        Assert.False(File.Exists(seeded.LocalPath));
    }

    [Fact]
    public async Task Migration_LockedDoesNothing_UnlockResumes()
    {
        var fixture = await NewFixtureAsync();
        var entryId = Guid.NewGuid();
        var seeded = await SeedPlaintextAsync(fixture, entryId, "a.png", new byte[10]);
        var job = new AttachmentEncryptionMigrationJob(fixture.Options, fixture.Session);

        fixture.Session.Lock();
        var locked = await job.RunAsync();
        Assert.True(locked.Paused);
        Assert.True(File.Exists(seeded.LocalPath));

        Assert.Equal(
            DiaryUnlockResult.Success, await fixture.Session.UnlockAsync(Password));
        // Unlock itself triggers the background run; poll until it
        // (or an explicit run) has migrated the file.
        for (var i = 0; i < 100 && File.Exists(seeded.LocalPath); i++)
        {
            await job.RunAsync();
            await Task.Delay(50);
        }

        Assert.False(File.Exists(seeded.LocalPath));
    }

    // ---- Fixture ----

    private sealed record Fixture(
        string Root,
        StorageOptions Options,
        DiaryEncryptionSession Session,
        SqliteAttachmentRepository Attachments,
        AttachmentStorageService Storage);

    private static async Task<Fixture> NewFixtureAsync()
    {
        var root = Path.Combine(
            Path.GetTempPath(), "shiguang-attenc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var options = new StorageOptions(Path.Combine(root, "shiguang.db"));
        var diary = new SqliteDiaryRepository(options);
        await diary.ListAsync();
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        await session.SetupAsync(Password, FastParameters());
        var attachments = new SqliteAttachmentRepository(options);
        var storage = new AttachmentStorageService(options, attachments, session);
        return new Fixture(root, options, session, attachments, storage);
    }

    private static async Task<DiaryAttachment> SeedPlaintextAsync(
        Fixture fixture, Guid entryId, string fileName, byte[] bytes)
    {
        var folder = Path.Combine(
            fixture.Root, "attachments", entryId.ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, fileName);
        await File.WriteAllBytesAsync(path, bytes);
        var attachment = new DiaryAttachment
        {
            DiaryEntryId = entryId,
            FileName = fileName,
            LocalPath = path,
            ContentType = AttachmentContentType.FromFileName(fileName),
            Kind = AttachmentKind.FromContentType(AttachmentContentType.FromFileName(fileName)),
            SizeBytes = bytes.Length,
            ContentHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            EncryptionVersion = 0,
        };
        await fixture.Attachments.SaveAsync(attachment);
        return attachment;
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
