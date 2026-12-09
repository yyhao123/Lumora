using System;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;
using Shiguang.App.Localization;

// NotificationChannel is API 26+; its only touchpoint sits behind an
// explicit OperatingSystem.IsAndroidVersionAtLeast(26) runtime guard,
// so the platform-compat analyzer's static warning is a false positive
// here — same pattern as AndroidBiometricUnlockService.
#pragma warning disable CA1416
// CS8602: the generated resource designer's Mipmap accessor and
// NotificationManagerCompat.From carry nullable annotations the
// platform does not honor in practice; both dereferences sit inside
// Post's try/catch, which logs and swallows any failure regardless.
#pragma warning disable CS8602

namespace Shiguang.Android;

/// <summary>
/// Notification construction for the retention reminders, shared by
/// the immediate-post service method and the alarm broadcast receiver:
/// two channels (writing reminder / on-this-day), the app icon as the
/// small icon, an auto-cancel tap that opens MainActivity — carrying
/// the on-this-day target extra for the memory push, which the
/// activity forwards to the shell's review segment through
/// NotificationDeepLink.
/// </summary>
internal static class ReminderNotifier
{
    public const string WritingChannelId = "writing_reminder";
    public const string OnThisDayChannelId = "on_this_day";

    public const string TargetExtra = "com.shiguang.app.extra.TARGET";
    public const string TargetOnThisDay = "on-this-day";

    public const int WritingNotificationId = 5001;
    public const int OnThisDayNotificationId = 5002;

    /// <summary>Creates both channels (idempotent; a no-op below API 26, where channels do not exist).</summary>
    public static void EnsureChannels(Context context)
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            {
                return;
            }

            if (context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
            {
                return;
            }

            var localizer = LocalizationBootstrap.Ensure();
            manager.CreateNotificationChannel(new NotificationChannel(
                WritingChannelId, localizer.GetString("Reminder.Writing.Title"), NotificationImportance.Default));
            manager.CreateNotificationChannel(new NotificationChannel(
                OnThisDayChannelId, localizer.GetString("Reminder.OnThisDay.Title"), NotificationImportance.Default));
        }
        catch
        {
            // Channel creation repeats on every post; a failure here is
            // retried then, and must never block the caller.
        }
    }

    /// <summary>Posts one reminder notification; best effort, never throws.</summary>
    public static void Post(Context context, string channelId, int notificationId, string title, string body, string? target)
    {
        try
        {
            EnsureChannels(context);

            var intent = new Intent(context, typeof(MainActivity));
            intent.AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            if (target is not null)
            {
                intent.PutExtra(TargetExtra, target);
            }

            var pendingIntent = PendingIntent.GetActivity(
                context,
                notificationId,
                intent,
                PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable);

            var notification = new NotificationCompat.Builder(context, channelId)
                .SetSmallIcon(Resource.Mipmap.ic_launcher)
                .SetContentTitle(title)
                .SetContentText(body)
                .SetStyle(new NotificationCompat.BigTextStyle().BigText(body))
                .SetAutoCancel(true)
                .SetContentIntent(pendingIntent)
                .SetPriority(NotificationCompat.PriorityDefault)
                .Build();

            // Pre-post snapshot: a denied permission makes the system
            // drop the notification silently (no exception, no log),
            // so the enabled/permission state is recorded on every
            // post to make that failure mode visible after the fact.
            var manager = NotificationManagerCompat.From(context);
            var permission = OperatingSystem.IsAndroidVersionAtLeast(33)
                ? ContextCompat.CheckSelfPermission(context, "android.permission.POST_NOTIFICATIONS") == Permission.Granted
                    ? "granted"
                    : "denied"
                : "n/a-pre33";
            EarlyLog.Mark(
                context,
                $"reminder-notifier: posting {notificationId} channel={channelId} " +
                $"notificationsEnabled={manager.AreNotificationsEnabled()} postNotifications={permission}");
            manager.Notify(notificationId, notification);
        }
        catch (Exception ex)
        {
            EarlyLog.Mark(context, $"reminder-notifier: post {notificationId} FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
