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
    /// Diary shards are never plain-deleted (<see cref="CanDelete"/>
    /// stays false); a non-current diary identity can instead be
    /// retired through the adopt-verify-delete flow
    /// (<c>SyncEngine.RetireDiaryShardAsync</c>).
    /// </summary>
    public bool CanRetire => Line == SyncDeviceLine.Diary && !IsCurrent;
}

/// <summary>
/// Manual orphan-device cleanup (2026-12-21 perf pass):
/// reinstalls / factory resets mint fresh identities and the
/// old ones stay on the server forever, re-downloaded and
/// re-merged every round. This inventory lists them; deletion
/// is always an explicit user act, never automatic — an
/// identity that looks orphaned may hold the only copy another
/// device has not pulled yet.
///
/// Deletion boundary, by line:
/// - Diary shards are never plain-deleted here: other devices
///   persist the known-shard set and abort rounds over a
///   missing shard, and the shard is the only place its
///   authored descriptors live. Since 2026-12-22 a non-current
///   diary identity can be retired instead — the engine adopts
///   its winners/tombstones under the current device, verifies
///   the merged view is unchanged without it, publishes a
///   retired record peers prune by, and only then deletes the
///   shard (<c>SyncEngine.RetireDiaryShardAsync</c>). This
///   inventory's <see cref="DeleteAsync"/> still refuses the
///   diary line outright.
/// - Accounting device directories and vault shards are
///   whole-state mirrors: once this device has synced, its own
///   mirror carries the merged state, so deleting an orphan's
///   mirror loses nothing this device knows. The current
///   device's own identity is refused here as well as in UI.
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
    /// Deletes one orphan identity's server files. Refuses the
    /// diary line and the current device's own identity.
    /// </summary>
    public static async Task DeleteAsync(
        IWebDavClient client,
        SyncDeviceLine line,
        string deviceId,
        string? currentDeviceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        if (line == SyncDeviceLine.Diary)
        {
            throw new InvalidOperationException(
                "Diary shards are never deleted (known-shard integrity).");
        }

        if (string.Equals(deviceId, currentDeviceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Refusing to delete the current device's sync identity.");
        }

        if (line == SyncDeviceLine.Vault)
        {
            await DeleteIfPresentAsync(
                client, VaultSyncLayout.ShardPath(deviceId), cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (line != SyncDeviceLine.Accounting || !AccountingSyncEngine.IsDeviceDirectoryName(deviceId)
            || string.IsNullOrWhiteSpace(currentDeviceId)
            || string.Equals(deviceId, currentDeviceId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cannot verify accounting orphan identity.");

        var directory = AccountingSyncLayout.DeviceDirectory(deviceId);
        var entries = await ListOrEmptyAsync(client, directory, cancellationToken).ConfigureAwait(false);
        if (entries.Any(e => !AccountingSyncEngine.IsBucketFileName(e.Name) || e.IsCollection))
            throw new InvalidOperationException("Unexpected files in legacy accounting directory.");
        foreach (var entry in entries)
        {
            await DeleteIfPresentAsync(
                client, $"{directory}/{entry.Name}", cancellationToken)
                .ConfigureAwait(false);
        }

        await DeleteIfPresentAsync(client, directory, cancellationToken)
            .ConfigureAwait(false);
        // The V2 mirror is the same identity's other half:
        // deleting only the buckets would leave the mirror
        // re-merging every round.
        await DeleteIfPresentAsync(
            client, AccountingSyncLayout.MirrorPath(deviceId), cancellationToken)
            .ConfigureAwait(false);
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
        // One identity may have a V1 bucket directory, a V2
        // mirror, or both after migration: list it
        // once, with combined file count and bytes.
        var entries = await ListOrEmptyAsync(
            client, AccountingSyncLayout.DevicesDirectory, cancellationToken)
            .ConfigureAwait(false);
        var deviceEntries = entries
            .Where(e => AccountingSyncEngine.IsDeviceDirectoryName(e.Name))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();
        var mirrors = await ListOrEmptyAsync(
            client, AccountingSyncLayout.V2DevicesDirectory, cancellationToken)
            .ConfigureAwait(false);
        var mirrorByDevice = new Dictionary<string, WebDavResourceEntry>(
            StringComparer.Ordinal);
        foreach (var mirror in mirrors)
        {
            if (!mirror.IsCollection
                && AccountingSyncEngine.MirrorDeviceId(mirror.Name) is { } id)
            {
                mirrorByDevice[id] = mirror;
            }
        }

        var deviceIds = deviceEntries.Select(e => e.Name)
            .Concat(mirrorByDevice.Keys)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        var slots = new SyncDeviceInfo?[deviceIds.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, deviceIds.Count),
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (index, token) =>
            {
                var deviceId = deviceIds[index];
                var buckets = detailed && deviceEntries.Any(e => e.Name == deviceId)
                    ? await ListOrEmptyAsync(
                        client,
                        AccountingSyncLayout.DeviceDirectory(deviceId),
                        token).ConfigureAwait(false)
                    : (IReadOnlyList<WebDavResourceEntry>)[];
                var hasMirror = mirrorByDevice.TryGetValue(deviceId, out var mirror);
                slots[index] = new SyncDeviceInfo(
                    SyncDeviceLine.Accounting, deviceId,
                    deviceId == currentDeviceId, LastActiveUtc: null,
                    FileCount: buckets.Count + (hasMirror ? 1 : 0),
                    TotalBytes: buckets.Sum(b => b.ContentLength ?? 0)
                        + (hasMirror ? mirror!.ContentLength ?? 0 : 0),
                    CanDelete: !string.IsNullOrWhiteSpace(currentDeviceId)
                        && !string.Equals(deviceId, currentDeviceId, StringComparison.OrdinalIgnoreCase));
            }).ConfigureAwait(false);
        return slots.Select(s => s!).ToList();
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
                    CanDelete: deviceId != currentDeviceId);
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

    private static async Task DeleteIfPresentAsync(
        IWebDavClient client, string path, CancellationToken cancellationToken)
    {
        try
        {
            await client.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            // Already gone — deletion goal reached.
        }
    }
}
