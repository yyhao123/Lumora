namespace Shiguang.Core.Platform;

/// <summary>
/// Dismisses the platform soft keyboard (IME) on demand. Needed because
/// the IME is a native window that floats above every Avalonia overlay:
/// when the mobile shell covers the editor with a full-screen page (the
/// entry info page), no z-order inside the app can outrank the keyboard —
/// it has to be hidden explicitly and the editor WebView has to lose its
/// text focus, or the keyboard stays up and occludes the page.
/// The shared default implementation is a no-op; platform heads register
/// a real implementation through <see cref="PlatformServiceOverrides"/>
/// before the app is created.
/// </summary>
public interface ISoftKeyboardService
{
    /// <summary>Hides the soft keyboard if it is currently shown. Best-effort: never throws.</summary>
    void HideKeyboard();
}
