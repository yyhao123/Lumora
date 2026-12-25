using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Activity;
using AndroidX.Core.SplashScreen;
using AndroidSplash = AndroidX.Core.SplashScreen.SplashScreen;
using Avalonia.Android;
using Shiguang.App.Services;

namespace Shiguang.Android;

[Activity(
#if SHIGUANG_V4_CANDIDATE
    // Candidate build installs beside the formal app; the launcher
    // label must differ so the user never opens the wrong one.
    Label = "Shiguang V4测试",
#else
    Label = "Shiguang",
#endif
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
    /// <summary>
    /// Priority for this activity's direct framework back callback:
    /// one step above the AndroidX navigation-event bridge's overlay
    /// input (PRIORITY_OVERLAY = 1,000,000, verified in the shipped
    /// Xamarin.AndroidX.NavigationEvent 1.0.2 bytecode), so the
    /// framework offers a completed back gesture to the shell FIRST,
    /// in one hop, before any dispatcher machinery. A declined press
    /// is re-dispatched and flows on to that machinery unchanged.
    /// </summary>
    private const int ShellBackInvokedPriority = 1_000_001;

    private ShellOnBackInvokedCallback? _shellInvokedCallback;
    private readonly CancellationTokenSource _activityLifetime = new();

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // Bracket base.OnCreate (Avalonia activity/view setup) with plain
        // Android-API markers; see EarlyLog. If "activity-oncreate-enter"
        // lands but "activity-oncreate-base-done" does not, the process
        // died inside Avalonia's activity initialization.
        EarlyLog.Mark(this, "activity-oncreate-enter");
        var splash = AndroidSplash.InstallSplashScreen(this);
        base.OnCreate(savedInstanceState);
        splash.SetOnExitAnimationListener(new StartupExitListener(this));
        EarlyLog.Mark(this, "activity-oncreate-base-done");

        // System back (B2 fix round 2, defect 1): the shell's back
        // dispatch is entered HERE, at the activity, not through
        // Avalonia's TopLevel.BackRequested — that routed event sits
        // at the end of a four-handoff chain (AndroidX dispatcher →
        // AvaloniaActivity.BackRequested → SystemNavigationManager →
        // TopLevel RaiseEvent) and on device (gesture navigation,
        // targetSdk 36) the press never reached the shell at all,
        // not even as the platform default. On API 33+ back arrives
        // through the AndroidX OnBackPressedDispatcher; this activity
        // registers its OWN callback on it (the same mechanism
        // Avalonia's internal BackPressedCallback uses, one hop
        // instead of four). Pre-API 33 the dispatcher is never
        // consulted by AvaloniaActivity.OnBackPressed, so the
        // OnBackPressed override below is the entry there.
        //
        // Round 3 adds a second, shorter API 33+ entry (the
        // framework's own OnBackInvokedDispatcher, registered in
        // OnStart below): the AndroidX 1.12 chain was re-traced
        // through the shipped bytecode and is sound at the managed
        // layer, yet the press still never arrived on the S23 Ultra —
        // so the shell no longer depends on that chain alone, and
        // every entry now leaves an EarlyLog marker (early.log,
        // mirrored into Downloads/ShiguangLogs) recording whether it
        // fired and whether the shell consumed the press. If a future
        // device report says back still fails, the markers say which
        // segment went silent.
        // Registration-side marker (B2 fix round 4): fix3 marked only
        // presses ARRIVING at an entry, so its returned log — four
        // startup markers, no back markers at all — cannot separate
        // "registration never happened" from "registered but the
        // framework never delivered". Every registration now leaves
        // its own marker with its outcome.
        try
        {
            OnBackPressedDispatcher.AddCallback(this, new ShellBackPressedCallback(this));
            EarlyLog.Mark(this, "back-registration: AndroidX OnBackPressedCallback registered (OnCreate)");
        }
        catch (Exception ex)
        {
            EarlyLog.Mark(this, $"back-registration: AndroidX callback registration FAILED: {ex.GetType().Name}: {ex.Message}");
        }

        // The soft-keyboard service dismisses the IME through this
        // activity's window; keep its reference current.
        AndroidSoftKeyboardService.CurrentActivity = this;

        // TakePicture contract registration must happen before the
        // activity reaches STARTED; OnCreate is the sanctioned spot.
        AndroidApp.CameraCapture?.Attach(this);

        // A notification tap that started the process lands here, in
        // the creating intent (warm taps arrive via OnNewIntent).
        ForwardNotificationTarget(Intent);
    }

    private sealed class StartupExitListener(MainActivity activity)
        : Java.Lang.Object, AndroidSplash.IOnExitAnimationListener
    {
        public void OnSplashScreenExit(SplashScreenViewProvider provider)
        {
            // Keep the icon on top without blocking the SurfaceView's first draw.
            provider.View.Clickable = true;
            _ = activity.FinishStartupAsync(provider);
        }
    }

    private async Task FinishStartupAsync(SplashScreenViewProvider provider)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_activityLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            if (Avalonia.Application.Current is global::Shiguang.App.App app)
            {
                await app.WaitForStartupFrameAsync(timeout.Token);
            }
        }
        catch (System.OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!IsDestroyed)
            {
                EarlyLog.Mark(this, "startup: splash wait timed out");
            }
        }
        catch (Exception ex)
        {
            EarlyLog.Mark(this, $"startup: splash wait failed: {ex.Message}");
        }
        finally
        {
            if (!IsDestroyed)
            {
                provider.Remove();
            }
        }
    }

    protected override void OnDestroy()
    {
        _activityLifetime.Cancel();
        base.OnDestroy();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        ForwardNotificationTarget(intent);
    }

    /// <summary>
    /// Hands a tapped notification's target to the shell through
    /// NotificationDeepLink. On a cold start the shell does not exist
    /// yet — the bridge keeps the request pending and drains it when
    /// the shell registers, so the tap is never lost.
    /// </summary>
    private void ForwardNotificationTarget(Intent? intent)
    {
        try
        {
            if (intent?.GetStringExtra(ReminderNotifier.TargetExtra) == ReminderNotifier.TargetOnThisDay)
            {
                EarlyLog.Mark(this, "notification-target: on-this-day tap forwarded to the shell");
                NotificationDeepLink.RequestOpenOnThisDay();
            }
        }
        catch (Exception ex)
        {
            EarlyLog.Mark(this, $"notification-target: forward FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        // The notification service's one in-flight runtime-permission
        // request (Android 13+ POST_NOTIFICATIONS) completes here.
        AndroidNotificationService.OnRequestPermissionsResult(requestCode, grantResults);
    }

    protected override void OnStart()
    {
        base.OnStart();

        // Direct framework back entry (API 33+, B2 fix round 3):
        // registered after base.OnStart so it is in place after
        // Avalonia's own OnStart registration, and refreshed on every
        // start (unregister + register) so it stays the framework's
        // most recent callback at its priority. See
        // ShellOnBackInvokedCallback for the decline path.
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            try
            {
                _shellInvokedCallback ??= new ShellOnBackInvokedCallback(this);
                OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_shellInvokedCallback);
                OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(
                    ShellBackInvokedPriority, _shellInvokedCallback);
                EarlyLog.Mark(this, $"back-registration: framework OnBackInvokedCallback registered (OnStart, priority={ShellBackInvokedPriority}, sdk={(int)Build.VERSION.SdkInt})");
            }
            catch (Exception ex)
            {
                EarlyLog.Mark(this, $"back-registration: framework callback registration FAILED: {ex.GetType().Name}: {ex.Message}");
            }
        }
        else
        {
            EarlyLog.Mark(this, $"back-registration: framework callback skipped (sdk={(int)Build.VERSION.SdkInt} < 33); OnBackPressed override is the entry");
        }
    }

    public override void OnBackPressed()
    {
        // API < 33 entry (see OnCreate): offer the press to the
        // shell first; only a declined press falls through to
        // AvaloniaActivity (its own activity-level BackRequested,
        // then the platform default). On API 33+ this method is
        // reached only as the dispatcher's fallback, where the shell
        // has already declined through the callback — going straight
        // to base there keeps one press from closing two layers.
        EarlyLog.Mark(this, "back-onbackpressed entered");
        if (!OperatingSystem.IsAndroidVersionAtLeast(33) && ShellBackNavigation.TryHandle())
        {
            EarlyLog.Mark(this, "back-onbackpressed consumed-by-shell");
            return;
        }

        EarlyLog.Mark(this, "back-onbackpressed declined (platform default applies)");
        base.OnBackPressed();
    }

    /// <summary>
    /// The API 33+ system-back entry: forwards the press to the
    /// shell's one dispatch (ShellBackNavigation → the mobile
    /// shell's HandleBackRequested). A declined press re-dispatches
    /// with this callback disabled — the same pattern Avalonia's own
    /// BackPressedCallback uses — so the dispatcher's fallback (the
    /// platform default: leaving the app) still runs.
    /// </summary>
    private sealed class ShellBackPressedCallback(MainActivity activity) : OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed()
        {
            EarlyLog.Mark(activity, "back-androidx-callback entered");
            var handled = ShellBackNavigation.TryHandle();
            EarlyLog.Mark(activity, $"back-androidx-callback handled={handled}");
            if (handled)
            {
                return;
            }

            Enabled = false;
            activity.OnBackPressedDispatcher.OnBackPressed();
            Enabled = true;
        }
    }

    /// <summary>
    /// The framework-level back entry (API 33+): registered directly
    /// on the activity's <c>OnBackInvokedDispatcher</c> at a priority
    /// above the AndroidX bridge's overlay input, so a completed back
    /// gesture reaches the shell in ONE hop (framework → this
    /// callback → ShellBackNavigation), independent of the AndroidX
    /// navigation-event dispatcher's handler resolution and of
    /// Avalonia's disable-and-redispatch pattern. The framework
    /// dispatcher has no re-dispatch API — a registered callback
    /// that gets the gesture owns it — so a declined press
    /// unregisters this callback and hands the press to the AndroidX
    /// dispatcher directly (the standard machinery: Avalonia's
    /// callback, unhandled, then the fallback to the platform
    /// default), which is exactly the path the press would have
    /// taken if this callback were not there; the callback
    /// re-registers before returning so the next press is offered to
    /// the shell again.
    /// </summary>
    private sealed class ShellOnBackInvokedCallback(MainActivity activity)
        : Java.Lang.Object, global::Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked()
        {
            EarlyLog.Mark(activity, "back-framework-callback entered");
            var handled = ShellBackNavigation.TryHandle();
            EarlyLog.Mark(activity, $"back-framework-callback handled={handled}");
            if (handled)
            {
                return;
            }

            var dispatcher = activity.OnBackInvokedDispatcher;
            dispatcher.UnregisterOnBackInvokedCallback(this);
            try
            {
                activity.OnBackPressedDispatcher.OnBackPressed();
            }
            finally
            {
                dispatcher.RegisterOnBackInvokedCallback(ShellBackInvokedPriority, this);
            }
        }
    }

    // Long-press selection diagnostics (2026-12-21): Chromium's
    // WebView selection UI is a floating ActionMode started
    // through this activity's window. Logging its lifecycle
    // next to the page's gesture timeline (vditor-diag lines)
    // separates "Chromium never started the ActionMode" (the
    // page swallowed the gesture tail) from "started, then
    // something finished it" (focus/layout race). Observation
    // only — every override calls base and changes nothing.
    public override ActionMode? OnWindowStartingActionMode(
        ActionMode.ICallback? callback, ActionModeType type)
    {
        EarlyLog.Mark(this,
            $"actionmode-starting type={type} callback={callback?.GetType().Name ?? "null"}");
        var mode = base.OnWindowStartingActionMode(callback, type);
        EarlyLog.Mark(this, $"actionmode-starting result={(mode is null ? "null" : "started")}");
        return mode;
    }

    public override void OnActionModeStarted(ActionMode? mode)
    {
        EarlyLog.Mark(this, $"actionmode-started type={mode?.Type}");
        base.OnActionModeStarted(mode);
    }

    public override void OnActionModeFinished(ActionMode? mode)
    {
        EarlyLog.Mark(this, $"actionmode-finished type={mode?.Type}");
        base.OnActionModeFinished(mode);
    }

    protected override void OnResume()
    {
        base.OnResume();
        AndroidSoftKeyboardService.CurrentActivity = this;

        // Session timeline marker (B2 fix round 4): one line per
        // foregrounding, so a returned log shows whether the session
        // being examined ever resumed after startup — the anchor the
        // registration and back-entry markers are read against.
        EarlyLog.Mark(this, "activity-onresume");
    }
}
