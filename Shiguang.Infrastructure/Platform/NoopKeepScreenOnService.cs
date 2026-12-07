using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IKeepScreenOnService"/> for platforms without a
/// native implementation: the OS power policy stays in charge.
/// </summary>
public sealed class NoopKeepScreenOnService : IKeepScreenOnService
{
    public void SetKeepScreenOn(bool keepOn)
    {
        // No-op by design.
    }
}
