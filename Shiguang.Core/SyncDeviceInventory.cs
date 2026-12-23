using System.Text.Json;
using Shiguang.Core.Accounting;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;

// Lives outside Core/Sync on purpose: the diary sync paths
// keep zero vault participation (B4 gate); this inventory is
// sync-center housekeeping across all three lines.
namespace Shiguang.Core;

/// <summary>Which sync line a server-side device identity belongs to.</summary>
public enum SyncDeviceLine
{
    Diary,
    Accounting,
    Vault,
}

/// <summary>
/// One device identity found on the sync server. Identities are
/// per line (diary / accounting / vault mint their own), so the
/// same physical device appears once per line it synced.
/// <see cref="LastActiveUtc"/> is the newest timestamp the
/// identity's own files declare — approximate by nature.
/// </summary>
public sealed record SyncDeviceInfo(
    SyncDeviceLine Line,
    string DeviceId,
    bool IsCurrent,
    DateTimeOffset? LastActiveUtc,
    int FileCount,
    long TotalBytes,
    bool CanDelete)
{
    /// <summary>
    /// No identity is plain-deleted (<see cref="CanDelete"/>
    /// stays false on every line): there is no reliable
    /// conditional delete, so physically deleting a file the
    /// old device can rewrite would race its next upload. A
    /// non-current diary identity can instead be logically
    /// retired through the adopt-verify flow
    /// (<c>SyncEngine.RetireDiaryShardAsync</c>); accounting
    /// and vault orphans are adopted the same way, with the
    /// file left in place and still read normally.
    /// </summary>
    public bool CanRetire => Line == SyncDeviceLine.Diary && !IsCurrent;
}

/// <summary>
/// Orphan-device inventory + automatic cleanup: reinstalls /
/// factory resets mint fresh identities and the old ones stay
/// on the server forever, re-downloaded and re-merged every
/// round. The sync center lists them read-only; cleanup is
/// background housekeeping under <see cref="AutoCleanupPolicy"/>
/// (user ruling 2026-12-22: never ask the user to retire or
/// delete anything by hand).
///
/// Deletion boundary: physical deletion is deferred on
/// every line. The transport offers no conditional delete,
/// so a signature recheck can never close the race — the old
/// device may upload new data after the final recheck and an
/// unconditional DELETE would remove exactly that write
/// (a directory DELETE additionally recurses server-side
/// over whatever was just uploaded into it). Accounting is
/// V2-only here as everywhere: a pre-V2 tree left on the
/// server is residue — never probed, listed or deleted by
/// the inventory or the background cleanup. Until a
/// reliable conditional delete exists:
/// - Diary shards are logically retired instead — the engine
///   adopts the shard's winners/tombstones under the current
///   device, verifies the merged view is unchanged without
///   it, and publishes a retired record
///   (<c>SyncEngine.RunAutoRetirementHousekeepingAsync</c>);
///   the shard file stays and keeps being read and merged.
/// - Accounting V2 mirrors and vault shards are
///   whole-state mirrors: once this device has
///   merged and published, its own mirror carries the merged
///   state, so the orphan is adopted (logically retired)
///   with its files left in place and still read normally
///   (<see cref="AutoCleanOrphanMirrorsAsync"/>).
/// - This inventory's <see cref="DeleteAsync"/> refuses
///   every line, and the current device's own identity is
///   never a candidate. Logical retirement never shrinks
///   the read scope: when in doubt, the current files keep
///   being read.
/// </summary>
public static class SyncDeviceInventory
{
    public static async Task<IReadOnlyList<SyncDeviceInfo>> ListAsync(
        IWebDavClient client,
        string? currentDiaryDeviceId,
        string? currentAccountingDeviceId,
        string? currentVaultDeviceId,
        CancellationToken cancellationToken = default,
        bool detailed = true)
    {
        ArgumentNullException.ThrowIfNull(client);
        // detailed=false is the once-per-library orphan prompt:
        // directory listings only, no per-shard GETs, so the
        // prompt itself does not spend the budget it protects.
        var devices = new List<SyncDeviceInfo>();
        devices.AddRange(await ListDiaryAsync(
            client, currentDiaryDeviceId, detailed, cancellationToken).ConfigureAwait(false));
        devices.AddRange(await ListAccountingAsync(
            client, currentAccountingDeviceId, detailed, cancellationToken).ConfigureAwait(false));
        devices.AddRange(await ListVaultAsync(
            client, currentVaultDeviceId, detailed, cancellationToken).ConfigureAwait(false));
        return devices;
    }

