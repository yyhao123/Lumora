using System.Globalization;
using System.Text.Json;

namespace Shiguang.Core.Sync;

/// <summary>
/// How far one automatic-retirement candidate has progressed.
/// The three states are deliberately distinct in results and
/// logs: observing an inactive identity, adopting (logically
/// retiring) it, and the file actually being gone are not the
/// same event, and only the last one may be reported as a
/// physical deletion.
/// </summary>
public enum RetirementState
{
    /// <summary>Identified / under observation; nothing adopted yet.</summary>
    Observed,

    /// <summary>
    /// Logically retired: merged state adopted and verified
    /// equivalent without the candidate, retirement record
    /// published. The candidate file itself is still on the
    /// server and still read normally.
    /// </summary>
    Adopted,

    /// <summary>The candidate file is verifiably absent from the server.</summary>
    PhysicallyDeleted,
}

/// <summary>Outcome of one diary shard retirement attempt.</summary>
public sealed record DiaryShardRetirementResult(
    bool Retired,
    int AdoptedDescriptors = 0,
    int AdoptedTombstones = 0,
    string? Detail = null,
    RetirementState State = RetirementState.Observed,
    bool AlreadyAdopted = false,
    bool PhysicalDeletionDeferred = false);

/// <summary>
/// Diary shard retirement (2026-12-22, user-approved): old
/// device identities left by reinstalls / factory resets keep
/// a shard on the server that every round re-downloads and
/// re-merges. Deleting one directly is unsafe twice over —
/// the S4 authored filter means only the shard owner's
/// descriptors/tombstones count, so its current-version
/// entries would vanish for a joining device, and every
/// other device persists the known-shard set and defers
/// rounds over a missing shard.
///
/// The safe order is adopt → verify equivalence → publish the
/// retirement record. Physical deletion is DEFERRED: the
/// transport has no conditional delete (WebDAV DELETE here is
/// unconditional, and the degraded tier ignores preconditions
/// on writes, let alone deletes), so a hash recheck can never
/// close the race — the old device may upload new data after
/// the final recheck and an unconditional DELETE would remove
/// exactly that new write. Until a reliable conditional
/// delete exists, the shard file and its bootstrap directory
/// stay on the server and keep being read and merged like any
/// live shard; logical retirement must not shrink the read
/// scope. The same deferral covers accounting mirrors and
/// vault shards (<see cref="Shiguang.Core.SyncDeviceInventory"/>).
/// Reference-checked cleanup of historical version files and
/// of this device's own superseded snapshot packs is a
/// different mechanism and is unaffected.
/// Triggered automatically by background housekeeping once a
/// shard provably has not written for the policy period (see
/// <see cref="AutoCleanupPolicy"/>); the user is never asked:
/// 1. one successful sync round, so this device holds the
///    merged state;
/// 2. full shard read with HMAC / watermark / library
///    consistency validation of every shard;
/// 3. adoption: every object whose winner the retiring shard
///    authored is republished under this device's authorship
///    with the same semantic hash (content and version files
///    untouched) at a publishSeq past the global maximum, so
///    adjudication cannot flip; its tombstones likewise move
///    under this device (already-horizon-folded ones stay
///    folded); keyMaterial / conflicts / resolvedConflicts /
///    horizon carry the merged union; the retired record is
///    sealed into this shard's ext;
/// 4. equivalence: the merged view simulated without the
///    retiring shard must match the pre-retirement view
///    object for object (winner hash, tombstones, horizon,
///    keyMaterial, conflicts) — any mismatch aborts before
///    deletion, and the adoption alone is harmless;
/// 5. the shard file is left in place (physical deletion
///    deferred, above). Peers keep reading it; the retired
///    record only takes effect if the file later disappears
///    by other means, letting peers prune instead of
///    deferring. A device that revives later simply writes
///    its next revision — the record is scoped to the adopted
///    revision/hash and drops out of the union once the shard
///    is present at a newer revision — and can be adopted
///    again for its new state.
///
/// Interruption is recoverable at every point: a retry
/// re-verifies adoption idempotently (an already-adopted
/// shard whose record matches and whose absence would not
/// change the merged view needs no rewrite). The current
/// device's own shard and a shard that fails validation are
/// refused outright.
/// </summary>
public sealed partial class SyncEngine
{
    public async Task<DiaryShardRetirementResult> RetireDiaryShardAsync(
        string targetDeviceId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDeviceId);
        if (!RetiredShards.IsSafeDeviceId(targetDeviceId))
        {
            return new DiaryShardRetirementResult(false,
                Detail: "设备标识不合法，已拒绝退役。");
        }

        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RetireDiaryShardCoreAsync(targetDeviceId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (SyncIntegrityException ex)
        {
            InvalidateServerAssumptions();
            return new DiaryShardRetirementResult(false, Detail: ex.Message);
        }
        catch (WebDavSyncException ex)
        {
            InvalidateServerAssumptions();
            return new DiaryShardRetirementResult(false, Detail: ex.Message);
        }
        finally
        {
            _roundLock.Release();
        }
    }

