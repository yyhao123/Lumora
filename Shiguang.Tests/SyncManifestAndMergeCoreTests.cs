using System.Text;
using System.Text.Json;
using Shiguang.Core.Sync;

namespace Shiguang.Tests;

/// <summary>
/// B1 manifest integrity (M2/S2), sync-key derivation (freeze
/// 1/S1) and merge-core pure functions (freeze 4/S3/S4).
/// </summary>
public sealed class SyncManifestAndMergeCoreTests
{
    private static byte[] DiaryKey() =>
        Enumerable.Range(0, 32).Select(i => (byte)(i * 7 + 1)).ToArray();

    private static byte[] SyncKey() => SyncKeyDerivation.DeriveSyncKey(DiaryKey());

    private static SyncObjectDescriptor Descriptor(
        string type, string id, string hash, long hlc = 100, string device = "dev-a",
        long seq = 0) => new()
    {
        ObjectType = type,
        ObjectId = id,
        SemanticHash = hash,
        DeviceId = device,
        EditHlc = hlc,
        PublishSeq = seq,
        DisplayUpdatedAt = "2026-12-14T00:00:00.0000000Z",
    };

    private static SyncManifest SampleManifest() => new()
    {
        LibraryId = "library-1",
        Mode = SyncMode.Central,
        KeyFingerprint = SyncKeyDerivation.ComputeKeyFingerprint(SyncKey()),
        ManifestRevision = 1,
        PrevManifestHash = null,
        TombstoneHorizon = 42,
        Descriptors =
        [
            Descriptor(SyncObjectType.Entry, "bbbb", "hash-b"),
            Descriptor(SyncObjectType.Category, "aaaa", "hash-a"),
        ],
        Tombstones =
        [
            new SyncTombstoneRecord
            {
                ObjectType = SyncObjectType.Entry,
                ObjectId = "dead",
                LastHash = "hash-dead",
                DeletedHlc = 90,
                DeviceId = "dev-a",
            },
        ],
        Conflicts =
        [
            new SyncConflictRecord
            {
                ObjectType = SyncObjectType.Entry,
                ObjectId = "bbbb",
                WinnerHash = "hash-b",
                LoserHash = "hash-loser",
                LoserDeviceId = "dev-b",
                LoserTitle = "标题",
                DetectedHlc = 110,
            },
        ],
        ResolvedConflicts =
        [
            new SyncResolvedConflictKey
            {
                ObjectType = SyncObjectType.Entry,
                ObjectId = "cccc",
                WinnerHash = "hash-w",
                LoserHash = "hash-l",
            },
        ],
    };

    [Fact]
    public void Manifest_SealVerifyRoundTrip_CanonicalBytesStable()
    {
        var syncKey = SyncKey();
        var sealedManifest = SyncManifestCodec.Seal(SampleManifest(), syncKey);
        var bytes = SyncManifestCodec.Serialize(sealedManifest);

        var parsed = SyncManifestCodec.Deserialize(bytes);
        Assert.True(SyncManifestCodec.VerifyHmac(parsed, syncKey));
        // Re-serializing the parsed form reproduces the file
        // byte-for-byte (canonical ordering is a fixed point).
        Assert.Equal(bytes, SyncManifestCodec.Serialize(parsed));
        Assert.Equal(2, parsed.Descriptors.Count);
        Assert.Single(parsed.Tombstones);
        Assert.Single(parsed.Conflicts);
        Assert.Single(parsed.ResolvedConflicts);
        Assert.Equal(42, parsed.TombstoneHorizon);
    }

    [Fact]
    public void Manifest_WireForm_UsesFrozenFieldOrderAndShortKeys()
    {
        var sealedManifest = SyncManifestCodec.Seal(SampleManifest(), SyncKey());
        var wire = Encoding.UTF8.GetString(SyncManifestCodec.Serialize(sealedManifest));

        // Top-level fixed order (S2).
        var order = new[]
        {
            "\"schemaVersion\"", "\"libraryId\"", "\"mode\"", "\"keyFingerprint\"",
            "\"manifestRevision\"", "\"prevManifestHash\"", "\"tombstoneHorizon\"",
            "\"keyMaterial\"", "\"descriptors\"", "\"tombstones\"", "\"conflicts\"",
            "\"resolvedConflicts\"", "\"ext\"", "\"hmac\"",
        };
        var positions = order.Select(field => wire.IndexOf(field, StringComparison.Ordinal)).ToArray();
        Assert.All(positions, position => Assert.True(position >= 0));
        Assert.Equal(positions.OrderBy(p => p).ToArray(), positions);

        // Descriptor short keys (S2) and (t,id) sort: category before entry.
        Assert.Contains("\"t\":\"category\"", wire);
        Assert.True(
            wire.IndexOf("\"t\":\"category\"", StringComparison.Ordinal)
            < wire.IndexOf("\"t\":\"entry\"", StringComparison.Ordinal));
        Assert.Contains("\"hlc\":100", wire);
        Assert.Contains("\"disp\":", wire);
    }

