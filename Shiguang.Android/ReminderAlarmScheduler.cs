using System;
using System.Collections.Generic;
using System.Linq;
using Android.App;
using Android.Content;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// The AlarmManager half of the retention reminders: arms each
/// <see cref="ReminderKind"/> as a one-shot daily alarm and disarms
/// the kinds the desired set does not carry. The route is deliberately
/// the inexact one — <see cref="AlarmManager.SetAndAllowWhileIdle"/> —
/// so the feature needs no SCHEDULE_EXACT_ALARM permission: a writing
/// reminder that lands a few minutes late inside a doze window is
/// worth exactly as much as a punctual one. Alarms are one-shot by
/// design; the broadcast receiver re-applies the desired set after
/// every firing, which is what makes them daily.
/// </summary>
internal static class ReminderAlarmScheduler
{
    public const string ActionWriting = "com.shiguang.app.reminder.WRITING";
    public const string ActionOnThisDay = "com.shiguang.app.reminder.ON_THIS_DAY";

    private const int WritingRequestCode = 4201;
    private const int OnThisDayRequestCode = 4202;

    /// <summary>Arms exactly the given alarms and disarms every other reminder kind.</summary>
    public static void Apply(Context context, IReadOnlyList<ReminderAlarm> alarms)
    {
        foreach (var kind in new[] { ReminderKind.Writing, ReminderKind.OnThisDay })
        {
            var alarm = alarms.FirstOrDefault(candidate => candidate.Kind == kind);
            if (alarm is null)
            {
                Cancel(context, kind);
            }
            else
            {
                Arm(context, kind, alarm.TimeOfDay);
            }
        }
    }

    public static void Arm(Context context, ReminderKind kind, TimeOnly timeOfDay)
    {
        try
        {
            if (context.GetSystemService(Context.AlarmService) is not AlarmManager alarmManager)
            {
                return;
            }

            var trigger = ReminderPolicy.ComputeNextTrigger(DateTime.Now, timeOfDay);
            var triggerMillis = new DateTimeOffset(trigger).ToUnixTimeMilliseconds();
            alarmManager.SetAndAllowWhileIdle(AlarmType.RtcWakeup, triggerMillis, BuildPendingIntent(context, kind));

            // Success marker (failures already log below): without it,
            // "the alarm never went off" cannot be told apart from
            // "the alarm was never armed" in the early log.
            EarlyLog.Mark(context, $"reminder-scheduler: armed {kind} for {trigger:yyyy-MM-dd HH:mm:ss} (timeOfDay={timeOfDay})");
        }
        catch (Exception ex)
        {
            // Scheduling must never take the app down with it; the next
            // settings change or app start re-applies the desired set.
            EarlyLog.Mark(context, $"reminder-scheduler: arm {kind} FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    public static void Cancel(Context context, ReminderKind kind)
    {
        try
        {
            if (context.GetSystemService(Context.AlarmService) is not AlarmManager alarmManager)
            {
                return;
            }

            var pendingIntent = BuildPendingIntent(context, kind);
            alarmManager.Cancel(pendingIntent);
            pendingIntent.Cancel();
        }
        catch (Exception ex)
        {
            EarlyLog.Mark(context, $"reminder-scheduler: cancel {kind} FAILED: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static PendingIntent BuildPendingIntent(Context context, ReminderKind kind)
    {
        var intent = new Intent(context, typeof(ReminderBroadcastReceiver));
        intent.SetAction(kind == ReminderKind.Writing ? ActionWriting : ActionOnThisDay);
        var requestCode = kind == ReminderKind.Writing ? WritingRequestCode : OnThisDayRequestCode;
        return PendingIntent.GetBroadcast(
            context,
            requestCode,
            intent,
            PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable)!;
    }
}
