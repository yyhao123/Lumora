namespace Shiguang.Core.Platform;

/// <summary>
/// Keeps the screen awake while the reading page is open (design
/// §6.4; on Android: <c>FLAG_KEEP_SCREEN_ON</c>). The shared default
/// is a no-op — desktop power policy is the OS's business, not the
/// reader's. Best-effort: never throws.
/// </summary>
public interface IKeepScreenOnService
{
    void SetKeepScreenOn(bool keepOn);
}
