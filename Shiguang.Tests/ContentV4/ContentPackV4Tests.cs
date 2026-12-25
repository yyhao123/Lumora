using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiguang.Core.Sync;
using Xunit;

namespace Shiguang.Tests.ContentV4;

public sealed class ContentPackV4Tests
{
    private const string EntryId = "11111111-1111-4111-8111-111111111111";
    private const string TemplateId = "22222222-2222-4222-8222-222222222222";
    private const string EntryHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"; // 43 chars
    private const string TemplateHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"; // 43 chars

    /// <summary>
    /// F-23: Hand-constructed independent SGPACK01 golden byte vector.
    /// Does NOT call BuildPack to produce the expected bytes.
    /// entry(100 B) + template(200 B) -> offsets 103, 329, total 561 B.
    /// </summary>
    [Fact]
    public void SGPACK01_GoldenVector_MatchesExactOffsetsAndBytes()
    {
        var entryPayload = new byte[100];
        var templatePayload = new byte[200];
        for (var i = 0; i < entryPayload.Length; i++) entryPayload[i] = (byte)(i + 1);
        for (var i = 0; i < templatePayload.Length; i++) templatePayload[i] = (byte)(200 - i);

        // Hand-construct the expected 561-byte vector independently of ContentPackV4Format.BuildPack.
        var expected = new byte[561];
        var pos = 0;
        "SGPACK01"u8.CopyTo(expected.AsSpan(pos, 8)); pos += 8;
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(pos, 4), 2); pos += 4;
        Assert.Equal(12, pos);

