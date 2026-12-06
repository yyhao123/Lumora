using Android.App;
using Android.Content.PM;
using Android.OS;
using Avalonia.Android;

namespace Shiguang.Android;

[Activity(
    Label = "Shiguang",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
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
    }
}
