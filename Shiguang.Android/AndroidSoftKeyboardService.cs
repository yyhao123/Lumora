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

    public bool CanShowKeyboard => true;

    /// <summary>
    /// Forces the IME open for the currently focused view (the SSH
    /// terminal's input proxy — Avalonia maintains an input connection
    /// for whichever control holds focus and provides a text-input
    /// client, so by the time this runs the caller has already focused
    /// the proxy). Mirrors the spike's proven two-step: ShowSoftInput
    /// first, ToggleSoftInput(Forced) as the fallback for when the
    /// input connection is still being established and the first call
    /// declines. Note the asymmetry with <see cref="HideKeyboard"/>:
    /// showing must NOT clear focus first — the proxy's focus is the
    /// whole point.
    /// </summary>
    public void ShowKeyboard()
    {
        try
        {
            var activity = CurrentActivity;
            if (activity is null)
            {
                return;
            }

            var view = activity.CurrentFocus ?? activity.Window?.DecorView;
            if (view is null)
            {
                return;
            }

            view.RequestFocus();
            if (activity.GetSystemService(Context.InputMethodService) is InputMethodManager inputMethodManager
                && !inputMethodManager.ShowSoftInput(view, ShowFlags.Implicit))
            {
                inputMethodManager.ToggleSoftInput(ShowFlags.Forced, HideSoftInputFlags.None);
            }
        }
        catch
        {
            // Keyboard handling is best-effort; never break the terminal over it.
        }
    }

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
