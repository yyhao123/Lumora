using System;
using Android.App;
using Android.Views;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="IWindowBrightnessService"/>:
/// the reading page dims/brightens its own window through
/// <c>WindowManager.LayoutParams.ScreenBrightness</c> (−1 restores
/// the system level). Registered through
/// <see cref="PlatformServiceOverrides"/> from <see cref="AndroidApp"/>.
/// Best-effort like every platform seam: failures are swallowed so a
/// reading-session transition can never crash on window handling.
/// </summary>
public sealed class AndroidWindowBrightnessService : IWindowBrightnessService
{
    private double? _override;

    public bool SupportsWindowBrightness => true;

    public bool IsFollowingSystem => _override is null;

    public void SetBrightness(double? brightness)
    {
        _override = brightness is { } value ? Math.Clamp(value, 0.01, 1.0) : null;
        Apply();
    }

    private void Apply()
    {
        try
        {
            var activity = AndroidSoftKeyboardService.CurrentActivity;
            if (activity?.Window is not { } window)
            {
                return;
            }

            activity.RunOnUiThread(() =>
            {
                try
                {
                    var attrs = window.Attributes;
                    if (attrs is null)
                    {
                        return;
                    }

                    attrs.ScreenBrightness = _override is { } value ? (float)value : -1f;
                    window.Attributes = attrs;
                }
                catch
                {
                    // Best-effort.
                }
            });
        }
        catch
        {
            // Best-effort.
        }
    }
}

/// <summary>
/// Android implementation of <see cref="IKeepScreenOnService"/>:
/// <c>FLAG_KEEP_SCREEN_ON</c> on the current activity's window while
/// the reading page is open.
/// </summary>
public sealed class AndroidKeepScreenOnService : IKeepScreenOnService
{
    public void SetKeepScreenOn(bool keepOn)
    {
        try
        {
            var activity = AndroidSoftKeyboardService.CurrentActivity;
            if (activity?.Window is not { } window)
            {
                return;
            }

            activity.RunOnUiThread(() =>
            {
                try
                {
                    if (keepOn)
                    {
                        window.AddFlags(WindowManagerFlags.KeepScreenOn);
                    }
                    else
                    {
                        window.ClearFlags(WindowManagerFlags.KeepScreenOn);
                    }
                }
                catch
                {
                    // Best-effort.
                }
            });
        }
        catch
        {
            // Best-effort.
        }
    }
}

/// <summary>
/// Android implementation of <see cref="IImmersiveModeService"/>:
/// hides ONLY the status bar through the window insets controller
/// (API 30+), with the legacy decor-view flags as the fallback for
/// older devices (minSdk 23). The navigation bar is never hidden —
/// see <see cref="ImmersiveBarsPolicy"/>: with the gesture zone
/// hidden under transient-bars-by-swipe, the OS eats the edge
/// swipe to peek the bars and the reader's back gesture dies
/// before it becomes a back event. The hidden status bar still
/// peeks transiently on a top-edge swipe while immersed.
/// </summary>
public sealed class AndroidImmersiveModeService : IImmersiveModeService
{
    public void SetImmersive(bool immersive)
    {
        try
        {
            var activity = AndroidSoftKeyboardService.CurrentActivity;
            if (activity?.Window is not { } window)
            {
                return;
            }

            activity.RunOnUiThread(() =>
            {
                try
                {
                    if (OperatingSystem.IsAndroidVersionAtLeast(30))
                    {
                        var controller = window.InsetsController;
                        if (controller is not null)
                        {
                            if (immersive)
                            {
                                // The transient-by-swipe behavior
                                // applies to the hidden bars only
                                // (the status bar); the visible
                                // navigation bar is not affected.
                                controller.SystemBarsBehavior =
                                    (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
                                controller.Hide(HiddenBarsMask());
                            }
                            else
                            {
                                // Show exactly the set immersion
                                // hid, so the status bar can never
                                // be left hidden after the reader
                                // closes.
                                controller.Show(HiddenBarsMask());
                            }

                            return;
                        }
                    }

                    var decorView = window.DecorView;
                    if (decorView is not null)
                    {
                        // Fullscreen hides the status bar only;
                        // no HideNavigation/LayoutHideNavigation,
                        // so the gesture zone stays on screen.
                        decorView.SystemUiFlags = immersive
                            ? SystemUiFlags.ImmersiveSticky
                                | SystemUiFlags.Fullscreen
                                | SystemUiFlags.LayoutStable
                                | SystemUiFlags.LayoutFullscreen
                            : SystemUiFlags.Visible;
                    }
                }
                catch
                {
                    // Best-effort.
                }
            });
        }
        catch
        {
            // Best-effort.
        }
    }

    /// <summary>
    /// Maps <see cref="ImmersiveBarsPolicy.BarsToHide"/> onto the
    /// <see cref="WindowInsets.Type"/> mask for Hide/Show.
    /// </summary>
    private static int HiddenBarsMask()
    {
        var bars = ImmersiveBarsPolicy.BarsToHide;
        var mask = 0;
        if (bars.HasFlag(ImmersiveBarKinds.StatusBar))
        {
            mask |= WindowInsets.Type.StatusBars();
        }

        if (bars.HasFlag(ImmersiveBarKinds.NavigationBar))
        {
            mask |= WindowInsets.Type.NavigationBars();
        }

        return mask;
    }
}
