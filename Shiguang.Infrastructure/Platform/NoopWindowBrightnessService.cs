using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IWindowBrightnessService"/>: no window-level
/// brightness control on this platform (desktop), so the service
/// reports a permanent follow-system state and the reading panel
/// greys its slider — design §6.4 treats that as the regular state,
/// not a degradation.
/// </summary>
public sealed class NoopWindowBrightnessService : IWindowBrightnessService
{
    public bool SupportsWindowBrightness => false;

    public bool IsFollowingSystem => true;

    public void SetBrightness(double? brightness)
    {
        // No-op by design.
    }
}
