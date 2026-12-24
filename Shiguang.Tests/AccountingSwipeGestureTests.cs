using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Row-swipe snap rules (2026-12-24 device report: rows stopped
/// half-open). Action area = 128px (two 64px blocks) unless noted.
/// </summary>
public sealed class AccountingSwipeGestureTests
{
    private const double Width = 128;

    [Fact]
    public void SlowDrag_PastThreshold_Opens()
    {
        // 60px of 128 = 47% > 40% threshold, finger nearly still.
        Assert.True(AccountingSwipeGesture.ShouldOpen(-60, -20, Width));
    }

    [Fact]
    public void SlowDrag_BelowThreshold_Closes()
    {
        // 40px of 128 = 31% < 40%: snaps shut, never half-open.
        Assert.False(AccountingSwipeGesture.ShouldOpen(-40, -20, Width));
    }

    [Fact]
    public void FastFlickLeft_OpensFromShortTravel()
    {
        Assert.True(AccountingSwipeGesture.ShouldOpen(-24, -900, Width));
    }

    [Fact]
    public void FastFlickRight_ClosesEvenPastThreshold()
    {
        // Open row flicked back shut from -110.
        Assert.False(AccountingSwipeGesture.ShouldOpen(-110, 900, Width));
    }

    [Fact]
    public void PausedFinger_ReadsAsNoVelocity()
    {
        // Fast early movement, then held still for 300ms before
        // release: displacement alone decides (below threshold).
        var samples = new List<(double, double)>
        {
            (300, 0), (240, 50), (238, 200), (238, 350),
        };
        var velocity = AccountingSwipeGesture.Velocity(samples, nowMs: 350);
        Assert.Equal(0, velocity);
        Assert.False(AccountingSwipeGesture.ShouldOpen(-40, velocity, Width));
    }

    [Fact]
    public void VerticalDominant_NeverBecomesSwipe()
    {
        Assert.False(AccountingSwipeGesture.IsHorizontalSwipe(dx: -14, dy: 40));
        Assert.True(AccountingSwipeGesture.IsVerticalScroll(dx: -14, dy: 40));
        Assert.False(AccountingSwipeGesture.IsHorizontalSwipe(dx: -30, dy: 30));
    }

    [Fact]
    public void HorizontalDominant_BecomesSwipe()
    {
        Assert.True(AccountingSwipeGesture.IsHorizontalSwipe(dx: -30, dy: 10));
        Assert.False(AccountingSwipeGesture.IsVerticalScroll(dx: -30, dy: 10));
        // Below activation distance it is still a tap/long-press.
        Assert.False(AccountingSwipeGesture.IsHorizontalSwipe(dx: -6, dy: 0));
    }

    [Fact]
    public void DragOffset_FollowsFingerOneToOne_Clamped()
    {
        // Dead-zone subtracted: no 8px jump at activation.
        Assert.Equal(-42, AccountingSwipeGesture.DragOffset(0, -50, Width));
        // Clamped at fully open / fully closed.
        Assert.Equal(-Width, AccountingSwipeGesture.DragOffset(0, -400, Width));
        Assert.Equal(0, AccountingSwipeGesture.DragOffset(-Width, 400, Width));
        // Dragging an open row back right.
        Assert.Equal(-Width + 42, AccountingSwipeGesture.DragOffset(-Width, 50, Width));
    }

    [Fact]
    public void SingleActionWidth_ThresholdScales()
    {
        // Refund hidden: one 64px block, 40% = 25.6px.
        Assert.True(AccountingSwipeGesture.ShouldOpen(-30, 0, 64));
        Assert.False(AccountingSwipeGesture.ShouldOpen(-20, 0, 64));
    }
}
