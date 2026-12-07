namespace Shiguang.App.Reader;

/// <summary>
/// Turns animation-frame timestamps into the elapsed intervals the
/// auto-scroll driver consumes (B3 fix batch, problem 1). The old
/// drive was a 50 ms DispatcherTimer: low-priority, jittery, and each
/// tick applied velocity × ~50 ms as ONE step (0.6–2.25 DIP at the
/// three tiers) — a 20 Hz staircase against a 60/120 Hz display,
/// with step sizes varying as the timer's real intervals wandered.
/// Frame callbacks arrive vsync-aligned, and feeding the SAME pure
/// velocity × dt rule per frame makes the offset a linear function
/// of time: every step is exactly one frame's worth, fractional
/// remainders live in the (double) scroll offset itself, and no
/// step can exceed one frame's magnitude.
///
/// The clock itself is pure: first stamp after a reset yields zero
/// (there is no interval yet), non-monotonic stamps yield zero, and
/// a stall (backgrounding, a long frame) is clamped to
/// <see cref="MaxFrameDelta"/> so the reader never lurches to
/// "catch up" — the same 250 ms cap the timer path used.
/// </summary>
public sealed class ReaderFrameClock
{
    /// <summary>Longest interval one frame may claim; anything beyond is a stall, not motion.</summary>
    public static readonly TimeSpan MaxFrameDelta = TimeSpan.FromMilliseconds(250);

    private TimeSpan? _lastStamp;

    public void Reset() => _lastStamp = null;

    /// <summary>The interval since the previous stamp, per the rules above.</summary>
    public TimeSpan Advance(TimeSpan stamp)
    {
        if (_lastStamp is not { } last)
        {
            _lastStamp = stamp;
            return TimeSpan.Zero;
        }

        _lastStamp = stamp;
        var delta = stamp - last;
        if (delta <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return delta > MaxFrameDelta ? MaxFrameDelta : delta;
    }
}
