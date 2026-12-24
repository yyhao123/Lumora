using System;
using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Shiguang.App.Diagnostics;
using Shiguang.App.Views;

namespace Shiguang.Android;

// Avalonia 12: Android app initialization moved from the activity to an
// AvaloniaAndroidApplication<TApp> subclass (see Avalonia 12 breaking changes).
[Application]
public class AndroidApp : AvaloniaAndroidApplication<global::Shiguang.App.App>
{
    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    public override void OnCreate()
    {
        // Earliest possible marker: plain Android APIs, before anything
        // else — including base.OnCreate(), which is where the Avalonia
        // platform (and the Shiguang App object, and therefore the v2
        // CrashLog diagnostics) is initialized. If this marker never
        // lands, the process died before Application.OnCreate, i.e. in
        // runtime startup (MonoRuntimeProvider / Application creation).
        EarlyLog.Mark(this, "app-oncreate-enter");

        // Data directory first, before base.OnCreate builds the
        // service provider and anything opens the database: move to
        // the user-visible external directory
        // (Android/data/com.shiguang.app/files/Shiguang), migrating
        // the old app-private data on first launch after the update.
        AndroidDataDirectory.ResolveAndPin(this);

        // Register the Android platform services (system share sheet,
        // MediaStore exports into Download/ShiguangExports) before
        // base.OnCreate builds the Avalonia app and its service provider —
        // the bootstrapper prefers these overrides over the shared
        // defaults (same early-registration pattern as PlatformLog below).
        Shiguang.Core.Platform.PlatformServiceOverrides.ShareService = new AndroidShareService();
        Shiguang.Core.Platform.PlatformServiceOverrides.ExportFileService = new AndroidExportFileService();
        Shiguang.Core.Platform.PlatformServiceOverrides.SoftKeyboardService = new AndroidSoftKeyboardService();
        Shiguang.Core.Platform.PlatformServiceOverrides.ClipboardService = new AndroidSecureClipboardService(this);
        Shiguang.Core.Platform.PlatformServiceOverrides.ScreenProtectionService = new AndroidScreenProtectionService();
        Shiguang.Core.Platform.PlatformServiceOverrides.AppVersionService = new AndroidAppVersionService();
        // Novel reader B2 window seams (brightness / keep-screen-on /
        // immersive system bars) — read by AppBootstrapper.
        Shiguang.Core.Platform.PlatformServiceOverrides.WindowBrightnessService = new AndroidWindowBrightnessService();
        Shiguang.Core.Platform.PlatformServiceOverrides.KeepScreenOnService = new AndroidKeepScreenOnService();
        Shiguang.Core.Platform.PlatformServiceOverrides.ImmersiveModeService = new AndroidImmersiveModeService();
        // App-lock biometric unlock (framework BiometricPrompt).
        Shiguang.Core.Platform.PlatformServiceOverrides.BiometricUnlockService = new AndroidBiometricUnlockService();
        // Remembered unlock custody (Keystore + no-backup state file).
        Shiguang.Core.Platform.PlatformServiceOverrides.DiaryKeyCustodyService = new AndroidDiaryKeyCustodyService();
        // WebDAV sync credential custody (independent Keystore alias).
        Shiguang.Core.Platform.PlatformServiceOverrides.WebDavCredentialCustodyService = new AndroidWebDavCredentialCustodyService();
        // BYOK AI-channel credential custody (independent Keystore alias).
        Shiguang.Core.Platform.PlatformServiceOverrides.AiCredentialCustodyService = new AndroidAiCredentialCustodyService();
        // Retention reminders (framework NotificationManager/AlarmManager).
        Shiguang.Core.Platform.PlatformServiceOverrides.NotificationService = new AndroidNotificationService(this);
        // Attachment open + photo capture (Phase 2 package C): the
        // FileProvider-backed opener and the TakePicture capture
        // service. MainActivity attaches its activity to the capture
        // instance from OnCreate (contract registration must happen
        // before the activity starts).
        var cameraCaptureService = new AndroidCameraCaptureService();
        CameraCapture = cameraCaptureService;
        Shiguang.Core.Platform.PlatformServiceOverrides.CameraCaptureService = cameraCaptureService;
        Shiguang.Core.Platform.PlatformServiceOverrides.FileOpenService = new AndroidFileOpenService();

        // Point the shared diagnostic logs at the app-specific external
        // files directory (Android/data/com.shiguang.app/files) so the user
        // can retrieve crash.log / startup.log with a file manager or USB
        // even when the app cannot start. Falls back to internal storage
        // (CrashLog's LocalApplicationData default) if this is unavailable.
        try
        {
            var externalFilesDir = GetExternalFilesDir(null)?.AbsolutePath;
            if (!string.IsNullOrWhiteSpace(externalFilesDir))
            {
                PlatformLog.DirectoryOverride = externalFilesDir;
            }
        }
        catch
        {
            // Keep the default log location; diagnostics must never block startup.
        }

        // Last-chance capture: this fires for managed exceptions that escape
        // to the Android runtime, right before the process is killed. The
        // write is synchronous so the crash is on disk before we die.
        AndroidEnvironment.UnhandledExceptionRaiser += OnUnhandledExceptionRaiser;

        base.OnCreate();

        // Mirror previous crash/startup logs into Downloads off
        // the startup critical path (file IO before the first
        // frame lengthened the splash→black gap, 2026-12-23).
        // The logs themselves stay in Android/data regardless;
        // this copy is a retrieval convenience.
        System.Threading.Tasks.Task.Run(
            () => EarlyLog.CopyPreviousLogsToDownloads(this));

        EarlyLog.Mark(this, "app-oncreate-base-done");
    }

    private void OnUnhandledExceptionRaiser(object? sender, RaiseThrowableEventArgs e)
    {
        CrashLog.WriteCrash("AndroidEnvironment.UnhandledExceptionRaiser", e.Exception);
        CrashLog.Step("fatal: AndroidEnvironment.UnhandledExceptionRaiser fired");
        // Mirror into early.log + Downloads via plain Android APIs, in case
        // the managed CrashLog location is not retrievable from the phone.
        EarlyLog.Mark(this, "fatal: AndroidEnvironment.UnhandledExceptionRaiser fired");
        EarlyLog.WriteCrashDump(this, "AndroidEnvironment.UnhandledExceptionRaiser", e.Exception);
    }

    /// <summary>
    /// The single camera capture instance created in
    /// <see cref="OnCreate"/>: MainActivity attaches its activity to
    /// this same object, which is also the registered
    /// <c>ICameraCaptureService</c> override.
    /// </summary>
    internal static AndroidCameraCaptureService? CameraCapture { get; private set; }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        return base.CustomizeAppBuilder(builder)
            .WithShiguangUiFont();
    }
}
