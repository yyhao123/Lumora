using System.Globalization;
using System.Text.Json;

namespace Shiguang.Core.Sync;

/// <summary>
/// Activity stamp a current-version device seals into its own
/// diary shard <c>ext</c> (HMAC-covered, preserved verbatim by
/// older clients): <c>capability</c> proves the writer
/// understands the retired-shard list, <c>lastSeen</c> is when
/// it last synced. The stamp refreshes at most weekly — a
/// round that writes the shard anyway piggybacks it, and only
/// an overdue stamp forces a write of its own — so an active
/// device's shard hash still changes at least weekly while an
/// idle round spends no extra requests on heartbeats.
/// </summary>
public static class ShardActivity
{
    public const string CapabilityKey = "capability";
    public const string LastSeenKey = "lastSeen";
    public const string CapabilityValue = "auto-retire-v1";

    /// <summary>How old a stamp may get before a sync round refreshes it.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(7);

    public static (bool HasCapability, DateTimeOffset? LastSeenUtc) Parse(
        SyncManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return Parse(manifest.Extension);
    }

    public static (bool HasCapability, DateTimeOffset? LastSeenUtc) Parse(
        IReadOnlyDictionary<string, JsonElement> extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var hasCapability = extension.TryGetValue(CapabilityKey, out var capability)
            && capability.ValueKind == JsonValueKind.String
            && capability.GetString() == CapabilityValue;
        DateTimeOffset? lastSeen = null;
        if (extension.TryGetValue(LastSeenKey, out var seen)
            && seen.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(
                seen.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var parsed))
        {
            lastSeen = parsed;
        }

        return (hasCapability, lastSeen);
    }

    /// <summary>True when the stamp is missing or at least a week old.</summary>
    public static bool NeedsRefresh(
        IReadOnlyDictionary<string, JsonElement> extension, DateTimeOffset now)
    {
        var (hasCapability, lastSeen) = Parse(extension);
        return !hasCapability
            || lastSeen is null
            || now - lastSeen.Value >= RefreshInterval;
    }

    /// <summary>Copy of <paramref name="extension"/> stamped as active at <paramref name="now"/>.</summary>
    public static Dictionary<string, JsonElement> WithActivity(
        IReadOnlyDictionary<string, JsonElement> extension, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var copy = new Dictionary<string, JsonElement>(extension, StringComparer.Ordinal)
        {
            [CapabilityKey] = JsonSerializer.SerializeToElement(
                CapabilityValue, SyncJsonContext.Default.String),
            [LastSeenKey] = JsonSerializer.SerializeToElement(
                now.ToString("O", CultureInfo.InvariantCulture),
                SyncJsonContext.Default.String),
        };
        return copy;
    }

    /// <summary>Stamps only when overdue; reports whether anything changed.</summary>
    public static Dictionary<string, JsonElement> WithActivityIfStale(
        IReadOnlyDictionary<string, JsonElement> extension,
        DateTimeOffset now, out bool changed)
    {
        changed = NeedsRefresh(extension, now);
        return changed
            ? WithActivity(extension, now)
            : new Dictionary<string, JsonElement>(extension, StringComparer.Ordinal);
    }
}

/// <summary>
/// One server-side device identity as the automatic cleanup
/// policy sees it, whatever the line: diary shard, accounting
/// mirror, or vault shard. <see cref="SignatureHash"/> is the
/// file hash (or listing signature for legacy bucket
/// directories) whose stability proves inactivity;
/// <see cref="AuthoredAtUtc"/> is the newest timestamp the
/// identity's own content declares, when it declares one.
/// </summary>
public sealed record AutoCleanupIdentity(
    string DeviceId,
    string SignatureHash,
    DateTimeOffset? AuthoredAtUtc,
    bool HasCapability,
    DateTimeOffset? LastSeenUtc);

/// <summary>
/// Local observation of one identity's signature over time.
/// <see cref="FirstSeenUtc"/> is when the CURRENT signature
/// was first observed, so <c>now - FirstSeenUtc</c> is how
/// long the identity has provably not written.
/// <see cref="HashChangedUtc"/> is set only when a change was
/// actually witnessed (a first sighting proves nothing about
/// when the file was written, so it stays null).
/// </summary>
public sealed record AutoCleanupObservation(
    string DeviceId,
    string SignatureHash,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastObservedUtc,
    DateTimeOffset? HashChangedUtc);

public enum AutoCleanupSkipReason
{
    None,
    JoiningRound,
    Budget,
    DailySlotUsed,
    NotElected,
    LegacyActiveDevice,
    NoCandidate,
}

