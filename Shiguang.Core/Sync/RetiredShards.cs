using System.Globalization;
using System.Text.Json;

namespace Shiguang.Core.Sync;

/// <summary>
/// One diary shard retirement record, sealed inside the
/// retiring device's own shard extension bag (HMAC-covered,
/// preserved verbatim by older clients) under
/// <c>retiredShards</c>. The revision + file hash scope the
/// record to the exact shard file that was adopted and
/// deleted: if that device later revives and writes a newer
/// revision, the record is stale and must neither prune the
/// known-shard gate nor block the revival — the revived
/// device instead continues its revision chain from
/// (<see cref="Revision"/>, <see cref="FileSha256Hex"/>).
/// </summary>
public sealed record RetiredShardEntry(
    string DeviceId, long Revision, string FileSha256Hex);

/// <summary>
/// Codec + union logic for the retired-shard list carried in
/// shard <c>ext</c> (diary shard retirement, 2026-12-22).
/// Wire form is an array of <c>"deviceId@revision@sha256hex"</c>
/// strings — plain JSON in the existing extension bag, so the
/// manifest schema stays 2 and older clients keep verifying
/// HMAC and preserving the field; they simply do not know how
/// to prune a missing known shard (the retirement UI warns
/// that other devices must upgrade first). Every device
/// unions the lists of all shards it reads and carries the
/// union forward in its own shard, so the record survives
/// the retiring device itself being retired later.
/// </summary>
public static class RetiredShards
{
    public const string ExtensionKey = "retiredShards";

    /// <summary>Parses one shard's list; malformed entries are ignored, never fatal.</summary>
    public static IReadOnlyList<RetiredShardEntry> Parse(SyncManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.Extension.TryGetValue(ExtensionKey, out var element)
            || element.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var entries = new List<RetiredShardEntry>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String
                || item.GetString() is not { } raw)
            {
                continue;
            }

            var parts = raw.Split('@');
            if (parts.Length != 3
                || !IsSafeDeviceId(parts[0])
                || !long.TryParse(parts[1], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var revision)
                || revision < 1
                || parts[2].Length != 64
                || !parts[2].All(Uri.IsHexDigit))
            {
                continue;
            }

            entries.Add(new RetiredShardEntry(
                parts[0], revision, parts[2].ToLowerInvariant()));
        }

        return entries;
    }

    /// <summary>
    /// Union over every shard read this round, newest record
    /// per device. A record is dropped when the shard it names
    /// is present again at a newer revision (the device
    /// revived and out-wrote its retirement); a present shard
    /// at or below the recorded revision keeps the record —
    /// retirement is still in flight or the file is about to
    /// be deleted.
    /// </summary>
    public static IReadOnlyList<RetiredShardEntry> Union(
        IEnumerable<SyncManifest> shards)
    {
        ArgumentNullException.ThrowIfNull(shards);
        var list = shards.ToList();
        var presentRevision = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var shard in list)
        {
            if (shard.ShardDeviceId is { } id)
            {
                presentRevision[id] = Math.Max(
                    presentRevision.GetValueOrDefault(id), shard.ManifestRevision);
            }
        }

        var byDevice = new Dictionary<string, RetiredShardEntry>(StringComparer.Ordinal);
        foreach (var entry in list.SelectMany(Parse))
        {
            if (presentRevision.TryGetValue(entry.DeviceId, out var present)
                && present > entry.Revision)
            {
                continue; // revived past its retirement
            }

            if (!byDevice.TryGetValue(entry.DeviceId, out var existing)
                || entry.Revision > existing.Revision)
            {
                byDevice[entry.DeviceId] = entry;
            }
        }

        return byDevice.Values
            .OrderBy(e => e.DeviceId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Returns a copy of <paramref name="extension"/> carrying
    /// exactly <paramref name="entries"/> (key removed when
    /// empty). Other extension fields ride along untouched.
    /// </summary>
    public static Dictionary<string, JsonElement> WithEntries(
        IReadOnlyDictionary<string, JsonElement> extension,
        IReadOnlyList<RetiredShardEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(extension);
        ArgumentNullException.ThrowIfNull(entries);
        var copy = new Dictionary<string, JsonElement>(extension, StringComparer.Ordinal);
        if (entries.Count == 0)
        {
            copy.Remove(ExtensionKey);
            return copy;
        }

        var wire = entries
            .OrderBy(e => e.DeviceId, StringComparer.Ordinal)
            .Select(e => string.Create(
                CultureInfo.InvariantCulture,
                $"{e.DeviceId}@{e.Revision}@{e.FileSha256Hex}"))
            .ToList();
        copy[ExtensionKey] = JsonSerializer.SerializeToElement(
            wire, SyncJsonContext.Default.ListString);
        return copy;
    }

    /// <summary>True when the extension already carries exactly these entries.</summary>
    public static bool Matches(
        IReadOnlyDictionary<string, JsonElement> extension,
        IReadOnlyList<RetiredShardEntry> entries)
    {
        var probe = new SyncManifest
        {
            Extension = new Dictionary<string, JsonElement>(extension, StringComparer.Ordinal),
        };
        var current = Parse(probe)
            .OrderBy(e => e.DeviceId, StringComparer.Ordinal)
            .ToList();
        return current.SequenceEqual(
            entries.OrderBy(e => e.DeviceId, StringComparer.Ordinal));
    }

    /// <summary>
    /// Device ids become server path segments (shard file,
    /// bootstrap directory); anything outside the minted
    /// charset is refused before it can reach a path.
    /// </summary>
    public static bool IsSafeDeviceId(string? deviceId) =>
        !string.IsNullOrEmpty(deviceId)
        && deviceId.Length <= 128
        && deviceId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && !deviceId.Contains("..", StringComparison.Ordinal);
}
