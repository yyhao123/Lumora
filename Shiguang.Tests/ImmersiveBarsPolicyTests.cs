using Shiguang.Core.Platform;
using Xunit;

namespace Shiguang.Tests;

/// <summary>
/// The reader's immersive mode must hide the status bar ONLY
/// (B2 fix round 6). Hiding the navigation bar too — under the
/// transient-bars-by-swipe behavior — makes the OS consume the
/// edge swipe to peek the hidden bars, so the native back
/// gesture never reaches the app while reading (device-proven:
/// a full fix5 reading session logged zero back-callback
/// entries). The Android seam maps this policy onto its
/// WindowInsets mask; the policy itself is pinned here.
/// </summary>
public sealed class ImmersiveBarsPolicyTests
{
    [Fact]
    public void BarsToHide_IsTheStatusBarOnly()
    {
        var bars = ImmersiveBarsPolicy.BarsToHide;

        Assert.True(bars.HasFlag(ImmersiveBarKinds.StatusBar));
        Assert.False(bars.HasFlag(ImmersiveBarKinds.NavigationBar));
        Assert.Equal(ImmersiveBarKinds.StatusBar, bars);
    }
}