    private async Task<DiaryShardRetirementResult> RetireDiaryShardCoreAsync(
        string targetDeviceId, CancellationToken cancellationToken,
        bool alreadySynced = false, string? expectedTargetHash = null)
    {
        var deviceId = await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        if (string.Equals(targetDeviceId, deviceId, StringComparison.Ordinal))
        {
            return new DiaryShardRetirementResult(false,
                Detail: "不能退役本机自己的日记分片。");
        }

        // Step 1: a successful round first — adoption is only
        // sound from the converged merged state, and the round
        // also creates this device's shard if it has none yet.
        // Automatic housekeeping runs immediately after such a
        // round and passes alreadySynced, saving a second full
        // round; the full re-read below still validates every
        // shard before anything is adopted or deleted.
        if (!alreadySynced)
        {
            var round = await SyncRoundWithRetriesAsync(
                SyncTrigger.Manual, progress: null, cancellationToken)
                .ConfigureAwait(false);
            if (round.Outcome is not (SyncOutcome.Completed or SyncOutcome.NoChange))
            {
                return new DiaryShardRetirementResult(false,
                    Detail: $"退役前同步未成功（{round.Outcome}），已中止，未删除任何分片。");
            }
        }

        // Step 2: full read + validation of every shard.
        var marker = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is null || marker.Mode != SyncMode.Sharded)
        {
            return new DiaryShardRetirementResult(false,
                Detail: "当前同步库不是分片模式，没有可退役的日记分片。");
        }

        if (!string.Equals(marker.KeyFingerprint, _session.SyncKeyFingerprint,
                StringComparison.Ordinal)
            || !string.Equals(
                await _store.GetMetaAsync(SyncMetaKeys.LibraryId, cancellationToken)
                    .ConfigureAwait(false),
                marker.LibraryId, StringComparison.Ordinal))
        {
            return new DiaryShardRetirementResult(false,
                Detail: "同步目录与本地绑定不一致，已中止退役。");
        }

        var binding = new SyncServerBinding(
            await _store.GetMetaAsync(
                SyncMetaKeys.ServerBindingFingerprint, cancellationToken)
                .ConfigureAwait(false) ?? "",
            marker.LibraryId, marker.KeyFingerprint, marker.Mode);
        var shardSet = await _shardedTransport.ReadAllAsync(
                deviceId, cancellationToken, bypassCache: true)
            .ConfigureAwait(false);
        var validationFailure = await ValidateShardSetAsync(
            marker, binding, shardSet, cancellationToken).ConfigureAwait(false);
        if (validationFailure is not null)
        {
            return new DiaryShardRetirementResult(false, Detail: validationFailure);
        }

        var target = shardSet.Shards.FirstOrDefault(s =>
            string.Equals(s.Manifest.ShardDeviceId, targetDeviceId,
                StringComparison.Ordinal));
        if (target is null)
        {
            // Already gone (deleted by an older version, or
            // removed outside the protocol). Nothing to adopt
            // and nothing more to delete: the bootstrap
            // directory is a device directory a reviving device
            // rewrites, and a directory DELETE recurses on the
            // server, so it is never deleted here. The local
            // known set is likewise left alone — with a
            // published retired record the sync round's gate
            // prunes it (watermark-checked); without one, the
            // missing shard must keep deferring rounds.
            return new DiaryShardRetirementResult(true,
                Detail: "该日记分片已不存在（已物理删除），无需再退役。",
                State: RetirementState.PhysicallyDeleted);
        }

        if (expectedTargetHash is not null
            && !string.Equals(
                target.FileSha256Hex, expectedTargetHash, StringComparison.Ordinal))
        {
            // Automatic retirement decided from the round
            // snapshot; the target wrote after that snapshot, so
            // the inactivity verdict no longer holds. Abort
            // before adoption — the next housekeeping check
            // re-observes from the new hash.
            return new DiaryShardRetirementResult(false,
                Detail: "待退役分片在判定后又被写入，已中止自动退役，未删除任何分片。");
        }

        if (shardSet.OwnShard is null || shardSet.Merged is null)
        {
            return new DiaryShardRetirementResult(false,
                Detail: "本机分片不存在，已中止退役。");
        }

