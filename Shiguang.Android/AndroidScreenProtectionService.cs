using Android.Views;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="IScreenProtectionService"/>:
/// toggles <see cref="WindowManagerFlags.Secure"/> on the foreground
/// activity's window, which blocks screenshots and screen recording and
/// blanks the app-switcher thumbnail while the vault overlay is open.
/// Uses the same CurrentActivity reference as
/// <see cref="AndroidSoftKeyboardService"/>; all window work is posted
/// to the UI thread and failures are swallowed — protection is a
/// hardening layer, never a reason to crash navigation.
/// </summary>
public sealed class AndroidScreenProtectionService : IScreenProtectionService
{
    public void SetProtected(bool isProtected)
    {
        try
        {
            var activity = AndroidSoftKeyboardService.CurrentActivity;
            var window = activity?.Window;
            if (activity is null || window is null)
            {
                return;
            }

            activity.RunOnUiThread(() =>
            {
                try
                {
                    if (isProtected)
                    {
                        window.AddFlags(WindowManagerFlags.Secure);
                    }
                    else
                    {
                        window.ClearFlags(WindowManagerFlags.Secure);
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