/// <summary>Policy verdict: retire/delete <see cref="CandidateDeviceId"/>, or skip for <see cref="Reason"/>.</summary>
public sealed record AutoCleanupDecision(
    string? CandidateDeviceId,
    AutoCleanupSkipReason Reason,
    bool Elected,
    bool Accelerated);

/// <summary>SyncMeta keys for automatic cleanup state (per library, shared across lines).</summary>
public static class AutoCleanupKeys
{
    public static string Observations(string libraryId, string line) =>
        $"autoCleanup.observations:{libraryId}:{line}";

    /// <summary>Last automatic cleanup action in this library — the shared one-per-day slot.</summary>
    public static string LastActionAtUtc(string libraryId) =>
        $"autoCleanup.lastActionAtUtc:{libraryId}";

    public static string LastCheckAtUtc(string libraryId, string line) =>
        $"autoCleanup.lastCheckAtUtc:{libraryId}:{line}";

    public static string BackoffUntilUtc(string libraryId, string line) =>
        $"autoCleanup.backoffUntilUtc:{libraryId}:{line}";
}

/// <summary>
/// Automatic old-device cleanup policy (2026-12-22, user
/// ruling: never ask the user to retire anything — tidy up in
/// the background, invisibly). Pure function of the identity
/// set, the local observation table, and the gates; the
/// diary line feeds the candidate into the adopt-verify-delete
/// retirement engine, accounting/vault delete whole-state
/// orphan mirrors.
///
/// Rules, in order:
/// - never on a joining round, never when the request budget
///   is over half spent, at most one action per library per
///   day (rolling 24 h, shared across lines);
/// - only the smallest deviceId among recently active
///   current-version devices executes, so two active devices
///   do not both spend requests (a race that still slips
///   through is harmless: retirement adoption is idempotent
///   and mirror deletion is delete-if-present);
/// - a candidate must provably not have written for 30 days
///   (signature unchanged under observation AND newest
///   authored/activity time older than 30 days); when more
///   than four identities crowd the line, the oldest one
///   that has not written for 7 days goes first, still one
///   per day — a reinstall pile-up clears in about a week;
/// - diary only: a recently active legacy device (no
///   capability stamp, authored or witnessed writing within
///   30 days, and not itself an eligible orphan) blocks
///   retirement, because it does not understand the retired
///   list and would pause syncing over the missing shard.
///   Legacy orphans that are themselves eligible do not
///   block each other. A legacy device that only ever pulls
///   and never writes is undetectable from the server; if its
///   own shard is eventually retired it pauses on the
///   known-shard gate with its data intact until upgraded —
///   the same state a manual retirement would have left it in.
/// - the current device is never a candidate.
/// </summary>
public static class AutoCleanupPolicy
{
    public static readonly TimeSpan NormalInactivePeriod = TimeSpan.FromDays(30);
    public static readonly TimeSpan AcceleratedInactivePeriod = TimeSpan.FromDays(7);

    /// <summary>More identities than this on one line switches to the accelerated period.</summary>
    public const int AcceleratedIdentityThreshold = 4;

    /// <summary>
    /// A capability device counts as active for election while
    /// its stamp is this fresh (twice the weekly refresh, so a
    /// daily user whose stamp is six days old still counts).
    /// </summary>
    public static readonly TimeSpan ActiveWindow = TimeSpan.FromDays(14);

    /// <summary>Rolling one-action-per-library interval.</summary>
    public static readonly TimeSpan DailyInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// Folds one round's identity set into the observation
    /// table: unchanged signatures keep their first-seen time,
    /// changed ones restart the inactivity clock and record
    /// the witnessed change, absent identities are pruned.
    /// </summary>
    public static IReadOnlyList<AutoCleanupObservation> UpdateObservations(
        IReadOnlyList<AutoCleanupObservation> existing,
        IReadOnlyList<AutoCleanupIdentity> identities,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(identities);
        var byId = existing.ToDictionary(o => o.DeviceId, StringComparer.Ordinal);
        var updated = new List<AutoCleanupObservation>(identities.Count);
        foreach (var identity in identities)
        {
            if (!byId.TryGetValue(identity.DeviceId, out var prior))
            {
                updated.Add(new AutoCleanupObservation(
                    identity.DeviceId, identity.SignatureHash, now, now, null));
            }
            else if (string.Equals(
                         prior.SignatureHash, identity.SignatureHash,
                         StringComparison.Ordinal))
            {
                updated.Add(prior with { LastObservedUtc = now });
            }
            else
            {
                updated.Add(new AutoCleanupObservation(
                    identity.DeviceId, identity.SignatureHash, now, now, now));
            }
        }

        return updated
            .OrderBy(o => o.DeviceId, StringComparer.Ordinal)
            .ToList();
    }

