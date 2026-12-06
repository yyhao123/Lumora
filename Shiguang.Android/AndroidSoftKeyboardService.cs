using Android.App;
using Android.Content;
using Android.Views.InputMethods;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="ISoftKeyboardService"/>: asks the
/// <see cref="InputMethodManager"/> to hide the IME window for the
/// current activity. The IME floats in its own native window above the
/// Avalonia surface, so when the shell opens a full-screen page over the
/// editor (entry info page) the keyboard has to be dismissed natively —
/// and the focused view (the editor's WebView) has to give up focus,
/// otherwise the IME target survives and the keyboard can pop back.
/// <see cref="CurrentActivity"/> is captured by <see cref="MainActivity"/>;
/// the service instance itself is registered through
/// <see cref="PlatformServiceOverrides"/> from <see cref="AndroidApp"/>.
/// Best-effort: any failure is swallowed so a shell page transition can
/// never crash on keyboard handling.
/// </summary>
public sealed class AndroidSoftKeyboardService : ISoftKeyboardService
{
    /// <summary>The foreground activity, kept current by MainActivity (OnCreate / OnResume).</summary>
    public static Activity? CurrentActivity { get; set; }

    public void HideKeyboard()
    {
        try
        {
            var activity = CurrentActivity;
            var window = activity?.Window;
            if (activity is null || window is null)
            {
                return;
            }

            // Drop the native text focus first (the WebView's input
            // connection), then dismiss the IME window itself.
            activity.CurrentFocus?.ClearFocus();
            if (activity.GetSystemService(Context.InputMethodService) is InputMethodManager inputMethodManager)
            {
                inputMethodManager.HideSoftInputFromWindow(
                    window.DecorView.WindowToken,
                    HideSoftInputFlags.None);
            }
        }
        catch
        {
            // Keyboard dismissal is cosmetic; never let it break navigation.
        }
    }
}
