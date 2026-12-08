namespace Shiguang.Core.Platform;

/// <summary>Whether this platform has a local-notification channel at all.</summary>
public enum NotificationCapability
{
    /// <summary>Notifications can be posted and daily reminder alarms armed (Android).</summary>
    Supported,

    /// <summary>No channel exists here; reminder settings hide and scheduling is a no-op.</summary>
    Unsupported
}

/// <summary>
/// The runtime notification permission as the reminder settings page
/// needs it — finer than a bool because "never asked" (ask now, in
/// context) and "refused" (stay silent, point at the system settings)
/// are different conversations.
/// </summary>
public enum NotificationPermissionState
{
    /// <summary>Notifications may be posted (granted, or this OS level has no runtime permission).</summary>
    Granted,

    /// <summary>A runtime grant exists on this OS level and has not been asked for yet.</summary>
    NotRequested,

    /// <summary>The user refused (or the system revoked); reminders stay silent until this changes.</summary>
    Denied,

    /// <summary>No notification channel exists on this platform.</summary>
    Unsupported
}

/// <summary>
/// Local notifications plus the daily reminder alarms of the retention
/// batch. Android implements it over the framework NotificationManager
/// + AlarmManager (zero added packages); every other platform gets
/// <c>NoopNotificationService</c>, whose capability is permanently
/// <see cref="NotificationCapability.Unsupported"/>.
/// <para>
/// Scheduling contract: <see cref="UpdateReminderAlarms"/> is handed
/// the complete desired set (computed by
/// <see cref="ReminderPolicy.DesiredAlarms"/> from the persisted
/// settings); the implementation arms exactly those daily alarms and
/// disarms every other reminder kind. Alarms are one-shot and re-arm
/// themselves when they fire, so this method only needs calling when
/// the settings change (and once at startup, to heal any schedule the
/// OS dropped).
/// </para>
/// </summary>
public interface INotificationService
{
    /// <summary>Posts a notification immediately (best effort; permission state applies).</summary>
    Task ShowAsync(string title, string message, CancellationToken cancellationToken = default);

    /// <summary>Whether this platform can post notifications and arm reminder alarms at all.</summary>
    NotificationCapability Capability { get; }

    /// <summary>Live permission reading; cheap and safe to call whenever the settings page shows.</summary>
    NotificationPermissionState GetPermissionState();

    /// <summary>
    /// Asks the user for the runtime notification permission (only
    /// meaningful in the <see cref="NotificationPermissionState.NotRequested"/>
    /// state) and completes with the resulting state. Never throws.
    /// </summary>
    Task<NotificationPermissionState> RequestPermissionAsync(CancellationToken cancellationToken = default);

    /// <summary>Arms exactly the given daily alarms and disarms the rest. Never throws.</summary>
    void UpdateReminderAlarms(IReadOnlyList<ReminderAlarm> alarms);
}
