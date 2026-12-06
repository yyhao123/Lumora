using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IScreenProtectionService"/> for platforms without
/// a native implementation registered: capture protection simply does
/// not engage (desktop keeps its normal screenshot behavior; the vault's
/// encryption and auto-lock are unaffected).
/// </summary>
public sealed class NoopScreenProtectionService : IScreenProtectionService
{
    public void SetProtected(bool isProtected)
    {
        // No-op by design.
    }
}
