using System.Text.Json;

namespace Shiguang.Core.Sync;

/// <summary>
/// Hybrid logical clock (sign-off S3, frozen): an int64
/// <c>unixMillis &lt;&lt; 16 | counter-low-16</c>. Local advance is
/// <c>next = max(wallMillis &lt;&lt; 16, lastHlc + 1)</c> so a
/// wall-clock rollback can never move edit order backwards;
/// receiving a remote descriptor/tombstone raises the local
/// watermark to at least its hlc, guaranteeing a descendant
/// version always outranks its ancestor. <c>lastHlc</c> persists
/// in SyncMeta (B2). The hlc is only the "who edited later"
/// heuristic input to the total order — LWW guarantees
/// convergence and no data loss, not true last-editor-wins
/// under clock skew (freeze 4, honest positioning).
/// </summary>
public static class HybridLogicalClock
{
    public static long FromWallClock(DateTimeOffset now) =>
        now.ToUnixTimeMilliseconds() << 16;

    /// <summary>Next local hlc given the persisted watermark.</summary>
    public static long Next(long lastHlc, DateTimeOffset now) =>
        Math.Max(FromWallClock(now), lastHlc + 1);

    /// <summary>Receive rule: fold a remote hlc into the local watermark.</summary>
    public static long Observe(long lastHlc, long remoteHlc) =>
        Math.Max(lastHlc, remoteHlc);

    public static long WallMillis(long hlc) => hlc >> 16;

    public static int Counter(long hlc) => (int)(hlc & 0xFFFF);
}

/// <summary>Three-way comparison outcome for one object (freeze 4).</summary>
public enum MergeClassification
{
    /// <summary>L = B = R: nothing to do.</summary>
    NoChange,

    /// <summary>L ≠ B, R = B: only local moved — push.</summary>
    FastForwardPush,

    /// <summary>L = B, R ≠ B: only remote moved — pull.</summary>
    FastForwardPull,

    /// <summary>L ≠ B, R ≠ B, L = R: both made the same edit — align the baseline, no transfer, no conflict.</summary>
    ConvergedBothChanged,

    /// <summary>L ≠ B, R ≠ B, L ≠ R: a real conflict for the total order to adjudicate.</summary>
    Conflict,
}

/// <summary>
/// The merge core shared by central and sharded modes (plan §四:
/// one implementation, DTOs do not fork). Pure functions only —
/// no I/O, no clock reads — so the convergence argument is
/// unit-testable at the highest density (freeze 4). B1 fixes the
/// interface and the pure adjudication; B2's engine drives it
/// against SyncState and the transport.
///
/// Priority order (S3): a permanent-deletion tombstone for an id
/// is terminal and outranks total-order adjudication; a category
/// tombstone forces referencing entries' CategoryId to null
/// regardless of which entry version wins. Neither is left to
/// implementation choice.
/// </summary>
public static class SyncMergeCore
{
    /// <summary>
    /// Three-way compare of semantic hashes: local L, baseline
    /// B = LastSyncedHash, remote R. Null means "no version"
    /// (never synced / absent) and compares equal only to null.
    /// Soft-delete/restore are ordinary versions and flow through
    /// the same comparison via their hashes.
    /// </summary>
    public static MergeClassification Classify(
        string? localHash, string? baselineHash, string? remoteHash)
    {
        var localChanged = !string.Equals(localHash, baselineHash, StringComparison.Ordinal);
        var remoteChanged = !string.Equals(remoteHash, baselineHash, StringComparison.Ordinal);
        return (localChanged, remoteChanged) switch
        {
            (false, false) => MergeClassification.NoChange,
            (true, false) => MergeClassification.FastForwardPush,
            (false, true) => MergeClassification.FastForwardPull,
            (true, true) when string.Equals(localHash, remoteHash, StringComparison.Ordinal)
                => MergeClassification.ConvergedBothChanged,
            _ => MergeClassification.Conflict,
        };
    }

    /// <summary>
    /// Conflict total order (freeze 4/S3): compare
    /// (editHlc numeric, deviceId ordinal, semanticHash ordinal);
    /// the larger wins. A pure function of the two descriptors —
    /// arrival order cannot change the outcome, any device
    /// computes the same winner, and a third device joining later
    /// still converges.
    /// </summary>
    public static int CompareVersions(SyncObjectDescriptor left, SyncObjectDescriptor right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var byHlc = left.EditHlc.CompareTo(right.EditHlc);
        if (byHlc != 0)
        {
            return byHlc;
        }

        var byDevice = string.CompareOrdinal(left.DeviceId, right.DeviceId);
        return byDevice != 0
            ? byDevice
            : string.CompareOrdinal(left.SemanticHash, right.SemanticHash);
    }

    /// <summary>The total-order winner of two conflicting versions; the loser is retained as a conflict record.</summary>
    public static SyncObjectDescriptor Winner(SyncObjectDescriptor left, SyncObjectDescriptor right) =>
        CompareVersions(left, right) >= 0 ? left : right;