    public static AutoCleanupDecision Decide(
        IReadOnlyList<AutoCleanupIdentity> identities,
        IReadOnlyList<AutoCleanupObservation> observations,
        string ownDeviceId,
        DateTimeOffset now,
        int budgetUsed,
        int budget,
        DateTimeOffset? lastActionAtUtc,
        bool joiningRound,
        bool legacyGate,
        bool? electionOverride = null)
    {
        ArgumentNullException.ThrowIfNull(identities);
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownDeviceId);

        var accelerated = identities.Count > AcceleratedIdentityThreshold;
        var inactivePeriod = accelerated
            ? AcceleratedInactivePeriod
            : NormalInactivePeriod;
        var observationById = observations.ToDictionary(
            o => o.DeviceId, StringComparer.Ordinal);

        bool IsEligible(AutoCleanupIdentity identity)
        {
            if (string.Equals(identity.DeviceId, ownDeviceId, StringComparison.Ordinal))
            {
                return false;
            }

            if (!observationById.TryGetValue(identity.DeviceId, out var observation)
                || !string.Equals(
                    observation.SignatureHash, identity.SignatureHash,
                    StringComparison.Ordinal)
                || now - observation.FirstSeenUtc < inactivePeriod)
            {
                return false;
            }

            if (identity.AuthoredAtUtc is { } authored
                && now - authored < inactivePeriod)
            {
                return false;
            }

            // A fresh activity stamp is proof of life even when
            // the signature looks stable (the stamp itself is
            // part of the file, so this also covers a stamp
            // refreshed without other writes).
            return identity.LastSeenUtc is not { } lastSeen
                || now - lastSeen >= inactivePeriod;
        }

        // Election among recently active current-version
        // devices; this device always counts as active (it is
        // running the check). Legacy devices never execute —
        // they do not know the feature exists.
        var activeIds = identities
            .Where(i => i.HasCapability
                        && i.LastSeenUtc is { } seen
                        && now - seen <= ActiveWindow)
            .Select(i => i.DeviceId)
            .Append(ownDeviceId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // Lines whose identities carry no activity stamp
        // (vault shards) pass the diary line's election result
        // as the override: the same physical device should be
        // the one executing housekeeping across lines.
        var elected = electionOverride ?? string.Equals(
            activeIds.Min(StringComparer.Ordinal), ownDeviceId,
            StringComparison.Ordinal);

        AutoCleanupDecision Skip(AutoCleanupSkipReason reason) =>
            new(null, reason, elected, accelerated);

        if (joiningRound)
        {
            return Skip(AutoCleanupSkipReason.JoiningRound);
        }

        if (budget > 0 && budgetUsed * 2 > budget)
        {
            return Skip(AutoCleanupSkipReason.Budget);
        }

        if (lastActionAtUtc is { } lastAction
            && now - lastAction < DailyInterval)
        {
            return Skip(AutoCleanupSkipReason.DailySlotUsed);
        }

        if (!elected)
        {
            return Skip(AutoCleanupSkipReason.NotElected);
        }

        var candidate = identities
            .Where(IsEligible)
            .OrderBy(i => i.AuthoredAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(i => i.DeviceId, StringComparer.Ordinal)
            .FirstOrDefault();
        if (candidate is null)
        {
            return Skip(AutoCleanupSkipReason.NoCandidate);
        }

        if (legacyGate)
        {
            var legacyActive = identities.Any(identity =>
                !identity.HasCapability
                && !string.Equals(
                    identity.DeviceId, ownDeviceId, StringComparison.Ordinal)
                && !string.Equals(
                    identity.DeviceId, candidate.DeviceId, StringComparison.Ordinal)
                && !IsEligible(identity)
                && ((identity.AuthoredAtUtc is { } authored
                     && now - authored < NormalInactivePeriod)
                    || (observationById.TryGetValue(
                            identity.DeviceId, out var observation)
                        && observation.HashChangedUtc is { } changed
                        && now - changed < NormalInactivePeriod)));
            if (legacyActive)
            {
                return Skip(AutoCleanupSkipReason.LegacyActiveDevice);
            }
        }

        return new AutoCleanupDecision(
            candidate.DeviceId, AutoCleanupSkipReason.None, elected, accelerated);
    }
}
