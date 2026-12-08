using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// The honest default on platforms without a notification channel
/// (desktop, iOS for now): capability and permission both report
/// Unsupported, so the reminder settings hide and scheduling calls are
/// inert no-ops rather than silent lies.
/// </summary>
public sealed class NoopNotificationService : INotificationService
{
    public Task ShowAsync(string title, string message, CancellationToken cancellationToken = default)
    {
        // Native notifications need permissions and store metadata, so the default is intentionally inert.
        return Task.CompletedTask;
    }

    public NotificationCapability Capability => NotificationCapability.Unsupported;

    public NotificationPermissionState GetPermissionState() => NotificationPermissionState.Unsupported;

    public Task<NotificationPermissionState> RequestPermissionAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(NotificationPermissionState.Unsupported);

    public void UpdateReminderAlarms(IReadOnlyList<ReminderAlarm> alarms)
    {
        // No alarm channel on this platform; the desired set is dropped by design.
    }
}
