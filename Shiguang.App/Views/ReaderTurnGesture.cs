namespace Shiguang.App.Views;

/// <summary>
/// Pure decision rules for the paged drag turn (B3 animation polish),
/// split out of <see cref="ReaderPageControl"/> in the ReaderScrollTap
/// pattern so the feel parameters are testable without a surface:
///
///   • COMMIT: a released drag turns the page when it travelled past
///     <see cref="CommitFraction"/> of the width — OR when it was a
///     FLING: released faster than <see cref="FlingVelocity"/> in the
///     drag's own direction after at least a real drag's worth of
///     travel. B2 judged distance alone, so a quick short flick at
///     20% width rebounded even though every mature reader turns on
///     it; the reader had to push pages the whole way across.
///   • DURATION: the settle animation's length scales with the
///     REMAINING distance (80 ms + 140 ms × fraction, so a full-width
///     turn from rest keeps B2's 220 ms while a release at 90%
///     across lands in ~95 ms). B2 charged the full 220 ms for every
///     settle, which made short finishing strokes feel laggy.
/// </summary>
public static class ReaderTurnGesture
{
    /// <summary>Drag travel, as a fraction of the surface width, that commits a turn on distance alone.</summary>
    public const double CommitFraction = 0.25;

    /// <summary>Release speed (DIP/second, horizontal) at or above which a drag counts as a fling.</summary>
    public const double FlingVelocity = 500;

    /// <summary>Minimum drag travel (DIP) before a fling can commit — a jittery tap is not a flick.</summary>
    public const double FlingMinimumTravel = 24;

    /// <summary>Horizontal drag resistance when no adjacent page exists (chapter edge, neighbour not ready).</summary>
    public const double NoTargetDamping = 0.3;

    /// <summary>
    /// Whether a released drag with horizontal travel
    /// <paramref name="dx"/> and release velocity
    /// <paramref name="velocityX"/> (both signed, DIP / DIP-per-second)
    /// commits the turn it was dragging toward.
    /// </summary>
    public static bool ShouldCommit(double dx, double width, double velocityX)
    {
        if (width <= 0 || dx == 0)
        {
            return false;
        }

        if (Math.Abs(dx) > width * CommitFraction)
        {
            return true;
        }

        // Fling: fast release in the SAME direction the drag was
        // travelling. A fast release against the drag (the reader
        // changed their mind mid-stroke) never commits.
        return Math.Abs(dx) >= FlingMinimumTravel
            && Math.Sign(velocityX) == Math.Sign(dx)
            && Math.Abs(velocityX) >= FlingVelocity;
    }

    /// <summary>Settle-animation duration for travelling from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static int DurationMs(double from, double to, double width)
    {
        var fraction = width <= 0 ? 1 : Math.Clamp(Math.Abs(to - from) / width, 0, 1);
        return (int)Math.Round(80 + 140 * fraction);
    }

    /// <summary>The ease-out cubic every reader animation shares (fast start, soft landing, no overshoot).</summary>
    public static double EaseOutCubic(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
}