        // Frame 1: entry
        expected[pos++] = 5;
        Encoding.UTF8.GetBytes("entry").CopyTo(expected, pos); pos += 5;
        expected[pos++] = 36;
        Encoding.UTF8.GetBytes(EntryId).CopyTo(expected, pos); pos += 36;
        expected[pos++] = 43;
        Encoding.UTF8.GetBytes(EntryHash).CopyTo(expected, pos); pos += 43;
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(pos, 4), 100); pos += 4;
        Assert.Equal(103, pos);
        entryPayload.CopyTo(expected, pos); pos += 100;
        SHA256.HashData(entryPayload).CopyTo(expected, pos); pos += 32;
        Assert.Equal(235, pos);

        // Frame 2: template
        expected[pos++] = 8;
        Encoding.UTF8.GetBytes("template").CopyTo(expected, pos); pos += 8;
        expected[pos++] = 36;
        Encoding.UTF8.GetBytes(TemplateId).CopyTo(expected, pos); pos += 36;
        expected[pos++] = 43;
        Encoding.UTF8.GetBytes(TemplateHash).CopyTo(expected, pos); pos += 43;
        BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(pos, 4), 200); pos += 4;
        Assert.Equal(329, pos);
        templatePayload.CopyTo(expected, pos); pos += 200;
        SHA256.HashData(templatePayload).CopyTo(expected, pos); pos += 32;
        Assert.Equal(561, pos);

        // Pass inputs in reversed order to verify deterministic sorting (entry < template).
        var built = ContentPackV4Format.BuildPack(
        [
            new ContentPackInput(SyncObjectType.Template, TemplateId, TemplateHash, templatePayload),
            new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, entryPayload),
        ]);

        Assert.Equal(561, built.PackBytes.Length);
        Assert.Equal(expected, built.PackBytes);
        Assert.Equal(2, built.Entries.Count);
        Assert.Equal(103, built.Entries[0].PayloadOffset);
        Assert.Equal(100, built.Entries[0].PayloadLength);
        Assert.Equal(329, built.Entries[1].PayloadOffset);
        Assert.Equal(200, built.Entries[1].PayloadLength);

        // Parse & slice directly from the hand-constructed golden vector.
        Assert.True(ContentPackV4Format.TryParsePack(expected, out var parsed, out var err));
        Assert.Equal(ContentPackErrorKind.None, err);
        Assert.Equal(2, parsed.Count);

        var loc1 = ContentPackV4Loc.ForPackEntry(
            built.PackSha256, 103, 100, SyncKeyDerivation.Sha256Hex(entryPayload));
        var loc2 = ContentPackV4Loc.ForPackEntry(
            built.PackSha256, 329, 200, SyncKeyDerivation.Sha256Hex(templatePayload));
        Assert.True(ContentPackV4Format.TryReadVerifiedSlice(
            expected, loc1, SyncObjectType.Entry, EntryId, EntryHash, out var slice1, out _));
        Assert.True(slice1.SequenceEqual(entryPayload));
        Assert.True(ContentPackV4Format.TryReadVerifiedSlice(
            expected, loc2, SyncObjectType.Template, TemplateId, TemplateHash, out var slice2, out _));
        Assert.True(slice2.SequenceEqual(templatePayload));
    }

    [Fact]
    public void SGPACK01_RejectsMalformedCrossFormatAndBadSlices()
    {
        var payload = FakeV4EncryptionSession.DeterministicPayload(64);
        var built = ContentPackV4Format.BuildPack(
            [new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, payload)]);
        var valid = built.PackBytes;

        // Cross-format isolation: SGSNAP01 must NOT parse as SGPACK01 and vice versa.
        var snapBuilt = ContentPackV4Format.BuildSnapshotPack(
            [new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, payload)]);
        Assert.False(ContentPackV4Format.TryParsePack(snapBuilt.PackBytes, out _, out var err));
        Assert.Equal(ContentPackErrorKind.InvalidMagic, err);
        Assert.False(ContentPackV4Format.TryParseSnapshotPack(valid, out _, out err));
        Assert.Equal(ContentPackErrorKind.InvalidMagic, err);

        // Wrong magic.
        var badMagic = (byte[])valid.Clone();
        badMagic[0] = (byte)'X';
        Assert.False(ContentPackV4Format.TryParsePack(badMagic, out _, out err));
        Assert.Equal(ContentPackErrorKind.InvalidMagic, err);

        // Empty pack rejected.
        Assert.Throws<ContentPackException>(() => ContentPackV4Format.BuildPack([]));
        var zeroCount = (byte[])valid.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(zeroCount.AsSpan(8, 4), 0);
        Assert.False(ContentPackV4Format.TryParsePack(zeroCount, out _, out err));
        Assert.Equal(ContentPackErrorKind.EmptyPack, err);

        // Hostile count > 2000 rejected.
        var hugeCount = (byte[])valid.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(hugeCount.AsSpan(8, 4), 2001);
        Assert.False(ContentPackV4Format.TryParsePack(hugeCount, out _, out err));
        Assert.Equal(ContentPackErrorKind.InvalidCount, err);

        // Truncated.
        Assert.False(ContentPackV4Format.TryParsePack(valid.AsSpan(0, valid.Length - 1), out _, out err));
        Assert.Equal(ContentPackErrorKind.Truncated, err);

        // Trailing garbage.
        var trailing = new byte[valid.Length + 1];
        valid.CopyTo(trailing, 0);
        Assert.False(ContentPackV4Format.TryParsePack(trailing, out _, out err));
        Assert.Equal(ContentPackErrorKind.TrailingBytes, err);

        // Tampered payload byte -> SHA-256 mismatch.
        var tampered = (byte[])valid.Clone();
        tampered[103] ^= 0xFF;
        Assert.False(ContentPackV4Format.TryParsePack(tampered, out _, out err));
        Assert.Equal(ContentPackErrorKind.HashMismatch, err);

        // Malicious loc pointing to wrong object / header / shifted offset.
        var validLoc = ContentPackV4Loc.ForPackEntry(
            built.PackSha256, 103, 64, SyncKeyDerivation.Sha256Hex(payload));
        Assert.False(ContentPackV4Format.TryReadVerifiedSlice(
            valid, validLoc, SyncObjectType.Entry, TemplateId, EntryHash, out _, out err));
        Assert.Equal(ContentPackErrorKind.WrongObject, err);

        var headerLoc = validLoc with { Offset = 12 };
        Assert.False(ContentPackV4Format.TryReadVerifiedSlice(
            valid, headerLoc, SyncObjectType.Entry, EntryId, EntryHash, out _, out err));
        Assert.Equal(ContentPackErrorKind.InvalidLocation, err);

        // Duplicate key rejected on build.
        Assert.Throws<ContentPackException>(() => ContentPackV4Format.BuildPack(
        [
            new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, payload),
            new ContentPackInput(SyncObjectType.Entry, EntryId, TemplateHash, payload),
        ]));

        // Inline object types forbid loc; body types require loc.
        Assert.True(ContentPackV4Loc.ValidateForObjectType(SyncObjectType.Entry, validLoc));
        Assert.False(ContentPackV4Loc.ValidateForObjectType(SyncObjectType.Entry, null));
        Assert.True(ContentPackV4Loc.ValidateForObjectType(SyncObjectType.Category, null));
        Assert.False(ContentPackV4Loc.ValidateForObjectType(SyncObjectType.Category, validLoc));
    }

    [Fact]
    public void CapacityBoundaries_4MiB_8MiB_16MiB_And_2000_2001()
    {
        var store = new ContentPackStoreV4(new FakeV4WebDavClient());

        // Empty batch returns empty.
        var empty = store.PrepareBatch([]);
        Assert.Empty(empty.Artifacts);
        Assert.Empty(empty.Items);

        // F-24: Exactly 8 MiB raw payload -> framed size exceeds 8 MiB -> MUST go standalone.
        var exact8MiB = new byte[ContentPackV4Format.MaxPackBytes];
        exact8MiB[0] = 1;
        var batch8 = store.PrepareBatch([new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, exact8MiB)]);
        Assert.Single(batch8.Artifacts);
        Assert.False(batch8.Artifacts[0].IsPack);
        Assert.Equal(ContentPackV4Loc.KindEntry, batch8.Items[0].Location.Kind);

        // Max payload that STILL fits in a single 8 MiB pack (exact boundary).
        var frameOverhead = (int)(ContentPackV4Format.HeaderBytes
            + ContentPackV4Format.ComputeFrameBytes(SyncObjectType.Entry, EntryId, EntryHash, 0));
        var exactFit = new byte[ContentPackV4Format.MaxPackBytes - frameOverhead];
        var batchFit = store.PrepareBatch([new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, exactFit)]);
        Assert.Single(batchFit.Artifacts);
        Assert.True(batchFit.Artifacts[0].IsPack);
        Assert.Equal(ContentPackV4Format.MaxPackBytes, batchFit.Artifacts[0].Bytes.Length);

        // 1 byte over exact fit -> standalone.
        var overByOne = new byte[exactFit.Length + 1];
        var batchOver = store.PrepareBatch([new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, overByOne)]);
        Assert.Single(batchOver.Artifacts);
        Assert.False(batchOver.Artifacts[0].IsPack);

        // 4 MiB target boundary: single 5 MiB entry allowed in a single-entry pack (<= 8 MiB).
        var fiveMiB = new byte[5 * 1024 * 1024];
        var batch5 = store.PrepareBatch([new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, fiveMiB)]);
        Assert.Single(batch5.Artifacts);
        Assert.True(batch5.Artifacts[0].IsPack);

        // 16 MiB standalone boundary: exact fits, +1 rejected.
        var exact16MiB = new byte[ContentPackV4Format.MaxStandaloneBytes];
        var standaloneOk = store.PrepareStandalone(new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, exact16MiB));
        Assert.Single(standaloneOk.Artifacts);

        var over16MiB = new byte[ContentPackV4Format.MaxStandaloneBytes + 1];
        var ex = Assert.Throws<ContentPackException>(() =>
            store.PrepareStandalone(new ContentPackInput(SyncObjectType.Entry, EntryId, EntryHash, over16MiB)));
        Assert.Equal(ContentPackErrorKind.SizeLimitExceeded, ex.Kind);

        // 2000 vs 2001 entries split boundary.
        var smallPayload = new byte[16];
        var items2000 = Enumerable.Range(1, 2000)
            .Select(i => new ContentPackInput(
                SyncObjectType.Entry,
                FakeV4EncryptionSession.DeterministicId(i),
                FakeV4EncryptionSession.DeterministicHash($"h-{i}"),
                smallPayload))
            .ToList();
        var batch2000 = store.PrepareBatch(items2000);
        Assert.Single(batch2000.Artifacts);

        var items2001 = new List<ContentPackInput>(items2000)
        {
            new(SyncObjectType.Entry,
                FakeV4EncryptionSession.DeterministicId(2001),
                FakeV4EncryptionSession.DeterministicHash("h-2001"),
                smallPayload),
        };
        var batch2001 = store.PrepareBatch(items2001);
        Assert.Equal(2, batch2001.Artifacts.Count);
    }

    [Fact]
    public void PathSecurity_RejectsTraversalAndForeignPaths()
    {
        var goodSha = new string('a', 64);
        Assert.True(ContentPackV4Paths.IsValidPackPath(ContentPackV4Paths.PackPath(goodSha), out _));
        Assert.True(ContentPackV4Paths.IsValidEntryPath(ContentPackV4Paths.EntryPath(goodSha), out _));

        Assert.False(ContentPackV4Paths.IsValidPackPath($"shiguang-sync/content/v4/body/packs/../p-{goodSha}.bin", out _));
        Assert.False(ContentPackV4Paths.IsValidPackPath($"https://evil.example/p-{goodSha}.bin", out _));
        Assert.False(ContentPackV4Paths.IsValidPackPath($"shiguang-sync\\content\\v4\\body\\packs\\p-{goodSha}.bin", out _));
        Assert.False(ContentPackV4Paths.IsValidPackPath($"/shiguang-sync/content/v4/body/packs/p-{goodSha}.bin", out _));
        Assert.False(ContentPackV4Paths.IsValidPackPath($"shiguang-sync/entries/p-{goodSha}.bin", out _));
        Assert.False(ContentPackV4Paths.IsValidPackPath($"shiguang-sync/content/v4/body/packs/p-{goodSha.ToUpperInvariant()}.bin", out _));
    }

    [Fact]
    public async Task BatchImport_DedupRead_And_EditWritesStandaloneWithoutTouchingBasePack()
    {
        var dav = new FakeV4WebDavClient();
        var store = new ContentPackStoreV4(dav);

        var items = Enumerable.Range(1, 5)
            .Select(i => new ContentPackInput(
                i == 5 ? SyncObjectType.Template : SyncObjectType.Entry,
                FakeV4EncryptionSession.DeterministicId(i),
                FakeV4EncryptionSession.DeterministicHash($"base-{i}"),
                FakeV4EncryptionSession.DeterministicPayload(512, (byte)i)))
            .ToList();

        var prepared = store.PrepareBatch(items);
        Assert.Single(prepared.Artifacts);
        Assert.All(prepared.Items, item => Assert.Equal(ContentPackConfirmationState.PendingUpload, item.State));

        var confirmed = await store.UploadAndConfirmAsync(prepared);
        Assert.All(confirmed, item => Assert.Equal(ContentPackConfirmationState.Confirmed, item.State));
        var basePackPath = prepared.Artifacts[0].RemotePath;
        var basePackBytesBefore = dav.GetRawFile(basePackPath)!;

        // Reading all 5 items from the same pack performs exactly ONE GET.
        dav.ResetCounters();
        var readReqs = confirmed.Select(c => new ContentPackReadRequest(
            c.ObjectType, c.ObjectId, c.SemanticHash, c.Location)).ToList();
        var readResults = await store.ReadObjectsAsync(readReqs);
        Assert.Equal(5, readResults.Count);
        Assert.All(readResults, r => Assert.True(r.Succeeded));
        Assert.Equal(1, dav.GetCount);

        // Editing one entry from the base pack writes ONLY a standalone file; base pack untouched.
        dav.ResetCounters();
        var editedPayload = FakeV4EncryptionSession.DeterministicPayload(700, 0xEE);
        var editedBatch = store.PrepareStandalone(new ContentPackInput(
            SyncObjectType.Entry,
            items[0].ObjectId,
            FakeV4EncryptionSession.DeterministicHash("edit-1"),
            editedPayload));
        var editedConfirmed = await store.UploadAndConfirmAsync(editedBatch);
        Assert.Equal(ContentPackV4Loc.KindEntry, editedConfirmed[0].Location.Kind);
        Assert.Equal(1, dav.PutCount);
        Assert.Equal(basePackBytesBefore, dav.GetRawFile(basePackPath));
    }

    [Fact]
    public async Task UploadAndConfirm_HandlesLostResponseAndReadBackMismatch()
    {
        // Lost PUT response where server actually stored the bytes -> reconciles cleanly.
        var dav = new FakeV4WebDavClient
        {
            StoreBeforeThrowingOnPut = true,
            OnBeforePut = (_, _) => new WebDavSyncException(WebDavErrorKind.NetworkError, "PUT"),
        };
        var store = new ContentPackStoreV4(dav);
        var prepared = store.PrepareStandalone(new ContentPackInput(
            SyncObjectType.Entry, EntryId, EntryHash, FakeV4EncryptionSession.DeterministicPayload(128)));
        var confirmed = await store.UploadAndConfirmAsync(prepared);
        Assert.Equal(ContentPackConfirmationState.Confirmed, confirmed[0].State);

        // Corrupted read-back -> MUST fail, never falsely confirm.
        var davCorrupt = new FakeV4WebDavClient
        {
            TransformReadBack = (_, bytes) =>
            {
                var copy = (byte[])bytes.Clone();
                copy[0] ^= 0xAA;
                return copy;
            },
        };
        var storeCorrupt = new ContentPackStoreV4(davCorrupt);
        var ex = await Assert.ThrowsAsync<ContentPackException>(
            () => storeCorrupt.UploadAndConfirmAsync(prepared));
        Assert.Equal(ContentPackErrorKind.ReadBackMismatch, ex.Kind);
    }

    [Fact]
    public async Task Scale10k_RealPackRoundTrip_RecordsMetrics()
    {
        const int count = 10_000;
        var dav = new FakeV4WebDavClient();
        var store = new ContentPackStoreV4(dav);
        var sw = Stopwatch.StartNew();

        var items = new List<ContentPackInput>(count);
        for (var i = 0; i < count; i++)
        {
            var payloadSize = (i % 10 == 0) ? 2048 : 1024;
            items.Add(new ContentPackInput(
                i % 50 == 0 ? SyncObjectType.Template : SyncObjectType.Entry,
                FakeV4EncryptionSession.DeterministicId(i + 1),
                FakeV4EncryptionSession.DeterministicHash($"s10k-{i}"),
                FakeV4EncryptionSession.DeterministicPayload(payloadSize, (byte)(i & 0xFF))));
        }

        var memBefore = GC.GetTotalMemory(true);
        var prepared = store.PrepareBatch(items);
        var confirmed = await store.UploadAndConfirmAsync(prepared);
        var upRequests = dav.PutCount + dav.GetCount + dav.MkcolCount;
        var upBytes = dav.BytesUploaded;
        var readBackBytes = dav.BytesDownloaded;

        dav.ResetCounters();
        var reqs = confirmed.Select(c => new ContentPackReadRequest(
            c.ObjectType, c.ObjectId, c.SemanticHash, c.Location)).ToList();
        var readResults = await store.ReadObjectsAsync(reqs, maxConcurrency: 4, maxCachedPacks: 2);
        var memAfter = GC.GetTotalMemory(false);
        sw.Stop();

        Assert.Equal(count, readResults.Count);
        Assert.All(readResults, r => Assert.True(r.Succeeded));
        Assert.Equal(prepared.Artifacts.Count, dav.GetCount); // Each pack fetched once!

        var metrics = new
        {
            count,
            packCount = prepared.Artifacts.Count,
            uploadPhaseRequests = upRequests,
            downloadPhaseGetRequests = dav.GetCount,
            bytesUploaded = upBytes,
            bytesReadBack = readBackBytes,
            bytesDownloaded = dav.BytesDownloaded,
            elapsedMs = sw.ElapsedMilliseconds,
            managedMemoryDeltaBytes = Math.Max(0, memAfter - memBefore),
        };
        WriteArtifact("scale-10k-pack-roundtrip.json", metrics);
    }

    [Fact]
    public void Scale100k_BatchedCodecAndBucketIndex_StaysWithinLimits()
    {
        const int totalCount = 100_000;
        const int batchSize = 1000;
        const int bucketCount = 16;
        var sw = Stopwatch.StartNew();
        var totalPacks = 0;
        long totalEncodedBytes = 0;
        var bucketCounts = new int[bucketCount];

        for (var offset = 0; offset < totalCount; offset += batchSize)
        {
            var batch = new List<ContentPackInput>(batchSize);
            for (var i = 0; i < batchSize; i++)
            {
                var idx = offset + i + 1;
                var type = idx % 100 == 0 ? SyncObjectType.Template : SyncObjectType.Entry;
                var id = FakeV4EncryptionSession.DeterministicId(idx);
                bucketCounts[ContentSnapshotV4.ComputeBucket(type, id, bucketCount)]++;
                batch.Add(new ContentPackInput(
                    type,
                    id,
                    FakeV4EncryptionSession.DeterministicHash($"s100k-{idx}"),
                    FakeV4EncryptionSession.DeterministicPayload(512, (byte)(idx & 0xFF))));
            }

            var built = ContentPackV4Format.BuildPack(batch);
            Assert.True(ContentPackV4Format.TryParsePack(built.PackBytes, out var parsed, out _));
            Assert.Equal(batchSize, parsed.Count);
            totalPacks++;
            totalEncodedBytes += built.PackBytes.Length;
        }

        sw.Stop();
        Assert.Equal(totalCount, bucketCounts.Sum());
        var metrics = new
        {
            totalCount,
            batchSize,
            totalPacks,
            totalEncodedBytes,
            bucketCount,
            minBucketItems = bucketCounts.Min(),
            maxBucketItems = bucketCounts.Max(),
            elapsedMs = sw.ElapsedMilliseconds,
            workingSetBytes = Process.GetCurrentProcess().WorkingSet64,
        };
        WriteArtifact("scale-100k-codec-index.json", metrics);
    }

    private static void WriteArtifact(string fileName, object data)
    {
        var dir = Path.Combine(GetRepoRoot(), "artifacts", "s4b-content-pack");
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(dir, fileName), json);
    }

    internal static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Shiguang.sln"))
               && !Directory.Exists(Path.Combine(dir.FullName, "docs")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? AppContext.BaseDirectory;
    }
}
