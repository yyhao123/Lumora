namespace Shiguang.Core.Platform;

/// <summary>
/// Early-registration hook for platform services, mirroring the
/// PlatformLog.DirectoryOverride pattern used by diagnostics: a platform
/// head (Android / iOS) assigns its implementations from its application
/// entry point — before the Avalonia <c>App</c> object exists and therefore
/// before <c>AppBootstrapper.BuildServiceProvider</c> runs — and the
/// bootstrapper prefers an override over the shared default registration.
/// </summary>
public static class PlatformServiceOverrides
{
    public static IShareService? ShareService { get; set; }

    public static IExportFileService? ExportFileService { get; set; }

    public static ISoftKeyboardService? SoftKeyboardService { get; set; }

    public static ISecureClipboardService? ClipboardService { get; set; }

    public static IScreenProtectionService? ScreenProtectionService { get; set; }

    public static IAppVersionService? AppVersionService { get; set; }

    public static IWindowBrightnessService? WindowBrightnessService { get; set; }

    public static IKeepScreenOnService? KeepScreenOnService { get; set; }

    public static IImmersiveModeService? ImmersiveModeService { get; set; }

    public static IBiometricUnlockService? BiometricUnlockService { get; set; }

    public static INotificationService? NotificationService { get; set; }
}
