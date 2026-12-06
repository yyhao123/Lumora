using Shiguang.Core.Platform;
using Shiguang.Infrastructure.Platform;

namespace Shiguang.Tests;

/// <summary>
/// The soft-keyboard service's shared default is the fallback every
/// platform without a native implementation (desktop today, iOS until it
/// grows one) resolves through the bootstrapper: hiding the keyboard
/// must be a safe no-op there, never a throw — the shell calls it on
/// page transitions unconditionally.
/// </summary>
public sealed class SoftKeyboardServiceTests
{
    [Fact]
    public void NoopDefault_HideKeyboard_IsASafeNoOp()
    {
        ISoftKeyboardService service = new NoopSoftKeyboardService();

        service.HideKeyboard();
        service.HideKeyboard();
    }
}