        var mergedBefore = shardSet.Merged;
        var own = shardSet.OwnShard;

        // Repeatable adoption verification: the shard stays on
        // the server after adoption, so later checks meet it
        // again. If a retired record already covers exactly
        // this revision/hash and the merged view simulated
        // without the shard is still equivalent, adoption is
        // already complete — verify and stop, without
        // republishing descriptors at ever-higher seqs. A
        // shard that wrote past its record (newer revision, or
        // a view that is no longer equivalent without it)
        // falls through to a fresh adoption of its new state.
        var existingRecord = RetiredShards.Union(
                shardSet.Shards.Select(shard => shard.Manifest))
            .FirstOrDefault(e => e.DeviceId == targetDeviceId);
        if (existingRecord is not null
            && existingRecord.Revision == target.Manifest.ManifestRevision
            && string.Equals(
                existingRecord.FileSha256Hex, target.FileSha256Hex,
                StringComparison.Ordinal))
        {
            var withoutTarget = ShardedManifestTransport.MergeShards(
                shardSet.Shards
                    .Where(shard => !string.Equals(
                        shard.Manifest.ShardDeviceId, targetDeviceId,
                        StringComparison.Ordinal))
                    .ToList(),
                shardSet.OwnShard);
            if (withoutTarget is not null
                && MergedViewsEquivalent(mergedBefore, withoutTarget))
            {
                return new DiaryShardRetirementResult(true,
                    Detail: "该日记分片此前已接管并发布退役记录，本次复核等价；"
                            + "物理删除暂缓，分片继续正常读取。",
                    State: RetirementState.Adopted,
                    AlreadyAdopted: true,
                    PhysicalDeletionDeferred: true);
            }
        }

