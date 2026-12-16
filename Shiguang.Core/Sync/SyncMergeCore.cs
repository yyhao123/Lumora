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
    /// Publish-order adjudication (schema 2, user ruling:
    /// last-sync wins, loser overwritten, no manual conflict
    /// handling): compare (publishSeq numeric, deviceId
    /// ordinal, semanticHash ordinal); the larger wins.
    /// publishSeq is stamped at first publish, so the version
    /// that entered sync later outranks the earlier one
    /// regardless of edit time. A pure function of the two
    /// descriptors — arrival order cannot change the outcome,
    /// any device computes the same winner, and a third
    /// device joining later still converges. Concurrent
    /// first publishes may share a seq; deviceId breaks the
    /// tie deterministically.
    /// </summary>
    public static int CompareVersions(SyncObjectDescriptor left, SyncObjectDescriptor right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var bySeq = left.PublishSeq.CompareTo(right.PublishSeq);
        if (bySeq != 0)
        {
            return bySeq;
        }

        var byDevice = string.CompareOrdinal(left.DeviceId, right.DeviceId);
        return byDevice != 0
            ? byDevice
            : string.CompareOrdinal(left.SemanticHash, right.SemanticHash);
    }

    /// <summary>The publish-order winner of two versions; the loser is overwritten and garbage-collected, never retained.</summary>
    public static SyncObjectDescriptor Winner(SyncObjectDescriptor left, SyncObjectDescriptor right) =>
        CompareVersions(left, right) >= 0 ? left : right;

    /// <summary>
    /// Terminal-tombstone check (S3/M9): when a tombstone exists
    /// for the object's id, no descriptor version — however
    /// large its publishSeq — resurrects it. A concurrent edit
    /// published later is overwritten by the deletion, like
    /// any other losing version.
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
    /// Sharded-mode candidate reduction (S4 + publish order):
    /// descriptors for one object are collected from every
    /// shard's authored set. Same-hash copies collapse to the
    /// largest publishSeq. Ancestors are eliminated first — a
    /// candidate whose hash sits in another candidate's
    /// ancestor chain (parentHash walk plus declared chain)
    /// can never win, however large its seq, so a late
    /// republication of an old ancestor cannot roll back its
    /// descendant. Among the survivors the publish-order
    /// maximum is the remote R; the rest are losers (baseline
    /// excluded — it is an ancestor in effect). Losers are
    /// overwritten and GC'd, never surfaced to the user.
    /// Central mode produces a single candidate and this
    /// reduces to the identity.
    /// </summary>
    public static ShardCandidateReduction ReduceCandidates(
        IReadOnlyList<SyncObjectDescriptor> candidates, string? baselineHash)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0)
        {
            return new ShardCandidateReduction(null, []);
        }

        // Same hash published by several devices: one version,
        // the largest seq it was ever stamped with, and the
        // union of every copy's ancestor knowledge (folding
        // must not lose chain information).
        var distinct = candidates
            .GroupBy(c => c.SemanticHash, StringComparer.Ordinal)
            .Select(g =>
            {
                var copies = g.ToList();
                var best = copies.Aggregate(Winner);
                if (copies.Count == 1)
                {
                    return best;
                }

                var chain = new HashSet<string>(StringComparer.Ordinal);
                foreach (var copy in copies)
                {
                    if (copy.ParentHash is not null
                        && !string.Equals(copy.ParentHash, best.ParentHash,
                            StringComparison.Ordinal))
                    {
                        chain.Add(copy.ParentHash);
                    }

                    foreach (var ancestor in AncestorHashes(copy))
                    {
                        chain.Add(ancestor);
                    }
                }

                chain.Remove(best.SemanticHash);
                if (chain.Count == 0)
                {
                    return best;
                }

                var extension = best.ExtensionData is null
                    ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    : new Dictionary<string, JsonElement>(
                        best.ExtensionData, StringComparer.Ordinal);
                extension[AncestorChainExtensionKey] =
                    JsonSerializer.SerializeToElement(
                        chain.OrderBy(h => h, StringComparer.Ordinal).ToList(),
                        SyncJsonContext.Default.ListString);
                return best with { ExtensionData = extension };
            })
            .ToList();
        var byHash = distinct.ToDictionary(
            c => c.SemanticHash, StringComparer.Ordinal);

        HashSet<string> AncestorSet(SyncObjectDescriptor descriptor)
        {
            var ancestors = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ancestor in AncestorHashes(descriptor))
            {
                ancestors.Add(ancestor);
            }

            var cursor = descriptor;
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

            ancestors.Remove(descriptor.SemanticHash);
            return ancestors;
        }

        var ancestorSets = distinct.ToDictionary(
            c => c.SemanticHash, AncestorSet, StringComparer.Ordinal);
        // Strict ancestor elimination: c is eliminated only
        // when some other candidate descends from c without c
        // also claiming descent from it. A deliberate revert
        // (its chain contains the version it reverted) and
        // that version eliminate each other under the naive
        // rule, letting an earlier-published third branch win
        // over the last-sync revert; cycle members must stay
        // in the publish-order comparison.
        var survivors = distinct
            .Where(c => !distinct.Any(other =>
                !string.Equals(other.SemanticHash, c.SemanticHash, StringComparison.Ordinal)
                && ancestorSets[other.SemanticHash].Contains(c.SemanticHash)
                && !ancestorSets[c.SemanticHash].Contains(other.SemanticHash)))
            .ToList();
        if (survivors.Count == 0)
        {
            // Ancestor cycle (corrupt chains): fall back to the
            // plain publish-order maximum over all candidates.
            survivors = distinct;
        }

        var remote = survivors.Aggregate(Winner);
        var losers = survivors
            .Where(c => !string.Equals(c.SemanticHash, remote.SemanticHash, StringComparison.Ordinal)
                && !string.Equals(c.SemanticHash, baselineHash, StringComparison.Ordinal))
            .ToList();
        return new ShardCandidateReduction(remote, losers);
    }

    /// <summary>
    /// True when <paramref name="hash"/> is a declared ancestor
    /// of <paramref name="descriptor"/> (parent hash or the
    /// stamped ancestor chain). The engine uses this before
    /// stamping a local version: an ancestor republished late
    /// must pull its descendant, not outrank it by seq.
    /// </summary>
    public static bool IsAncestorOf(string? hash, SyncObjectDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return hash is not null
            && !string.Equals(hash, descriptor.SemanticHash, StringComparison.Ordinal)
            && (string.Equals(hash, descriptor.ParentHash, StringComparison.Ordinal)
                || AncestorHashes(descriptor).Contains(hash, StringComparer.Ordinal));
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

/// <summary>Result of <see cref="SyncMergeCore.ReduceCandidates"/>: the remote winner plus overwritten losers.</summary>
public sealed record ShardCandidateReduction(
    SyncObjectDescriptor? Remote,
    IReadOnlyList<SyncObjectDescriptor> Losers);
