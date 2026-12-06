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

    /// <summary>
    /// True when this platform can also raise the soft keyboard on
    /// demand (Android). The SSH terminal needs this: its control
    /// provides no text-input client, so focus alone never opens the
    /// IME — the terminal page focuses its invisible input proxy and
    /// then forces the keyboard up through here. Platforms that
    /// cannot (desktop, or the no-op default) report false and the
    /// terminal falls back to focusing the control itself, which is
    /// the hardware-keyboard path.
    /// </summary>
    bool CanShowKeyboard { get; }

    /// <summary>Forces the soft keyboard open for the currently
    /// focused view. Call after focusing the input target.
    /// Best-effort: never throws; a no-op where
    /// <see cref="CanShowKeyboard"/> is false.</summary>
    void ShowKeyboard();
}
