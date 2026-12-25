namespace Shiguang.Core.Sync;

public enum SyncTrigger
{
    Manual,
    AppOpen,
    AppClose,
    DebouncedEdit,
    UnlockResume,
    Foreground,
    EditorExit,
}

public enum SyncOutcome
{
    Completed,
    NoChange,
    LockedPaused,
    EncryptionGateBlocked,
    NotInitialized,
    NotJoined,
    AlreadyInitialized,
    KeyMismatch,
    LibraryInconsistent,
    UpgradeRequired,
    IntegrityStopped,
    ExpiredDevice,
    Deferred,
    Backoff,
    RateLimited,
    Unauthorized,
    CertificateUnsupported,
    WrongLibraryPassword,
    Failed,
}

/// <summary>
/// Debounce double-parameter policy: push after 5 s without
/// edits, and at most one debounced push round per 30 s
/// (retuned 2026-12-19 — the old 60 s / 2 min pair made a
/// phone edit invisible on the desktop for minutes, which
/// read as "sync is broken"). Manual, app-open, app-close,
/// unlock-resume and foreground rounds cross the interval;
/// nothing crosses a persisted rate-limit backoff.
/// </summary>
public static class SyncDebouncePolicy
{
    public static readonly TimeSpan EditQuietPeriod = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MinimumPushInterval = TimeSpan.FromSeconds(30);

    public static (bool Allowed, DateTimeOffset? NextEligibleAt) Evaluate(
        SyncTrigger trigger, DateTimeOffset now,
        DateTimeOffset? lastEditAt, DateTimeOffset? lastPushAt,
        DateTimeOffset? backoffUntil)
    {
        if (backoffUntil is { } backoff && now < backoff)
        {
            return (false, backoff);
        }

        var next = now;
        if (trigger == SyncTrigger.DebouncedEdit && lastEditAt is { } edit)
        {
            var eligible = edit + EditQuietPeriod;
            if (eligible > next)
            {
                next = eligible;
            }
        }

        if (trigger is not (SyncTrigger.Manual or SyncTrigger.AppOpen
                or SyncTrigger.AppClose or SyncTrigger.UnlockResume
                or SyncTrigger.Foreground or SyncTrigger.EditorExit)
            && lastPushAt is { } push)
        {
            var eligible = push + MinimumPushInterval;
            if (eligible > next)
            {
                next = eligible;
            }
        }

        return next <= now ? (true, null) : (false, next);
    }
}

/// <summary>429/403 backoff: Retry-After wins, else exponential 1 min → 30 min cap + jitter (M12).</summary>
public static class SyncBackoffPolicy
{
    public static readonly TimeSpan BaseDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    public static TimeSpan Compute(int attempt, TimeSpan? retryAfter, double jitterFraction = 0)
    {
        if (retryAfter is { } hint && hint > TimeSpan.Zero)
        {
            return hint > MaxDelay ? MaxDelay : hint;
        }

        var exponential = BaseDelay * Math.Pow(2, Math.Min(attempt, 5));
        if (exponential > MaxDelay)
        {
            exponential = MaxDelay;
        }

        var jitter = TimeSpan.FromTicks((long)(exponential.Ticks * 0.25 * jitterFraction));
        return exponential + jitter;
    }
}