    [Fact]
    public void Manifest_TamperedDescriptor_FailsHmac()
    {
        var syncKey = SyncKey();
        var bytes = SyncManifestCodec.Serialize(
            SyncManifestCodec.Seal(SampleManifest(), syncKey));
        var tampered = Encoding.UTF8.GetString(bytes)
            .Replace("hash-b", "hash-x", StringComparison.Ordinal);

        var parsed = SyncManifestCodec.Deserialize(Encoding.UTF8.GetBytes(tampered));
        Assert.False(SyncManifestCodec.VerifyHmac(parsed, syncKey));

        var validation = SyncManifestValidator.Validate(
            parsed, Encoding.UTF8.GetBytes(tampered), syncKey, watermark: null);
        Assert.Equal(ManifestAcceptance.RejectedHmacMismatch, validation.Acceptance);
        Assert.False(validation.CanMerge);
    }

    [Fact]
    public void Manifest_UnknownTopLevelField_MovesToExtAndIsPreserved()
    {
        var syncKey = SyncKey();
        // A newer client wrote a field this build does not know.
        var wire = """
            {"schemaVersion":1,"libraryId":"library-1","mode":"central",
             "keyFingerprint":"fp","manifestRevision":1,"prevManifestHash":null,
             "tombstoneHorizon":0,"keyMaterial":null,"descriptors":[],
             "tombstones":[],"conflicts":[],"resolvedConflicts":[],
             "ext":{"knownExt":1},"futureField":{"nested":[1,2,3]},"hmac":""}
            """;
        var parsed = SyncManifestCodec.Deserialize(Encoding.UTF8.GetBytes(wire));
        Assert.True(parsed.Extension.ContainsKey("futureField"));
        Assert.True(parsed.Extension.ContainsKey("knownExt"));

        // Rewrite: the unknown field survives inside ext and
        // participates in the HMAC (S2 — never dropped).
        var resealed = SyncManifestCodec.Seal(parsed, syncKey);
        var rewritten = SyncManifestCodec.Serialize(resealed);
        var reparsed = SyncManifestCodec.Deserialize(rewritten);
        Assert.True(SyncManifestCodec.VerifyHmac(reparsed, syncKey));
        Assert.Equal(
            """{"nested":[1,2,3]}""",
            reparsed.Extension["futureField"].GetRawText());
        Assert.Contains("\"futureField\"", Encoding.UTF8.GetString(rewritten));
    }

    [Fact]
    public void Manifest_ShardFields_WrittenOnlyForShards()
    {
        var syncKey = SyncKey();
        var shard = SyncManifestCodec.Seal(
            SampleManifest() with
            {
                Mode = SyncMode.Sharded,
                ShardDeviceId = "dev-a",
                Retired = true,
            },
            syncKey);
        var wire = Encoding.UTF8.GetString(SyncManifestCodec.Serialize(shard));
        Assert.Contains("\"shardDeviceId\":\"dev-a\"", wire);
        Assert.Contains("\"retired\":true", wire);

        var parsed = SyncManifestCodec.Deserialize(Encoding.UTF8.GetBytes(wire));
        Assert.Equal("dev-a", parsed.ShardDeviceId);
        Assert.True(parsed.Retired);
        Assert.True(SyncManifestCodec.VerifyHmac(parsed, syncKey));

        var centralWire = Encoding.UTF8.GetString(SyncManifestCodec.Serialize(
            SyncManifestCodec.Seal(SampleManifest(), syncKey)));
        Assert.DoesNotContain("shardDeviceId", centralWire);
    }