    /// <summary>
    /// Plain deletion of one orphan identity's server files
    /// is refused on every line: DELETE is unconditional, so
    /// deleting a diary shard, an accounting V2 mirror, or
    /// a vault shard would race the old device's next
    /// upload — new data written after any
    /// final hash recheck would be removed by the delete, and
    /// a device-directory DELETE recurses over files uploaded
    /// into it meanwhile. Orphans are instead adopted
    /// (logically retired) with their files left in place and
    /// still read normally; see
    /// <see cref="AutoCleanOrphanMirrorsAsync"/> and
    /// <c>SyncEngine.RetireDiaryShardAsync</c>. Kept as a
    /// refusing entry point so no caller can reintroduce an
    /// unconditional delete by accident.
    /// </summary>
    public static Task DeleteAsync(
        IWebDavClient client,
        SyncDeviceLine line,
        string deviceId,
        string? currentDeviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        _ = line;
        _ = currentDeviceId;
        _ = cancellationToken;
        throw new InvalidOperationException(
            "Physical deletion of sync device files is deferred: "
            + "no reliable conditional delete exists, so an "
            + "unconditional DELETE could remove data the old "
            + "device uploads after the final recheck. The "
            + "identity is adopted (logically retired) instead "
            + "and its files keep being read normally.");
    }

    /// <summary>Outcome of one automatic orphan-mirror cleanup check.</summary>
    public sealed record OrphanMirrorCleanupResult(
        bool Acted,
        SyncDeviceLine? Line,
        string? AdoptedDeviceId,
        AutoCleanupSkipReason Reason,
        IReadOnlyList<AutoCleanupObservation> AccountingObservations,
        IReadOnlyList<AutoCleanupObservation> VaultObservations,
        string? Detail = null,
        RetirementState State = RetirementState.Observed,
        bool PhysicalDeletionDeferred = false);