    /// <summary>
    /// Terminal-tombstone check (S3/M9): when a tombstone exists
    /// for the object's id, no descriptor version — however new
    /// its hlc — resurrects it. Concurrent edits survive only as
    /// conflict records the user can save-as-new under a fresh id.
    /// </summary>
    public static bool IsTerminallyDeleted(
        string objectType, string objectId, IEnumerable<SyncTombstoneRecord> tombstones)
    {
        ArgumentNullException.ThrowIfNull(tombstones);
        return tombstones.Any(t =>
            string.Equals(t.ObjectType, objectType, StringComparison.Ordinal)
            && string.Equals(t.ObjectId, objectId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Category-tombstone force (S3/M9): an entry referencing a
    /// tombstoned category applies with CategoryId = null
    /// whichever entry version wins, so a category cannot be
    /// resurrected through a conflicting entry edit.
    /// </summary>
    public static Guid? EffectiveCategoryId(
        Guid? entryCategoryId, IEnumerable<SyncTombstoneRecord> tombstones)
    {
        ArgumentNullException.ThrowIfNull(tombstones);
        if (entryCategoryId is not { } categoryId)
        {
            return null;
        }

        return IsTerminallyDeleted(
            SyncObjectType.Category,
            categoryId.ToString("D").ToLowerInvariant(),
            tombstones)
            ? null
            : categoryId;
    }

    /// <summary>Descriptor extension key carrying the ancestor hash chain (S4 supplement, M1 review).</summary>
    public const string AncestorChainExtensionKey = "anc";

    /// <summary>
    /// Ancestor hashes a descriptor declares in its extension
    /// bag. The single-hop parentHash is not enough to tell an
    /// ancestor from a concurrent loser once intermediate
    /// versions leave the candidate set (each shard keeps only
    /// its author's latest): A writes v1, B pulls and edits
    /// twice, B's shard holds only v3 — v1 must read as v3's
    /// ancestor, not a conflict loser, including for a third
    /// device joining fresh. Writers stamp the chain they know
    /// (baseline + parent + their chains, bounded); readers
    /// union it with the parentHash walk.
    /// </summary>
    public static IReadOnlyList<string> AncestorHashes(SyncObjectDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.ExtensionData is null
            || !descriptor.ExtensionData.TryGetValue(
                AncestorChainExtensionKey, out var element)
            || element.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return element.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!)
            .ToList();
    }

    /// <summary>
    /// Sharded-mode candidate reduction (S4): descriptors for one
    /// object are collected from every shard's authored set; the
    /// remote R entering the three-way compare is the total-order
    /// maximum, and every other candidate that is neither the
    /// baseline nor an ancestor of R (parentHash chain plus the
    /// declared ancestor chain) is a conflict loser. Central
    /// mode produces a single candidate and this reduces to the
    /// identity.
    /// </summary>
    public static ShardCandidateReduction ReduceCandidates(
        IReadOnlyList<SyncObjectDescriptor> candidates, string? baselineHash)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return new ShardCandidateReduction(null, []);
        }

        var remote = candidates.Aggregate(Winner);
        var ancestors = new HashSet<string>(StringComparer.Ordinal);
        var byHash = candidates
            .GroupBy(c => c.SemanticHash, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        // Declared ancestor chain of the winner, plus the
        // parentHash walk through whatever candidates remain.
        foreach (var ancestor in AncestorHashes(remote))
        {
            ancestors.Add(ancestor);
        }

        var cursor = remote;
        while (cursor.ParentHash is { } parent && ancestors.Add(parent))
        {
            if (!byHash.TryGetValue(parent, out var parentDescriptor))
            {
                break;
            }

            foreach (var ancestor in AncestorHashes(parentDescriptor))
            {
                ancestors.Add(ancestor);
            }

            cursor = parentDescriptor;
        }

        var losers = candidates
            .Where(c => !string.Equals(c.SemanticHash, remote.SemanticHash, StringComparison.Ordinal)
                && !string.Equals(c.SemanticHash, baselineHash, StringComparison.Ordinal)
                && !ancestors.Contains(c.SemanticHash))
            .ToList();
        return new ShardCandidateReduction(remote, losers);
    }

    /// <summary>
    /// Key-material total order (freeze 3/S4): concurrent password
    /// changes at the same generation resolve by
    /// (generation, changedByDeviceId ordinal, material hash
    /// ordinal); the material hash is SHA-256 hex of the
    /// material's canonical JSON. The losing material is never
    /// auto-adjudicated into use — it surfaces as a conflict
    /// prompt (B3); this order only picks which copy is carried
    /// forward in the manifest (S5).
    /// </summary>
    public static int CompareKeyMaterial(SyncKeyMaterial left, SyncKeyMaterial right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var byGeneration = left.WrappedKeyGeneration.CompareTo(right.WrappedKeyGeneration);
        if (byGeneration != 0)
        {
            return byGeneration;
        }

        var byDevice = string.CompareOrdinal(left.ChangedByDeviceId, right.ChangedByDeviceId);
        return byDevice != 0
            ? byDevice
            : string.CompareOrdinal(MaterialHash(left), MaterialHash(right));
    }

    public static string MaterialHash(SyncKeyMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);
        // Nested extension bag sorted exactly as the manifest
        // codec sorts it (B1 review S4): two devices holding the
        // same material with differently-ordered unknown fields
        // must compute the same material hash, or the
        // same-generation total order could fork across devices.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            SyncManifestCodec.SortedExtensionCopy(material),
            SyncJsonContext.Default.SyncKeyMaterial);
        return SyncKeyDerivation.Sha256Hex(bytes);
    }
}

/// <summary>Result of <see cref="SyncMergeCore.ReduceCandidates"/>: the remote winner plus conflict losers.</summary>
public sealed record ShardCandidateReduction(
    SyncObjectDescriptor? Remote,
    IReadOnlyList<SyncObjectDescriptor> Losers);
