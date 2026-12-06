namespace Shiguang.Core.Platform;

/// <summary>
/// Toggles OS-level screen-capture protection for sensitive surfaces
/// (on Android: <c>FLAG_SECURE</c>, which blocks screenshots and screen
/// recording and blanks the app-switcher thumbnail). The vault overlay
/// turns it on when it opens and off when it closes; diary surfaces
/// never enable it. The shared default is a no-op; platform heads
/// register a real implementation through
/// <see cref="PlatformServiceOverrides"/>.
/// </summary>
public interface IScreenProtectionService
{
    /// <summary>Enables or disables capture protection for the app window. Best-effort: never throws.</summary>
    void SetProtected(bool isProtected);
}