    [Fact]
    public void Validator_RollbackForkChainAndUnknownSchema()
    {
        var syncKey = SyncKey();
        var rev1 = SyncManifestCodec.Seal(SampleManifest(), syncKey);
        var rev1Bytes = SyncManifestCodec.Serialize(rev1);
        var rev1Hash = SyncKeyDerivation.Sha256Hex(rev1Bytes);
        var watermark = new ManifestWatermark(1, rev1Hash);

        // Same revision, same bytes: idempotent re-read.
        Assert.Equal(
            ManifestAcceptance.Accepted,
            SyncManifestValidator.Validate(rev1, rev1Bytes, syncKey, watermark).Acceptance);

        var rev2 = SyncManifestCodec.Seal(
            SampleManifest() with { ManifestRevision = 2, PrevManifestHash = rev1Hash },
            syncKey);
        var rev2Bytes = SyncManifestCodec.Serialize(rev2);
        Assert.Equal(
            ManifestAcceptance.Accepted,
            SyncManifestValidator.Validate(rev2, rev2Bytes, syncKey, watermark).Acceptance);

        // Replay of revision 1 after revision 2 was accepted.
        var watermark2 = new ManifestWatermark(2, SyncKeyDerivation.Sha256Hex(rev2Bytes));
        Assert.Equal(
            ManifestAcceptance.RejectedRollback,
            SyncManifestValidator.Validate(rev1, rev1Bytes, syncKey, watermark2).Acceptance);

        // Same revision, different bytes: fork.
        var fork = SyncManifestCodec.Seal(
            SampleManifest() with { ManifestRevision = 2, PrevManifestHash = rev1Hash, TombstoneHorizon = 99 },
            syncKey);
        Assert.Equal(
            ManifestAcceptance.RejectedRollback,
            SyncManifestValidator.Validate(
                fork, SyncManifestCodec.Serialize(fork), syncKey, watermark2).Acceptance);

        // Broken prev-hash chain.
        var brokenChain = SyncManifestCodec.Seal(
            SampleManifest() with { ManifestRevision = 2, PrevManifestHash = "0" },
            syncKey);
        Assert.Equal(
            ManifestAcceptance.RejectedChainMismatch,
            SyncManifestValidator.Validate(
                brokenChain, SyncManifestCodec.Serialize(brokenChain), syncKey, watermark)
                .Acceptance);

        // Unknown schema: readable, never writable (M2).
        var future = SyncManifestCodec.Seal(
            SampleManifest() with
            {
                SchemaVersion = SyncManifest.MaxSupportedSchemaVersion + 1,
            },
            syncKey);
        var futureResult = SyncManifestValidator.Validate(
            future, SyncManifestCodec.Serialize(future), syncKey, watermark: null);
        Assert.Equal(ManifestAcceptance.AcceptedReadOnlyUnknownSchema, futureResult.Acceptance);
        Assert.True(futureResult.CanMerge);
        Assert.False(futureResult.CanWrite);

        // Malformed: revision 0.
        var malformed = SyncManifestCodec.Seal(
            SampleManifest() with { ManifestRevision = 0 }, syncKey);
        Assert.Equal(
            ManifestAcceptance.RejectedMalformed,
            SyncManifestValidator.Validate(
                malformed, SyncManifestCodec.Serialize(malformed), syncKey, null).Acceptance);
    }

    [Fact]
    public void Validator_LibraryConsistencyCrossCheck()
    {
        var manifest = SampleManifest();
        var marker = new SyncLibraryMarker
        {
            LibraryId = manifest.LibraryId,
            KeyFingerprint = manifest.KeyFingerprint,
            Mode = manifest.Mode,
        };
        Assert.True(SyncManifestValidator.IsConsistentWithLibrary(manifest, marker));
        Assert.False(SyncManifestValidator.IsConsistentWithLibrary(
            manifest, marker with { LibraryId = "other" }));
        Assert.False(SyncManifestValidator.IsConsistentWithLibrary(
            manifest, marker,
            new SyncServerBinding("fp", "other-library", null, null)));
    }