    /// <summary>
    /// Automatic accounting/vault orphan-mirror cleanup
    /// (2026-12-22): both lines publish whole-state mirrors, so
    /// once this device has merged every mirror and published
    /// its own, its own mirror carries the merged state and
    /// the orphan can be adopted (logically retired). Physical
    /// deletion is deferred: DELETE is unconditional, so
    /// removing the orphan's V2 mirror or vault shard would
    /// race the old device's next upload — data written
    /// after the final signature recheck would
    /// be deleted, and a device-directory DELETE recurses.
    /// The files stay and keep being read and merged normally,
    /// so a revival's new data merges on the next round. The
    /// same inactivity policy as diary retirement decides
    /// (signature unchanged 30 days, or 7 when the line is
    /// crowded; one action per library per day shared with
    /// diary; budget over half spent skips; smallest active
    /// device executes). Adoption additionally requires the
    /// caller to confirm this device merged and published this
    /// round (<paramref name="accountingMergedAndPublished"/> /
    /// <paramref name="vaultMergedAndPublished"/>) and this
    /// device's own mirror/shard to be present on the server;
    /// the candidate's signature is re-read as the final
    /// recheck, and any change aborts back to observation.
    /// The current device is never a candidate. Observation
    /// tables are returned updated for the caller to persist;
    /// an adopted candidate's observation is pruned so its
    /// next adoption verification runs a policy period later.
    /// </summary>
    public static async Task<OrphanMirrorCleanupResult> AutoCleanOrphanMirrorsAsync(
        IWebDavClient client,
        string? currentAccountingDeviceId,
        string? currentVaultDeviceId,
        IReadOnlyList<AutoCleanupObservation> accountingObservations,
        IReadOnlyList<AutoCleanupObservation> vaultObservations,
        DateTimeOffset now,
        int budgetUsed,
        int budget,
        DateTimeOffset? lastActionAtUtc,
        bool accountingMergedAndPublished,
        bool vaultMergedAndPublished,
        bool? electionOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(accountingObservations);
        ArgumentNullException.ThrowIfNull(vaultObservations);

        // Budget and daily-slot gates run before any listing:
        // deciding must not spend the requests it protects.
        if (budget > 0 && budgetUsed * 2 > budget)
        {
            return new OrphanMirrorCleanupResult(
                false, null, null, AutoCleanupSkipReason.Budget,
                accountingObservations, vaultObservations);
        }

        if (lastActionAtUtc is { } lastAction
            && now - lastAction < AutoCleanupPolicy.DailyInterval)
        {
            return new OrphanMirrorCleanupResult(
                false, null, null, AutoCleanupSkipReason.DailySlotUsed,
                accountingObservations, vaultObservations);
        }

        var accountingIdentities = await AccountingIdentitiesAsync(
            client, cancellationToken).ConfigureAwait(false);
        var vaultIdentities = await VaultIdentitiesAsync(
            client, cancellationToken).ConfigureAwait(false);
        var updatedAccounting = AutoCleanupPolicy.UpdateObservations(
            accountingObservations, accountingIdentities, now);
        var updatedVault = AutoCleanupPolicy.UpdateObservations(
            vaultObservations, vaultIdentities, now);

        OrphanMirrorCleanupResult Skip(
            AutoCleanupSkipReason reason, string? detail = null,
            RetirementState state = RetirementState.Observed) => new(
            false, null, null, reason, updatedAccounting, updatedVault, detail,
            State: state);

        // Accounting first: its mirrors carry activity stamps,
        // so its election is self-contained. Vault shards carry
        // no stamp; the caller passes the diary line's election.
        var attempts = new[]
        {
            (Line: SyncDeviceLine.Accounting,
                Identities: accountingIdentities,
                Observations: updatedAccounting,
                OwnId: currentAccountingDeviceId,
                MergedAndPublished: accountingMergedAndPublished,
                Election: (bool?)null),
            (Line: SyncDeviceLine.Vault,
                Identities: vaultIdentities,
                Observations: updatedVault,
                OwnId: currentVaultDeviceId,
                MergedAndPublished: vaultMergedAndPublished,
                Election: electionOverride),
        };
        AutoCleanupSkipReason lastReason = AutoCleanupSkipReason.NoCandidate;
        foreach (var attempt in attempts)
        {
            if (!attempt.MergedAndPublished
                || string.IsNullOrWhiteSpace(attempt.OwnId)
                || attempt.Identities.All(i => i.DeviceId != attempt.OwnId))
            {
                // Without a merged-and-published round and this
                // device's own mirror on the server, an orphan
                // might hold the only copy of something.
                continue;
            }

            var decision = AutoCleanupPolicy.Decide(
                attempt.Identities, attempt.Observations, attempt.OwnId, now,
                budgetUsed, budget, lastActionAtUtc,
                joiningRound: false, legacyGate: false,
                electionOverride: attempt.Election);
            if (decision.CandidateDeviceId is null)
            {
                lastReason = decision.Reason;
                continue;
            }

            var candidate = attempt.Identities.First(
                i => i.DeviceId == decision.CandidateDeviceId);
            var current = attempt.Line == SyncDeviceLine.Accounting
                ? (await AccountingIdentitiesAsync(client, cancellationToken)
                    .ConfigureAwait(false))
                    .FirstOrDefault(i => i.DeviceId == candidate.DeviceId)
                : (await VaultIdentitiesAsync(client, cancellationToken)
                    .ConfigureAwait(false))
                    .FirstOrDefault(i => i.DeviceId == candidate.DeviceId);
            if (current is null)
            {
                // Gone by other means before adoption: report
                // the physical deletion as such, never as an
                // adoption this check performed.
                return Skip(AutoCleanupSkipReason.NoCandidate,
                    "candidate already gone (physically deleted)",
                    RetirementState.PhysicallyDeleted);
            }

            if (!string.Equals(
                    current.SignatureHash, candidate.SignatureHash,
                    StringComparison.Ordinal))
            {
                return Skip(AutoCleanupSkipReason.NoCandidate,
                    "candidate wrote after the decision; aborted");
            }

            // Adopted (logically retired): this device has
            // merged the candidate and published its own
            // mirror, and the final signature recheck above
            // still matches. Physical deletion is deferred —
            // no reliable conditional delete exists, and the
            // old device may upload new data after that
            // recheck; an unconditional DELETE of the mirror /
            // mirror / vault shard would remove it.
            // The files stay and keep being read normally.
            var prunedAccounting = attempt.Line == SyncDeviceLine.Accounting
                ? updatedAccounting
                    .Where(o => o.DeviceId != candidate.DeviceId).ToList()
                : updatedAccounting;
            var prunedVault = attempt.Line == SyncDeviceLine.Vault
                ? updatedVault
                    .Where(o => o.DeviceId != candidate.DeviceId).ToList()
                : updatedVault;
            return new OrphanMirrorCleanupResult(
                true, attempt.Line, candidate.DeviceId,
                AutoCleanupSkipReason.None, prunedAccounting, prunedVault,
                Detail: "已接管（逻辑退役）；无可靠条件删除，物理删除暂缓，"
                        + "文件继续正常读取。",
                State: RetirementState.Adopted,
                PhysicalDeletionDeferred: true);
        }

        return Skip(lastReason);
    }

