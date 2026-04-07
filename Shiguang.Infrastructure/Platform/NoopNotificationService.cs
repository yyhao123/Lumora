using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

public sealed class NoopNotificationService : INotificationService
{
    public Task ShowAsync(string title, string message, CancellationToken cancellationToken = default)
    {
        // Native notifications need permissions and store metadata, so the default is intentionally inert.
        return Task.CompletedTask;
    }
}
