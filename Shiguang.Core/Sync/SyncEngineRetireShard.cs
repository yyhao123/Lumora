using System.Globalization;
using System.Text.Json;

namespace Shiguang.Core.Sync;

/// <summary>Outcome of one diary shard retirement attempt.</summary>
public sealed record DiaryShardRetirementResult(
    bool Retired,
    int AdoptedDescriptors = 0,
    int AdoptedTombstones = 0,
    string? Detail = null);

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
/// The safe order is adopt → verify equivalence → delete.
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
/// 5. only then the shard file and its bootstrap snapshot
///    directory are deleted. Other devices prune the id from
///    their known set via the retired list; a device that
///    revives later continues its revision chain from the
///    recorded retirement and can be retired again.
///
/// Interruption is recoverable at every point: before the
/// delete, a retry re-adopts idempotently; after it, the
/// retired record is already published and peers prune on
/// their next round. The current device's own shard and a
/// shard that fails validation are refused outright.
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
        var shardSet = await _shardedTransport.ReadAllAsync(deviceId, cancellationToken)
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
            // Already gone (an earlier attempt deleted it, or
            // another device retired it): clean the snapshot
            // directory and the local known set, then done.
            await DeleteBootstrapDirectoryAsync(targetDeviceId, cancellationToken)
                .ConfigureAwait(false);
            await PruneKnownShardAsync(marker.LibraryId, targetDeviceId, cancellationToken)
                .ConfigureAwait(false);
            return new DiaryShardRetirementResult(true,
                Detail: "该日记分片已不存在，无需再退役。");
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
        var reread = await _shardedTransport.ReadAllAsync(deviceId, cancellationToken)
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
            // Deleted under us after adoption (another device
            // retired it concurrently): the goal is reached.
            await DeleteBootstrapDirectoryAsync(targetDeviceId, cancellationToken)
                .ConfigureAwait(false);
            await PruneKnownShardAsync(marker.LibraryId, targetDeviceId, cancellationToken)
                .ConfigureAwait(false);
            return new DiaryShardRetirementResult(true,
                adoptedDescriptors.Count, adoptedTombstones.Count);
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

        // Step 5: delete the shard file, then its bootstrap
        // snapshot directory. The retired record is already
        // published, so peers prune instead of deferring.
        await DeleteIfPresentAsync(
            SyncLayout.ShardPath(targetDeviceId), cancellationToken)
            .ConfigureAwait(false);
        await DeleteBootstrapDirectoryAsync(targetDeviceId, cancellationToken)
            .ConfigureAwait(false);
        await PruneKnownShardAsync(marker.LibraryId, targetDeviceId, cancellationToken)
            .ConfigureAwait(false);
        return new DiaryShardRetirementResult(true,
            adoptedDescriptors.Count, adoptedTombstones.Count);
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

    private async Task DeleteBootstrapDirectoryAsync(
        string targetDeviceId, CancellationToken cancellationToken)
    {
        var directory = SyncLayout.BootstrapDeviceDirectory(targetDeviceId);
        IReadOnlyList<WebDavResourceEntry> children;
        try
        {
            children = await _client.ListAsync(directory, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return;
        }

        foreach (var child in children)
        {
            if (child.IsCollection
                || child.Name.Contains('/', StringComparison.Ordinal))
            {
                continue; // snapshot dirs are flat; never recurse blindly
            }

            await DeleteIfPresentAsync(
                $"{directory}/{child.Name}", cancellationToken).ConfigureAwait(false);
        }

        await DeleteIfPresentAsync(directory, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteIfPresentAsync(
        string path, CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Already gone — deletion goal reached.
        }
    }

    private async Task PruneKnownShardAsync(
        string libraryId, string targetDeviceId, CancellationToken cancellationToken)
    {
        var raw = await _store.GetMetaAsync(
            SyncMetaKeys.KnownShards(libraryId), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        var known = raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Where(id => id != targetDeviceId)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        await _store.SetMetaAsync(
            SyncMetaKeys.KnownShards(libraryId),
            known.Count == 0 ? null : string.Join(",", known),
            cancellationToken).ConfigureAwait(false);
    }
}
