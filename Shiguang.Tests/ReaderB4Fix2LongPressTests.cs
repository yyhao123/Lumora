using Avalonia;
using Shiguang.App.Reader;

namespace Shiguang.Tests;

/// <summary>
/// B4 fix round 2 — the long-press false-trigger round
/// (user-reported on device: ordinary reading slides kept turning
/// into selections — "高亮复制选择太容易误触了，正常的阅读滑动阅读
/// 界面也经常变成选择复制").
///
/// ROOT CAUSE (read off the shipped wiring): both surfaces
/// cancelled the 550 ms long-press candidate on NET displacement
/// only — the scroll view died at dx²+dy² &gt; 100 from the press
/// point, the paged control at |dx| &gt; 8 or the same radius. Two
/// real reading gestures never trip a net rule: a slow slide that
/// pauses mid-travel (finger creeps a few DIPs, page follows, then
/// rests the remaining time to 550 ms) and small back-and-forth
/// rubbing (net ≈ 0, path long). And the scroll view never fed
/// the one signal that settles the question — the offset itself:
/// a press landing on a still-decelerating page, or a creep that
/// had already panned the content, kept its candidacy no matter
/// how much the page moved under the resting finger.
///
/// The fix is one pure rule, <see cref="ReaderLongPressCandidate"/>:
/// candidacy dies on net travel (B4's rule), on accumulated path
/// (per-segment noise floor, so a resting finger's jitter sums to
/// nothing), or on an external cancel — the views report "the
/// offset changed under this press" (scroll mode) and "a turn
/// drag started" (paged mode) through it, and the 550 ms ticks
/// ask it via TryFire instead of trusting their own timers. Death
/// is final within a press. The hosted scenarios that drive the
/// real views live in <see cref="ReaderB4FixDragTests"/> (the
/// shared headless session); these are the rule's own pins.
/// </summary>
public sealed class ReaderB4Fix2LongPressTests
{
    private static readonly Point Home = new(100, 100);

    [Fact]
    public void Candidate_StillHoldWithSensorJitter_StillFires()
    {
        var candidate = new ReaderLongPressCandidate();
        candidate.Press(Home);
        // A resting finger is not motionless at the sensor: it
        // wanders a DIP or so at a time around the press point.
        // Each step is under the noise floor and must accumulate
        // NOTHING — a genuine hold still fires at the tick,
        // exactly once. (The wander steps point to point; a model
        // that teleports across the press point would be feeding
        // 3-DIP segments — real travel, not jitter.)
        var wander = new[]
        {
            new Vector(1, 0), new Vector(0, 1), new Vector(-1, 0), new Vector(0, -1),
        };
        for (var i = 0; i < 40; i++)
        {
            Assert.True(candidate.ObserveMove(Home + wander[i % wander.Length]), "jitter must not kill a genuine hold");
        }

        Assert.True(candidate.IsPending);
        Assert.True(candidate.TryFire());
        Assert.True(candidate.HasFired);
        Assert.False(candidate.TryFire(), "the tick consumes the candidacy: it fires once");
    }

    [Fact]
    public void Candidate_SmallRepositioning_DoesNotKill()
    {
        var candidate = new ReaderLongPressCandidate();
        candidate.Press(Home);
        // A finger settling onto the glass shifts a few DIPs in
        // its first moments — real segments, but few and small:
        // the path they spend stays far under the limit and the
        // hold still counts as a hold.
        Assert.True(candidate.ObserveMove(Home + new Vector(4, 1)));
        Assert.True(candidate.ObserveMove(Home + new Vector(6, 2)));
        Assert.True(candidate.ObserveMove(Home + new Vector(6, 3)));
        Assert.True(candidate.TryFire());
    }

    [Fact]
    public void Candidate_NetTravelBeyondLimit_Kills()
    {
        var candidate = new ReaderLongPressCandidate();
        candidate.Press(Home);
        // B4's original rule, unchanged: ending up more than
        // MaxNetTravel from the press point is travel, not a hold.
        Assert.False(candidate.ObserveMove(Home + new Vector(ReaderLongPressCandidate.MaxNetTravel + 1, 0)));
        Assert.False(candidate.IsPending);
        Assert.False(candidate.TryFire());
    }

    [Fact]
    public void Candidate_RubbingKills_EvenThoughNetStaysSmall()
    {
        var candidate = new ReaderLongPressCandidate();
        candidate.Press(Home);
        // Rubbing ±6 DIPs around the press point: the net
        // displacement never exceeds 6 — B4's net-only rule let
        // this live to the tick — but each stroke spends path.
        Assert.True(candidate.ObserveMove(Home + new Vector(6, 0)));   // path 6
        Assert.True(candidate.ObserveMove(Home + new Vector(-6, 0)));  // path 18
        Assert.False(candidate.ObserveMove(Home + new Vector(6, 0)));  // path 30 > 24: dead
        Assert.False(candidate.IsPending);
        Assert.False(candidate.TryFire(), "a rubbed press must not select when the finger finally rests");
    }

    [Fact]
    public void Candidate_ExternalCancel_NeverRevivesWithinSamePress()
    {
        var candidate = new ReaderLongPressCandidate();
        candidate.Press(Home);
        // The views cancel externally: the scroll offset moved
        // under the press, a turn drag started, the press ended.
        candidate.Cancel();
        Assert.False(candidate.IsPending);
        // The finger coming perfectly back to rest on the press
        // point does NOT revive it — this press is spent.
        Assert.False(candidate.ObserveMove(Home));
        Assert.False(candidate.TryFire());
        // Only a fresh press starts a new candidacy.
        candidate.Press(Home);
        Assert.True(candidate.IsPending);
        Assert.True(candidate.TryFire());
    }

    [Fact]
    public void Candidate_MovesAfterDeath_DoNotResurrect()
    {
        var candidate = new ReaderLongPressCandidate();
        candidate.Press(Home);
        Assert.False(candidate.ObserveMove(Home + new Vector(30, 0)));
        Assert.False(candidate.ObserveMove(Home));
        Assert.False(candidate.ObserveMove(Home + new Vector(1, 1)));
        Assert.False(candidate.IsPending);
        Assert.False(candidate.TryFire());
    }
}
