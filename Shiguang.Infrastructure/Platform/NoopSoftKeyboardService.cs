using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="ISoftKeyboardService"/>: platforms without a native
/// keyboard implementation registered through
/// <see cref="PlatformServiceOverrides"/> simply keep the keyboard as-is
/// (the pre-existing behavior — there is nothing to dismiss
/// programmatically on desktop).
/// </summary>
public sealed class NoopSoftKeyboardService : ISoftKeyboardService
{
    public void HideKeyboard()
    {
    }

    public bool CanShowKeyboard => false;

    public void ShowKeyboard()
    {
    }
}
