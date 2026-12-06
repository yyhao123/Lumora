using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia.Android;

namespace Shiguang.Android;

[Activity(
    Label = "Shiguang",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    MainLauncher = true,
    // adjustResize (instead of the platform default adjustPan): the window
    // shrinks when the keyboard opens, so the editor page's bottom insert
    // bar stays visible directly above the keyboard while writing.
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
public sealed class MainActivity : AvaloniaMainActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Bracket base.OnCreate (Avalonia activity/view setup) with plain
        // Android-API markers; see EarlyLog. If "activity-oncreate-enter"
        // lands but "activity-oncreate-base-done" does not, the process
        // died inside Avalonia's activity initialization.
        EarlyLog.Mark(this, "activity-oncreate-enter");
        base.OnCreate(savedInstanceState);
        EarlyLog.Mark(this, "activity-oncreate-base-done");

        // The soft-keyboard service dismisses the IME through this
        // activity's window; keep its reference current.
        AndroidSoftKeyboardService.CurrentActivity = this;
    }

    protected override void OnResume()
    {
        base.OnResume();
        AndroidSoftKeyboardService.CurrentActivity = this;
    }
}
