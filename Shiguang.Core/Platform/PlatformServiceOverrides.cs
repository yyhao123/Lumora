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

    /// <summary>Android's Keystore remembered-unlock custody; Windows desktop gets DPAPI in the bootstrapper, macOS/Linux/iOS the unsupported default.</summary>
    public static IDiaryKeyCustodyService? DiaryKeyCustodyService { get; set; }

    /// <summary>Android's Keystore WebDAV-credential custody (independent alias, plan M13); Windows desktop gets DPAPI in the bootstrapper, macOS/Linux/iOS the unsupported default (sync unavailable, no plaintext fallback).</summary>
    public static Sync.IWebDavCredentialCustodyService? WebDavCredentialCustodyService { get; set; }

    /// <summary>Android's Keystore BYOK AI-channel custody (independent alias); Windows desktop gets DPAPI in the bootstrapper, macOS Keychain, Linux/iOS the unsupported default (AI unavailable, no plaintext fallback).</summary>
    public static Ai.IAiCredentialCustodyService? AiCredentialCustodyService { get; set; }

    public static INotificationService? NotificationService { get; set; }

    /// <summary>Android's FileProvider-backed file opener (Phase 2 package C); other platforms use the shared TopLevel launcher default.</summary>
    public static IFileOpenService? FileOpenService { get; set; }

    /// <summary>Android's Activity Result TakePicture implementation (Phase 2 package C); other platforms get the honest unsupported default.</summary>
    public static ICameraCaptureService? CameraCaptureService { get; set; }
}
