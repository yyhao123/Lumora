using System;

namespace Shiguang.Core.Platform;

/// <summary>System bars a mobile immersive mode may hide.</summary>
[Flags]
public enum ImmersiveBarKinds
{
    None = 0,
    StatusBar = 1,
    NavigationBar = 2,
}

/// <summary>
/// Which system bars the reading page's immersive mode hides on
/// single-view (mobile) platforms: the status bar ONLY.
///
/// The navigation bar — the gesture-navigation zone — must stay
/// visible while reading. Hiding it together with the status bar
/// under the transient-bars-by-swipe behavior makes the OS
/// consume the edge swipe to peek the hidden bars, so the swipe
/// never becomes a back event: device-proven on the user's
/// S23 Ultra (Android 14), where a full reading session produced
/// zero back-callback entries while the same callbacks fired
/// normally outside the reader. Keeping the gesture zone on
/// screen is also what mainstream reader apps do under gesture
/// navigation.
///
/// The desktop immersive implementation (host-window fullscreen)
/// does not consult this policy.
/// </summary>
public static class ImmersiveBarsPolicy
{
    public static ImmersiveBarKinds BarsToHide => ImmersiveBarKinds.StatusBar;
}