    [Fact]
    public void SyncKeyDerivation_EncodingsAndLabelSeparation()
    {
        var syncKey = SyncKey();
        Assert.Equal(32, syncKey.Length);
        Assert.Equal(syncKey, SyncKeyDerivation.DeriveSyncKey(DiaryKey()));

        var fingerprint = SyncKeyDerivation.ComputeKeyFingerprint(syncKey);
        Assert.Equal(22, fingerprint.Length); // 16 bytes base64url, no padding (S1)
        Assert.DoesNotContain("=", fingerprint);
        Assert.Equal(16, SyncKeyDerivation.Base64UrlDecode(fingerprint).Length);

        var payload = "payload"u8.ToArray();
        var entryHash = SyncKeyDerivation.ComputeSemanticHash(
            syncKey, SyncKeyDerivation.EntryLabel, payload);
        Assert.Equal(43, entryHash.Length); // 32 bytes base64url, no padding
        Assert.DoesNotContain("=", entryHash);
        Assert.NotEqual(
            entryHash,
            SyncKeyDerivation.ComputeSemanticHash(
                syncKey, SyncKeyDerivation.TemplateLabel, payload));
        Assert.NotEqual(
            entryHash,
            SyncKeyDerivation.ComputeSemanticHash(
                syncKey, SyncKeyDerivation.BookLabel, payload));

        // A different Diary Key yields a different fingerprint:
        // the join flow's same-key判定 (freeze 3).
        var otherKey = SyncKeyDerivation.DeriveSyncKey(new byte[32]);
        Assert.NotEqual(fingerprint, SyncKeyDerivation.ComputeKeyFingerprint(otherKey));
    }

    [Fact]
    public void CanonicalPayloadWriter_FrozenByteFormat()
    {
        var bytes = new CanonicalPayloadWriter()
            .StringField("title", "hi")
            .NullField("categoryId")
            .BoolField("isPinned", true)
            .Int64Field("sortOrder", 1)
            .ToArray();

        var expected = new List<byte>();
        expected.AddRange("title"u8.ToArray());
        expected.Add(0);
        expected.AddRange([0, 0, 0, 2]);
        expected.AddRange("hi"u8.ToArray());
        expected.AddRange("categoryId"u8.ToArray());
        expected.Add(0);
        expected.AddRange([0xFF, 0xFF, 0xFF, 0xFF]); // null = -1
        expected.AddRange("isPinned"u8.ToArray());
        expected.Add(0);
        expected.AddRange([0, 0, 0, 1, 1]);
        expected.AddRange("sortOrder"u8.ToArray());
        expected.Add(0);
        expected.AddRange([0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 1]);
        Assert.Equal(expected.ToArray(), bytes);

        // Empty string and null are distinct encodings (freeze 1).
        var empty = new CanonicalPayloadWriter().StringField("title", "").ToArray();
        var nullField = new CanonicalPayloadWriter().NullField("title").ToArray();
        Assert.NotEqual(empty, nullField);
    }

    [Theory]
    [InlineData("b", "b", "b", MergeClassification.NoChange)]
    [InlineData("l", "b", "b", MergeClassification.FastForwardPush)]
    [InlineData("b", "b", "r", MergeClassification.FastForwardPull)]
    [InlineData("x", "b", "x", MergeClassification.ConvergedBothChanged)]
    [InlineData("l", "b", "r", MergeClassification.Conflict)]
    [InlineData(null, null, "r", MergeClassification.FastForwardPull)]
    [InlineData("l", null, null, MergeClassification.FastForwardPush)]
    [InlineData(null, null, null, MergeClassification.NoChange)]
    public void MergeCore_ThreeWayClassification(
        string? local, string? baseline, string? remote, MergeClassification expected) =>
        Assert.Equal(expected, SyncMergeCore.Classify(local, baseline, remote));

    [Fact]
    public void MergeCore_PublishOrderIsArrivalIndependent()
    {
        // Later publish wins even when it was edited earlier:
        // edit HLC no longer adjudicates.
        var editedLaterPublishedFirst = Descriptor(
            SyncObjectType.Entry, "id", "hash-a", hlc: 999, device: "dev-b", seq: 5);
        var editedEarlierPublishedLater = Descriptor(
            SyncObjectType.Entry, "id", "hash-b", hlc: 100, device: "dev-a", seq: 6);
        Assert.Same(editedEarlierPublishedLater,
            SyncMergeCore.Winner(editedLaterPublishedFirst, editedEarlierPublishedLater));
        Assert.Same(editedEarlierPublishedLater,
            SyncMergeCore.Winner(editedEarlierPublishedLater, editedLaterPublishedFirst));

        // Concurrent first publishes share a seq: deviceId
        // ordinal, then hash ordinal, deterministically.
        var devA = Descriptor(SyncObjectType.Entry, "id", "hash-z", device: "dev-a", seq: 7);
        var devB = Descriptor(SyncObjectType.Entry, "id", "hash-a", device: "dev-b", seq: 7);
        Assert.Same(devB, SyncMergeCore.Winner(devA, devB));
        Assert.Same(devB, SyncMergeCore.Winner(devB, devA));
        var hashA = Descriptor(SyncObjectType.Entry, "id", "hash-a", device: "dev-a", seq: 7);
        var hashB = Descriptor(SyncObjectType.Entry, "id", "hash-b", device: "dev-a", seq: 7);
        Assert.Same(hashB, SyncMergeCore.Winner(hashA, hashB));
    }