    private static async Task<IReadOnlyList<AutoCleanupIdentity>>
        AccountingIdentitiesAsync(
            IWebDavClient client, CancellationToken cancellationToken)
    {
        // V2 mirrors only: a pre-V2 tree on the server is
        // residue and is never probed, so an identity that
        // only exists there is invisible to background
        // cleanup — not observed, not adopted, not deleted.
        var mirrors = (await ListOrEmptyAsync(
                client, AccountingSyncLayout.V2DevicesDirectory, cancellationToken)
                .ConfigureAwait(false))
            .Where(e => !e.IsCollection
                        && AccountingSyncEngine.MirrorDeviceId(e.Name) is not null)
            .DistinctBy(
                e => AccountingSyncEngine.MirrorDeviceId(e.Name),
                StringComparer.Ordinal)
            .OrderBy(
                e => AccountingSyncEngine.MirrorDeviceId(e.Name),
                StringComparer.Ordinal)
            .ToList();
        var identities = new List<AutoCleanupIdentity>(mirrors.Count);
        foreach (var entry in mirrors)
        {
            var deviceId = AccountingSyncEngine.MirrorDeviceId(entry.Name)!;
            string signature;
            DateTimeOffset? authored = null;
            DateTimeOffset? lastSeen = null;
            try
            {
                var got = await client.GetBoundedAsync(
                    AccountingSyncLayout.MirrorPath(deviceId),
                    AccountingSyncLayout.MaxMirrorBytes, cancellationToken)
                    .ConfigureAwait(false);
                signature = "mirror:" + SyncKeyDerivation.Sha256Hex(got.Content);
                try
                {
                    var mirror = JsonSerializer.Deserialize(
                        got.Content,
                        AccountingJsonContext.Default.AccountingMirrorDto);
                    if (mirror is not null
                        && mirror.DeviceId == deviceId
                        && mirror.Records is not null)
                    {
                        lastSeen = mirror.LastSeen;
                        authored = mirror.Records
                            .Select(r => (DateTimeOffset?)r.UpdatedAt)
                            .DefaultIfEmpty(null).Max();
                    }
                }
                catch (JsonException)
                {
                    // Unparseable mirror: signature still
                    // tracks it; activity stays unknown. The
                    // caller's merged-and-published gate
                    // (skipped records block it) keeps an
                    // unreadable mirror from being adopted
                    // over records nobody merged.
                }
            }
            catch (WebDavSyncException ex)
                when (ex.Kind == WebDavErrorKind.NotFound)
            {
                signature = "mirror:gone";
            }

            identities.Add(new AutoCleanupIdentity(
                deviceId,
                SyncKeyDerivation.Sha256Hex(
                    System.Text.Encoding.UTF8.GetBytes(signature)),
                authored,
                HasCapability: lastSeen is not null,
                lastSeen));
        }

        return identities;
    }

