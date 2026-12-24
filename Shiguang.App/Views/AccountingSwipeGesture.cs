namespace Shiguang.App.Views;

/// <summary>
/// Pure decision logic for the accounting transaction-row swipe
/// (2026-12-24 device feedback: rows kept stopping half-open).
/// Kept free of Avalonia types so the snap rules are unit-tested
/// directly: follow the finger 1:1 while dragging, then on release
/// snap fully open or fully closed by displacement (~40% of the
/// action area) OR fling velocity, whichever the user expressed.
/// A mostly-vertical gesture never becomes a horizontal swipe, so
/// list scrolling does not fight the row.
/// </summary>
public static class AccountingSwipeGesture
{
    /// <summary>Horizontal travel (px) before a press may become a
    /// swipe; below this it is still a tap / long-press / scroll.</summary>
    public const double ActivationDistance = 8;

    /// <summary>|dx| must exceed |dy| by this factor to claim the
    /// gesture as horizontal.</summary>
    public const double HorizontalDominance = 1.2;

    /// <summary>Release displacement beyond this fraction of the
    /// action-area width snaps open (below it, closed).</summary>
    public const double OpenFraction = 0.4;

    /// <summary>Fling speed (px/s) that overrides displacement:
    /// a fast leftward flick opens even from a short travel, a
    /// fast rightward flick closes even past the threshold.</summary>
    public const double FlingVelocity = 450;

    /// <summary>True once the gesture is unambiguously horizontal.
    /// Vertical-dominant movement returns false forever for that
    /// press (the caller latches the rejection), so scrolling the
    /// list never drags a row sideways mid-scroll.</summary>
    public static bool IsHorizontalSwipe(double dx, double dy) =>
        Math.Abs(dx) > ActivationDistance
        && Math.Abs(dx) > Math.Abs(dy) * HorizontalDominance;

    /// <summary>True when the gesture has committed to vertical
    /// scrolling; the caller stops considering it for swipe.</summary>
    public static bool IsVerticalScroll(double dx, double dy) =>
        Math.Abs(dy) > ActivationDistance
        && Math.Abs(dy) >= Math.Abs(dx) * HorizontalDominance;

    /// <summary>Row offset while dragging: 1:1 with the finger from
    /// the offset where the press started, clamped to
    /// [-actionsWidth, 0]. The activation distance is subtracted
    /// in the drag direction so the row does not jump by the
    /// dead-zone amount the moment the swipe activates.</summary>
    public static double DragOffset(
        double startOffset, double dx, double actionsWidth)
    {
        var effective = dx - Math.Sign(dx) * Math.Min(ActivationDistance, Math.Abs(dx));
        return Math.Clamp(startOffset + effective, -actionsWidth, 0);
    }

    /// <summary>Snap decision on release. Velocity is px/s,
    /// negative = moving left (opening). A decisive fling wins;
    /// otherwise displacement past <see cref="OpenFraction"/> of
    /// the action width opens. Never returns "stay half-open".</summary>
    public static bool ShouldOpen(
        double offset, double velocityPxPerSecond, double actionsWidth)
    {
        if (velocityPxPerSecond <= -FlingVelocity)
        {
            return true;
        }

        if (velocityPxPerSecond >= FlingVelocity)
        {
            return false;
        }

        return offset < -actionsWidth * OpenFraction;
    }

    /// <summary>Velocity from the recent pointer samples (px/s).
    /// Uses the oldest sample still inside the trailing window so
    /// a finger that paused before lifting reads as ~0, not as
    /// the speed of the whole drag.</summary>
    public static double Velocity(
        IReadOnlyList<(double X, double TimeMs)> samples,
        double nowMs,
        double windowMs = 100)
    {
        if (samples.Count < 2)
        {
            return 0;
        }

        var last = samples[^1];
        var first = last;
        for (var i = samples.Count - 2; i >= 0; i--)
        {
            if (nowMs - samples[i].TimeMs > windowMs)
            {
                break;
            }

            first = samples[i];
        }

        var dt = last.TimeMs - first.TimeMs;
        return dt <= 0 ? 0 : (last.X - first.X) / dt * 1000;
    }
}