    [Fact]
    public void MergeCore_TombstoneTerminalAndCategoryForce()
    {
        var categoryId = Guid.NewGuid();
        var tombstones = new[]
        {
            new SyncTombstoneRecord
            {
                ObjectType = SyncObjectType.Category,
                ObjectId = categoryId.ToString("D").ToLowerInvariant(),
                DeletedHlc = 10,
                DeviceId = "dev-a",
            },
            new SyncTombstoneRecord
            {
                ObjectType = SyncObjectType.Entry,
                ObjectId = "gone",
                DeletedHlc = 10,
                DeviceId = "dev-a",
            },
        };

        Assert.True(SyncMergeCore.IsTerminallyDeleted(
            SyncObjectType.Entry, "gone", tombstones));
        Assert.False(SyncMergeCore.IsTerminallyDeleted(
            SyncObjectType.Entry, "alive", tombstones));
        // Category tombstone forces CategoryId null (S3/M9).
        Assert.Null(SyncMergeCore.EffectiveCategoryId(categoryId, tombstones));
        var other = Guid.NewGuid();
        Assert.Equal(other, SyncMergeCore.EffectiveCategoryId(other, tombstones));
        Assert.Null(SyncMergeCore.EffectiveCategoryId(null, tombstones));
    }

    [Fact]
    public void HybridLogicalClock_AdvanceAndObserve()
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);
        var first = HybridLogicalClock.Next(0, now);
        Assert.Equal(1_700_000_000_000L << 16, first);

        // Wall clock rollback: still monotonic.
        var rolledBack = HybridLogicalClock.Next(first, now.AddDays(-1));
        Assert.Equal(first + 1, rolledBack);

        // Receive rule: descendant outranks ancestor (S3).
        var observed = HybridLogicalClock.Observe(rolledBack, first + 5000);
        Assert.Equal(first + 5000, observed);
        Assert.True(HybridLogicalClock.Next(observed, now) > first + 5000);
    }

    [Fact]
    public void MergeCore_ShardReductionPicksRemoteAndLosers()
    {
        var baseline = Descriptor(SyncObjectType.Entry, "id", "hash-base", seq: 1);
        var ancestor = Descriptor(SyncObjectType.Entry, "id", "hash-anc", seq: 2)
            with { ParentHash = "hash-base" };
        var winner = Descriptor(SyncObjectType.Entry, "id", "hash-win", device: "dev-b", seq: 4)
            with { ParentHash = "hash-anc" };
        var loser = Descriptor(SyncObjectType.Entry, "id", "hash-lose", device: "dev-c", seq: 3)
            with { ParentHash = "hash-base" };

        var reduction = SyncMergeCore.ReduceCandidates(
            [baseline, ancestor, loser, winner], baselineHash: "hash-base");

        Assert.Same(winner, reduction.Remote);
        // Baseline and ancestor are not losers; the divergent
        // candidate is.
        Assert.Equal([loser], reduction.Losers);
    }

    [Fact]
    public void MergeCore_AncestorLatePublishNeverRollsBackDescendant()
    {
        // Ancestor republished with a huge seq (stale shard
        // rewrite): ancestor elimination runs before publish
        // order, so the descendant still wins.
        var ancestor = Descriptor(SyncObjectType.Entry, "id", "hash-anc", seq: 999);
        var descendant = Descriptor(
                SyncObjectType.Entry, "id", "hash-desc", device: "dev-b", seq: 3)
            with { ParentHash = "hash-anc" };

        var reduction = SyncMergeCore.ReduceCandidates(
            [ancestor, descendant], baselineHash: null);

        Assert.Same(descendant, reduction.Remote);
        Assert.Empty(reduction.Losers);
        Assert.True(SyncMergeCore.IsAncestorOf("hash-anc", descendant));
    }

    [Fact]
    public void MergeCore_SameHashCopiesTakeMaxPublishSeq()
    {
        var low = Descriptor(SyncObjectType.Entry, "id", "hash-x", device: "dev-a", seq: 2);
        var high = Descriptor(SyncObjectType.Entry, "id", "hash-x", device: "dev-b", seq: 9);
        var rival = Descriptor(SyncObjectType.Entry, "id", "hash-y", device: "dev-c", seq: 5);

        var reduction = SyncMergeCore.ReduceCandidates(
            [low, rival, high], baselineHash: null);

        Assert.Same(high, reduction.Remote);
        Assert.Equal([rival], reduction.Losers);
    }

    [Fact]
    public void Manifest_SeqRidesExtensionBag_OldCodecCanonicalStable()
    {
        // MF1: seq must serialize inside the extension bag so
        // a schema-1 client (seq = unknown field, preserved
        // verbatim) recomputes identical canonical bytes,
        // HMAC verifies, and the schema gate — not an
        // integrity error — stops it with an upgrade prompt.
        var syncKey = SyncKey();
        var manifest = SampleManifest() with
        {
            Descriptors =
            [
                Descriptor(SyncObjectType.Entry, "bbbb", "hash-b", seq: 42),
            ],
        };
        var sealedManifest = SyncManifestCodec.Seal(manifest, syncKey);
        var bytes = SyncManifestCodec.Serialize(sealedManifest);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("\"hlc\":100,\"seq\"", text);

        var parsed = SyncManifestCodec.Deserialize(bytes);
        Assert.Equal(42, parsed.Descriptors[0].PublishSeq);
        Assert.True(SyncManifestCodec.VerifyHmac(parsed, syncKey));
        Assert.Equal(bytes, SyncManifestCodec.Serialize(parsed));
    }

    [Fact]
    public void MergeCore_DeliberateRevertBeatsEarlierBranch()
    {
        // MF3: revert version's chain contains the version it
        // reverted; mutual ancestor claims must not eliminate
        // both and hand the win to an earlier-published branch.
        var original = Descriptor(SyncObjectType.Entry, "id", "hash-v2", seq: 5)
            with { ParentHash = "hash-v1" };
        var revert = Descriptor(
                SyncObjectType.Entry, "id", "hash-v1", device: "dev-b", seq: 9)
            with
            {
                ParentHash = "hash-v2",
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["anc"] = JsonSerializer.SerializeToElement(
                        new List<string> { "hash-v2" },
                        SyncJsonContext.Default.ListString),
                },
                PublishSeq = 9,
            };
        var branch = Descriptor(
                SyncObjectType.Entry, "id", "hash-branch", device: "dev-c", seq: 3)
            with { ParentHash = "hash-v0" };

        var reduction = SyncMergeCore.ReduceCandidates(
            [original, branch, revert], baselineHash: null);

        Assert.Same(revert, reduction.Remote);
    }

    [Fact]
    public void MergeCore_KeyMaterialTotalOrder()
    {
        SyncKeyMaterial Material(long generation, string device) => new()
        {
            WrappedKeyGeneration = generation,
            ChangedByDeviceId = device,
            WrappedDiaryKey = "wrapped",
        };

        Assert.True(SyncMergeCore.CompareKeyMaterial(
            Material(2, "dev-a"), Material(1, "dev-z")) > 0);
        Assert.True(SyncMergeCore.CompareKeyMaterial(
            Material(1, "dev-b"), Material(1, "dev-a")) > 0);
        Assert.Equal(0, SyncMergeCore.CompareKeyMaterial(
            Material(1, "dev-a"), Material(1, "dev-a")));
    }

    [Fact]
    public void Manifest_DescriptorPayloadInlineForSmallObjects()
    {
        var syncKey = SyncKey();
        var manifest = SampleManifest() with
        {
            Descriptors =
            [
                Descriptor(SyncObjectType.Setting, "theme", "hash-s") with
                {
                    Payload = JsonDocument.Parse("""{"value":"dark"}""").RootElement.Clone(),
                },
            ],
        };
        var bytes = SyncManifestCodec.Serialize(SyncManifestCodec.Seal(manifest, syncKey));
        var parsed = SyncManifestCodec.Deserialize(bytes);
        Assert.True(SyncManifestCodec.VerifyHmac(parsed, syncKey));
        Assert.Equal(
            "dark",
            parsed.Descriptors[0].Payload!.Value.GetProperty("value").GetString());
    }
}