    private static async Task<IReadOnlyList<AutoCleanupIdentity>>
        VaultIdentitiesAsync(
            IWebDavClient client, CancellationToken cancellationToken)
    {
        var entries = (await ListOrEmptyAsync(
                client, VaultSyncLayout.ShardsDirectory, cancellationToken)
                .ConfigureAwait(false))
            .Where(e => !e.IsCollection
                        && e.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        var identities = new List<AutoCleanupIdentity>(entries.Count);
        foreach (var entry in entries)
        {
            var deviceId = entry.Name[..^".json".Length];
            string signature;
            DateTimeOffset? authored = null;
            try
            {
                var got = await client.GetAsync(
                    VaultSyncLayout.ShardPath(deviceId), cancellationToken)
                    .ConfigureAwait(false);
                signature = SyncKeyDerivation.Sha256Hex(got.Content);
                try
                {
                    var shard = JsonSerializer.Deserialize(
                        got.Content, VaultSyncJsonContext.Default.VaultShardDto);
                    if (shard is not null && shard.DeviceId == deviceId)
                    {
                        authored = shard.Meta.UpdatedAt;
                    }
                }
                catch (JsonException)
                {
                    // Signature-only identity, like accounting.
                }
            }
            catch (WebDavSyncException ex)
                when (ex.Kind == WebDavErrorKind.NotFound)
            {
                continue;
            }

            identities.Add(new AutoCleanupIdentity(
                deviceId, signature, authored,
                HasCapability: false, LastSeenUtc: null));
        }

        return identities;
    }

    private static async Task<List<SyncDeviceInfo>> ListDiaryAsync(
        IWebDavClient client, string? currentDeviceId, bool detailed,
        CancellationToken cancellationToken)
    {
        var entries = await ListOrEmptyAsync(
            client, SyncLayout.ShardsDirectory, cancellationToken)
            .ConfigureAwait(false);
        var shardEntries = entries
            .Where(e => !e.IsCollection
                        && e.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        var slots = new SyncDeviceInfo?[shardEntries.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, shardEntries.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var entry = shardEntries[index];
                var deviceId = entry.Name[..^".json".Length];
                DateTimeOffset? lastActive = null;
                long bytes = entry.ContentLength ?? 0;
                if (detailed) try
                {
                    var got = await client.GetAsync(
                        $"{SyncLayout.ShardsDirectory}/{entry.Name}", token)
                        .ConfigureAwait(false);
                    bytes = got.Content.Length;
                    var manifest = SyncManifestCodec.Deserialize(got.Content);
                    var maxHlc = manifest.Descriptors
                        .Select(d => d.EditHlc)
                        .Concat(manifest.Tombstones.Select(t => t.DeletedHlc))
                        .DefaultIfEmpty(0).Max();
                    if (maxHlc > 0)
                    {
                        lastActive = DateTimeOffset.FromUnixTimeMilliseconds(
                            HybridLogicalClock.WallMillis(maxHlc));
                    }
                }
                catch (Exception ex) when (ex is WebDavSyncException
                                           or SyncManifestFormatException)
                {
                    // Unreadable shard still lists (identity is
                    // visible); activity stays unknown.
                }

                slots[index] = new SyncDeviceInfo(
                    SyncDeviceLine.Diary, deviceId,
                    deviceId == currentDeviceId, lastActive,
                    FileCount: 1, TotalBytes: bytes, CanDelete: false);
            }).ConfigureAwait(false);
        return slots.Select(s => s!).ToList();
    }

    private static async Task<List<SyncDeviceInfo>> ListAccountingAsync(
        IWebDavClient client, string? currentDeviceId, bool detailed,
        CancellationToken cancellationToken)
    {
        // V2 mirrors only, one file per identity: a pre-V2
        // tree on the server is residue — never probed, so a
        // residue-only identity does not list and a migrated
        // identity lists once with just its mirror. The
        // listing alone carries count and bytes, so detailed
        // and light listings cost the same one request.
        _ = detailed;
        var mirrors = await ListOrEmptyAsync(
            client, AccountingSyncLayout.V2DevicesDirectory, cancellationToken)
            .ConfigureAwait(false);
        return mirrors
            .Where(e => !e.IsCollection
                        && AccountingSyncEngine.MirrorDeviceId(e.Name) is not null)
            .Select(e => (DeviceId: AccountingSyncEngine.MirrorDeviceId(e.Name)!,
                Entry: e))
            .DistinctBy(m => m.DeviceId, StringComparer.Ordinal)
            .OrderBy(m => m.DeviceId, StringComparer.Ordinal)
            .Select(m => new SyncDeviceInfo(
                SyncDeviceLine.Accounting, m.DeviceId,
                m.DeviceId == currentDeviceId, LastActiveUtc: null,
                FileCount: 1,
                TotalBytes: m.Entry.ContentLength ?? 0,
                // Physical deletion deferred on every line
                // (no reliable conditional delete).
                CanDelete: false))
            .ToList();
    }

    private static async Task<List<SyncDeviceInfo>> ListVaultAsync(
        IWebDavClient client, string? currentDeviceId, bool detailed,
        CancellationToken cancellationToken)
    {
        var entries = await ListOrEmptyAsync(
            client, VaultSyncLayout.ShardsDirectory, cancellationToken)
            .ConfigureAwait(false);
        var shardEntries = entries
            .Where(e => !e.IsCollection
                        && e.Name.EndsWith(".json", StringComparison.Ordinal))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        var slots = new SyncDeviceInfo?[shardEntries.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, shardEntries.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var entry = shardEntries[index];
                var deviceId = entry.Name[..^".json".Length];
                DateTimeOffset? lastActive = null;
                long bytes = entry.ContentLength ?? 0;
                if (detailed) try
                {
                    var got = await client.GetAsync(
                        $"{VaultSyncLayout.ShardsDirectory}/{entry.Name}", token)
                        .ConfigureAwait(false);
                    bytes = got.Content.Length;
                    var shard = JsonSerializer.Deserialize(
                        got.Content, VaultSyncJsonContext.Default.VaultShardDto);
                    if (shard is not null)
                    {
                        lastActive = shard.Meta.UpdatedAt;
                    }
                }
                catch (Exception ex) when (ex is WebDavSyncException
                                           or JsonException)
                {
                    // Listed with unknown activity, like diary.
                }

                slots[index] = new SyncDeviceInfo(
                    SyncDeviceLine.Vault, deviceId,
                    deviceId == currentDeviceId, lastActive,
                    FileCount: 1, TotalBytes: bytes,
                    CanDelete: false);
            }).ConfigureAwait(false);
        return slots.Select(s => s!).ToList();
    }

    private static async Task<IReadOnlyList<WebDavResourceEntry>> ListOrEmptyAsync(
        IWebDavClient client, string path, CancellationToken cancellationToken)
    {
        try
        {
            return await client.ListAsync(path, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return [];
        }
    }
}
