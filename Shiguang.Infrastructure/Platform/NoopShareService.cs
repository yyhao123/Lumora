using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IShareService"/>: platforms without a native share
/// implementation registered through <see cref="PlatformServiceOverrides"/>
/// simply report that sharing is unavailable.
/// </summary>
public sealed class NoopShareService : IShareService
{
    public Task<bool> ShareTextAsync(string title, string text, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(false);
    }
}
