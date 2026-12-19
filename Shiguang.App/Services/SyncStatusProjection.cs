namespace Shiguang.App.Services;

/// <summary>
/// The one sync-status conclusion every surface renders
/// (status page headline/detail, sync-button badge), resolved
/// by a single priority so the parts can never contradict
/// each other: syncing &gt; pending &gt; backoff &gt; synced.
/// Before this, the status page took its headline from the
/// deferred state （等待继续） and its body from the previous
/// round's result （同步完成） while 2 items were pending
/// (2026-12-19 user screenshot).
/// </summary>
public enum SyncStatusKind
{
    Syncing,
    Pending,
    Backoff,
    Synced,
}

/// <param name="SecondsUntilAutoSync">
/// Estimated seconds until the next automatic round when a
/// deferred result named an eligible time; null when no
/// estimate is known (the copy then says 即将自动同步）.
/// </param>
/// <param name="BackoffMinutes">
/// Whole minutes of rate-limit backoff remaining (rounded
/// up, at least 1) when a backoff is active — including
/// alongside pending items, where it replaces the
/// seconds estimate because manual sync cannot cross it.
/// </param>
public sealed record SyncStatusProjection(
    SyncStatusKind Kind,
    int PendingCount,
    int? SecondsUntilAutoSync,
    int? BackoffMinutes)
{
    public static SyncStatusProjection Resolve(
        bool isSyncing,
        int pendingCount,
        DateTimeOffset? backoffUntil,
        DateTimeOffset? nextEligibleAt,
        DateTimeOffset now)
    {
        var pending = Math.Max(0, pendingCount);
        int? backoffMinutes = backoffUntil is { } until && until > now
            ? Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes))
            : null;

        if (isSyncing)
        {
            return new SyncStatusProjection(
                SyncStatusKind.Syncing, pending, null, backoffMinutes);
        }

        if (pending > 0)
        {
            int? seconds = null;
            if (backoffMinutes is null
                && nextEligibleAt is { } eligible && eligible > now)
            {
                seconds = Math.Max(
                    1, (int)Math.Ceiling((eligible - now).TotalSeconds));
            }

            return new SyncStatusProjection(
                SyncStatusKind.Pending, pending, seconds, backoffMinutes);
        }

        if (backoffMinutes is not null)
        {
            return new SyncStatusProjection(
                SyncStatusKind.Backoff, 0, null, backoffMinutes);
        }

        return new SyncStatusProjection(SyncStatusKind.Synced, 0, null, null);
    }

    /// <summary>
    /// A previous round's "同步完成" line may only show when
    /// nothing is pending, backing off, or syncing now.
    /// </summary>
    public bool AllowsCompletionMessage => Kind == SyncStatusKind.Synced;
}

/// <summary>What tapping the shell sync button should do.</summary>
public enum SyncButtonAction
{
    /// <summary>Run one manual round per line (UnifiedSyncCoordinator.SyncAllAsync).</summary>
    SyncNow,

    /// <summary>Not configured / master switch off / not joined: open the sync center/settings.</summary>
    OpenSyncSettings,

    /// <summary>A round is already running; ignore the tap (no double round).</summary>
    IgnoreWhileSyncing,
}

public static class SyncButtonPolicy
{
    /// <param name="isJoined">
    /// Null while the joined state has not been read yet; an
    /// unknown state syncs (the master switch being on already
    /// implies a completed join in the normal flow), a known
    /// not-joined state opens the settings to finish joining.
    /// </param>
    public static SyncButtonAction Resolve(
        bool isSyncing, bool isConfigured, bool isEnabled, bool? isJoined)
    {
        if (isSyncing)
        {
            return SyncButtonAction.IgnoreWhileSyncing;
        }

        return isConfigured && isEnabled && isJoined != false
            ? SyncButtonAction.SyncNow
            : SyncButtonAction.OpenSyncSettings;
    }

    /// <summary>Pending-count badge label; empty when nothing is pending.</summary>
    public static string BadgeText(int pendingCount) => pendingCount switch
    {
        <= 0 => string.Empty,
        > 99 => "99+",
        _ => pendingCount.ToString(
            System.Globalization.CultureInfo.InvariantCulture),
    };
}