        // Step 3: adoption. Winners authored by the retiring
        // shard are republished as this device's, same hash,
        // seq past the global maximum (ancestor-eliminated
        // candidates included) so no surviving candidate can
        // outrank the adopted copy and flip the winner. Same
        // hash means the version files — and the attachment
        // ciphertext objects their encrypted references name
        // (stage 2) — carry over untouched; this device adopts
        // the object ids into its rows when it applies the
        // entries, so blob GC reference counting follows.
        var publishStamps = await LoadPublishStampsAsync(cancellationToken)
            .ConfigureAwait(false);
        var nextSeq = Math.Max(shardSet.MaxPublishSeq,
            publishStamps.Values.Select(v => v.Seq).DefaultIfEmpty(0).Max());
        var adoptedDescriptors = mergedBefore.Descriptors
            .Where(d => string.Equals(d.DeviceId, targetDeviceId, StringComparison.Ordinal))
            .Select(d => AdoptDescriptor(d, deviceId, ++nextSeq))
            .ToList();
        var adoptedByKey = adoptedDescriptors.ToDictionary(
            d => (d.ObjectType, d.ObjectId));
        var descriptorsToWrite = own.Manifest.Descriptors
            .Where(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)
                        && !adoptedByKey.ContainsKey((d.ObjectType, d.ObjectId)))
            .Concat(adoptedDescriptors)
            .ToList();

        // Tombstones move under this device with their
        // deletion clock intact; ones already folded into the
        // horizon stay folded (the sync round above folds
        // anything past the 90-day retention into the horizon
        // it writes, so horizon coverage is the exact test).
        var horizon = mergedBefore.TombstoneHorizon;
        var adoptedTombstones = mergedBefore.Tombstones
            .Where(t => string.Equals(t.DeviceId, targetDeviceId, StringComparison.Ordinal)
                        && t.DeletedHlc > horizon)
            .Select(t => t with
            {
                DeviceId = deviceId,
                ExtensionData = t.ExtensionData is null
                    ? null
                    : new Dictionary<string, JsonElement>(
                        t.ExtensionData, StringComparer.Ordinal),
            })
            .ToList();
        var adoptedTombstoneKeys = adoptedTombstones
            .Select(t => (t.ObjectType, t.ObjectId)).ToHashSet();
        var tombstonesToWrite = own.Manifest.Tombstones
            .Where(t => string.Equals(t.DeviceId, deviceId, StringComparison.Ordinal)
                        && !adoptedTombstoneKeys.Contains((t.ObjectType, t.ObjectId)))
            .Concat(adoptedTombstones)
            .ToList();

        // The retired record (union of every shard's list plus
        // this retirement) is sealed into the own shard's ext
        // in the same write as the adoption, so peers can
        // prune the moment the file disappears.
        var retiredEntries = RetiredShards.Union(
                shardSet.Shards.Select(s => s.Manifest))
            .Where(e => e.DeviceId != targetDeviceId)
            .Append(new RetiredShardEntry(
                targetDeviceId, target.Manifest.ManifestRevision,
                target.FileSha256Hex))
            .OrderBy(e => e.DeviceId, StringComparer.Ordinal)
            .ToList();
        var extensionToWrite = ShardActivity.WithActivityIfStale(
            RetiredShards.WithEntries(own.Manifest.Extension, retiredEntries),
            Now, out _);

        var written = await WriteManifestAsync(
            marker, own, deviceId, descriptorsToWrite, tombstonesToWrite,
            mergedBefore.Conflicts.ToList(),
            mergedBefore.ResolvedConflicts.ToList(),
            extensionToWrite, horizon, mergedBefore.KeyMaterial,
            cancellationToken,
            ancestorSources: shardSet.Shards
                .SelectMany(shard => shard.Manifest.Descriptors
                    .Where(d => string.Equals(
                        d.DeviceId, shard.Manifest.ShardDeviceId,
                        StringComparison.Ordinal)))
                .ToList())
            .ConfigureAwait(false);
        // WriteOwnShardAsync already read the shard back
        // byte-for-byte; `written` is that verified copy.

        // Step 4: equivalence. Re-read everything, validate,
        // simulate the merged view without the retiring shard,
        // and compare against the pre-retirement view.
        var reread = await _shardedTransport.ReadAllAsync(
                deviceId, cancellationToken, bypassCache: true)
            .ConfigureAwait(false);
        validationFailure = await ValidateShardSetAsync(
            marker, binding, reread, cancellationToken).ConfigureAwait(false);
        if (validationFailure is not null)
        {
            return new DiaryShardRetirementResult(false,
                adoptedDescriptors.Count, adoptedTombstones.Count,
                $"接管后复核失败（{validationFailure}），已中止，未删除分片；接管本身无害，可重试。");
        }

        var targetNow = reread.Shards.FirstOrDefault(s =>
            string.Equals(s.Manifest.ShardDeviceId, targetDeviceId,
                StringComparison.Ordinal));
        if (targetNow is null)
        {
            // Deleted under us after adoption (an older
            // version, or removal outside the protocol): the
            // retired record is already published, so peers
            // prune via the gate. Bootstrap directory and
            // known set are left alone, as above.
            return new DiaryShardRetirementResult(true,
                adoptedDescriptors.Count, adoptedTombstones.Count,
                "接管后该日记分片已不存在（已物理删除）。",
                State: RetirementState.PhysicallyDeleted);
        }

        if (!string.Equals(targetNow.FileSha256Hex, target.FileSha256Hex,
                StringComparison.Ordinal))
        {
            // The retiring device wrote again while we adopted:
            // its new state is not covered by the adoption.
            // Abort; a retry re-adopts from the new state.
            return new DiaryShardRetirementResult(false,
                adoptedDescriptors.Count, adoptedTombstones.Count,
                "待退役设备在接管期间又同步了新内容，已中止，未删除分片；请重试退役。");
        }

        var remaining = reread.Shards
            .Where(s => !string.Equals(
                s.Manifest.ShardDeviceId, targetDeviceId, StringComparison.Ordinal))
            .ToList();
        var simulated = ShardedManifestTransport.MergeShards(
            remaining, reread.OwnShard);
        if (simulated is null
            || !MergedViewsEquivalent(mergedBefore, simulated))
        {
            return new DiaryShardRetirementResult(false,
                adoptedDescriptors.Count, adoptedTombstones.Count,
                "接管后的合并视图与退役前不一致，已中止，未删除分片；接管本身无害，可重试。");
        }

        _ = written;

        // Step 5: physical deletion is deferred. There is no
        // reliable conditional delete, and the equivalence
        // recheck above cannot close the race: the old device
        // may upload new data after it, and an unconditional
        // DELETE of the shard (or a recursive DELETE of its
        // bootstrap directory) would remove that new write.
        // The shard therefore stays and keeps being read and
        // merged; the published retired record only lets peers
        // prune if the file disappears by other means, and a
        // revival writes past the record and is adopted again
        // for its new state. The local known set is not pruned
        // either — the shard is present, so it stays known.
        return new DiaryShardRetirementResult(true,
            adoptedDescriptors.Count, adoptedTombstones.Count,
            "已接管并发布退役记录；无可靠条件删除，物理删除暂缓，"
            + "分片继续正常读取。",
            State: RetirementState.Adopted,
            PhysicalDeletionDeferred: true);
    }

    /// <summary>
    /// Same descriptor, this device as author, fresh publishSeq
    /// in the extension bag. The bag is copied first — the
    /// PublishSeq init accessor mutates it in place, and the
    /// original descriptor must stay untouched for the
    /// equivalence comparison.
    /// </summary>
    private static SyncObjectDescriptor AdoptDescriptor(
        SyncObjectDescriptor descriptor, string deviceId, long publishSeq)
    {
        var extension = descriptor.ExtensionData is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(
                descriptor.ExtensionData, StringComparer.Ordinal);
        extension["seq"] = JsonDocument.Parse(
            publishSeq.ToString(CultureInfo.InvariantCulture)).RootElement.Clone();
        return descriptor with { DeviceId = deviceId, ExtensionData = extension };
    }

    /// <summary>
    /// Object-for-object equivalence of two merged views:
    /// winner hash (+ soft-delete flag) per object, tombstones
    /// ignoring author, horizon, key material, conflict and
    /// resolved-conflict keys. Authorship and publishSeq are
    /// expected to differ — that is the adoption itself.
    /// </summary>
    private static bool MergedViewsEquivalent(SyncManifest before, SyncManifest after)
    {
        var beforeWinners = before.Descriptors.ToDictionary(
            d => (d.ObjectType, d.ObjectId),
            d => (d.SemanticHash, d.Deleted));
        var afterWinners = after.Descriptors.ToDictionary(
            d => (d.ObjectType, d.ObjectId),
            d => (d.SemanticHash, d.Deleted));
        if (beforeWinners.Count != afterWinners.Count
            || beforeWinners.Any(pair =>
                !afterWinners.TryGetValue(pair.Key, out var value)
                || value != pair.Value))
        {
            return false;
        }

        // Tombstones at or below the horizon are already
        // folded into it; a copy stranded in the retiring
        // shard carries no information the horizon does not,
        // so they are excluded on both sides.
        var beforeTombstones = before.Tombstones
            .Where(t => t.DeletedHlc > before.TombstoneHorizon)
            .Select(t => (t.ObjectType, t.ObjectId, t.LastHash, t.DeletedHlc))
            .ToHashSet();
        var afterTombstones = after.Tombstones
            .Where(t => t.DeletedHlc > after.TombstoneHorizon)
            .Select(t => (t.ObjectType, t.ObjectId, t.LastHash, t.DeletedHlc))
            .ToHashSet();
        if (!beforeTombstones.SetEquals(afterTombstones)
            || before.TombstoneHorizon != after.TombstoneHorizon)
        {
            return false;
        }

        var beforeMaterial = before.KeyMaterial is null
            ? null
            : SyncMergeCore.MaterialHash(before.KeyMaterial);
        var afterMaterial = after.KeyMaterial is null
            ? null
            : SyncMergeCore.MaterialHash(after.KeyMaterial);
        return string.Equals(beforeMaterial, afterMaterial, StringComparison.Ordinal)
               && before.Conflicts.Select(c => c.Key).ToHashSet()
                   .SetEquals(after.Conflicts.Select(c => c.Key))
               && before.ResolvedConflicts.ToHashSet()
                   .SetEquals(after.ResolvedConflicts);
    }

    /// <summary>
    /// HMAC / watermark / library-consistency gate over a full
    /// shard read; returns a refusal detail or null when every
    /// shard is sound. A corrupt shard anywhere refuses the
    /// retirement — adopting over an unverifiable merged view
    /// could cement a loss.
    /// </summary>
    private async Task<string?> ValidateShardSetAsync(
        SyncLibraryMarker marker, SyncServerBinding binding, ShardSet shardSet,
        CancellationToken cancellationToken)
    {
        foreach (var shard in shardSet.Shards)
        {
            if (!SyncManifestValidator.IsConsistentWithLibrary(
                    shard.Manifest, marker, binding))
            {
                return "分片与 library.json 不一致，已中止退役。";
            }

            var watermark = await LoadShardWatermarkAsync(
                marker.LibraryId, shard.Manifest.ShardDeviceId!, cancellationToken)
                .ConfigureAwait(false);
            var validation = ValidateManifest(
                shard.Manifest, shard.FileBytes, watermark);
            if (validation == ManifestAcceptance.AcceptedReadOnlyUnknownSchema)
            {
                return "服务端分片 schema 高于本端支持版本，请先升级应用再退役。";
            }

            if (validation is not ManifestAcceptance.Accepted)
            {
                return $"分片完整性校验失败（{validation}），已中止退役，未删除任何分片。";
            }
        }

        return null;
    }
}
