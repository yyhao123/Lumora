namespace Shiguang.App.Reader;

/// <summary>
/// Auto-reading speed tiers (B3; the plan's acceptance wording is
/// 「三档速度」 — exactly three, named, reproducible gears, in line
/// with the panel's discrete-control discipline from initiation
/// addendum 1: no continuous speed slider whose landing point can
/// never be reproduced).
/// </summary>
public enum ReaderAutoPlayTier
{
    Slow = 0,
    Medium = 1,
    Fast = 2,
}

/// <summary>What one tick of the auto-play clock asks the view to do.</summary>
public enum ReaderAutoPlaySignalKind
{
    None = 0,
    PageDue = 1,
    ScrollBy = 2,
}

public readonly record struct ReaderAutoPlaySignal(ReaderAutoPlaySignalKind Kind, double ScrollDeltaY)
{
    public static readonly ReaderAutoPlaySignal None = new(ReaderAutoPlaySignalKind.None, 0);
    public static readonly ReaderAutoPlaySignal PageDue = new(ReaderAutoPlaySignalKind.PageDue, 0);
    public static ReaderAutoPlaySignal Scroll(double deltaY) => new(ReaderAutoPlaySignalKind.ScrollBy, deltaY);
}

/// <summary>
/// The auto-reading clock (B3): a pure state machine with no timers
/// and no UI — the view feeds it elapsed time and executes the
/// signals; the session VM decides whether a due page can actually
/// turn (neighbour ready / chapter end / book end). Two rhythms, one
/// per reading mode:
///
///   • paged (平移 / 无动画): a page DWELLS for the tier's interval,
///     then a turn is due. Elapsed time accumulates across ticks and
///     the remainder carries over, so the long-run rate is exact even
///     when ticks are coarse.
///   • scroll (上下滚动): every tick yields a scroll delta of
///     velocity × elapsed — continuous motion, no accumulation.
///
/// Switching tier or mode zeroes the accumulator: a new rhythm starts
/// from a full interval, never from a stale fraction of the old one.
/// Start/Stop are idempotent; a stopped machine answers None forever.
/// </summary>
public sealed class ReaderAutoPlay
{
    /// <summary>Seconds one page stays on screen before the automatic turn, per tier.</summary>
    public static TimeSpan PageDwell(ReaderAutoPlayTier tier) => tier switch
    {
        ReaderAutoPlayTier.Slow => TimeSpan.FromSeconds(15),
        ReaderAutoPlayTier.Fast => TimeSpan.FromSeconds(5),
        _ => TimeSpan.FromSeconds(9),
    };

    /// <summary>Scroll velocity in DIP per second, per tier (roughly 0.4 / 0.8 / 1.5 body lines per second at the default metrics).</summary>
    public static double ScrollVelocity(ReaderAutoPlayTier tier) => tier switch
    {
        ReaderAutoPlayTier.Slow => 12,
        ReaderAutoPlayTier.Fast => 45,
        _ => 24,
    };

    public static string TierName(ReaderAutoPlayTier tier) => tier switch
    {
        ReaderAutoPlayTier.Slow => "慢速",
        ReaderAutoPlayTier.Fast => "快速",
        _ => "适中",
    };

    private TimeSpan _accumulated;

    public bool IsRunning { get; private set; }

    public ReaderAutoPlayTier Tier { get; private set; } = ReaderAutoPlayTier.Medium;

    public ReaderPageMode Mode { get; private set; } = ReaderPageMode.Slide;

    public void Start()
    {
        IsRunning = true;
        _accumulated = TimeSpan.Zero;
    }

    public void Stop()
    {
        IsRunning = false;
        _accumulated = TimeSpan.Zero;
    }

    public void SetTier(ReaderAutoPlayTier tier)
    {
        if (tier == Tier)
        {
            return;
        }

        Tier = tier;
        _accumulated = TimeSpan.Zero;
    }

    public void SetMode(ReaderPageMode mode)
    {
        if (mode == Mode)
        {
            return;
        }

        Mode = mode;
        _accumulated = TimeSpan.Zero;
    }

    public ReaderAutoPlaySignal Tick(TimeSpan elapsed)
    {
        if (!IsRunning || elapsed <= TimeSpan.Zero)
        {
            return ReaderAutoPlaySignal.None;
        }

        if (Mode == ReaderPageMode.Scroll)
        {
            return ReaderAutoPlaySignal.Scroll(ScrollVelocity(Tier) * elapsed.TotalSeconds);
        }

        _accumulated += elapsed;
        var dwell = PageDwell(Tier);
        if (_accumulated < dwell)
        {
            return ReaderAutoPlaySignal.None;
        }

        // At most one turn per tick, however coarse the tick was:
        // after a stall the reader turns ONE page and the surplus is
        // dropped beyond a single carried remainder — auto-reading
        // must never machine-gun through pages to "catch up".
        _accumulated = _accumulated > dwell + dwell ? TimeSpan.Zero : _accumulated - dwell;
        return ReaderAutoPlaySignal.PageDue;
    }
}

/// <summary>
/// The session VM's answer to one auto-play tick, after it has
/// checked the signal against what the book can actually do right
/// now. The view executes exactly this and nothing else.
/// </summary>
public enum ReaderAutoPlayActionKind
{
    None = 0,

    /// <summary>Animate one page forward (the adjacent page exists).</summary>
    TurnPage = 1,

    /// <summary>The chapter is finished: switch to the next chapter.</summary>
    NextChapter = 2,

    /// <summary>Scroll the surface by <see cref="ReaderAutoPlayAction.ScrollDeltaY"/> DIP.</summary>
    ScrollBy = 3,

    /// <summary>The book is finished; auto-play has stopped itself.</summary>
    Stopped = 4,
}

public readonly record struct ReaderAutoPlayAction(ReaderAutoPlayActionKind Kind, double ScrollDeltaY)
{
    public static readonly ReaderAutoPlayAction None = new(ReaderAutoPlayActionKind.None, 0);
    public static readonly ReaderAutoPlayAction TurnPage = new(ReaderAutoPlayActionKind.TurnPage, 0);
    public static readonly ReaderAutoPlayAction NextChapter = new(ReaderAutoPlayActionKind.NextChapter, 0);
    public static readonly ReaderAutoPlayAction Stopped = new(ReaderAutoPlayActionKind.Stopped, 0);
    public static ReaderAutoPlayAction Scroll(double deltaY) => new(ReaderAutoPlayActionKind.ScrollBy, deltaY);
}
