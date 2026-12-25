using System;
using System.IO;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Shiguang.App.Localization;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Android;

/// <summary>
/// The firing end of the retention reminders. Two custom actions are
/// the daily alarms (writing reminder / on-this-day push); three
/// system actions (boot completed, clock set, time zone changed)
/// only re-apply the desired schedule, because the OS drops alarms
/// across reboots and a wall-clock jump invalidates computed trigger
/// instants.
/// <para>
/// The receiver cannot use the app's DI container — the system may
/// have started this process just for it — so it builds the data
/// services directly over the shared database (StorageOptions'
/// one location formula). All decisions are ReminderPolicy's; this
/// class only gathers the facts (settings, today's entries, the
/// on-this-day list, the streak), posts through ReminderNotifier, and
/// re-arms: the alarms are one-shot, so applying the desired set at
/// the end of every firing is what makes them daily. Work runs off
/// the broadcast thread under GoAsync, and every failure lands in the
/// early log instead of crashing a system-delivered broadcast.
/// </para>
/// </summary>
[BroadcastReceiver(Enabled = true, Exported = false)]
[IntentFilter(
    [
        ReminderAlarmScheduler.ActionWriting,
        ReminderAlarmScheduler.ActionOnThisDay,
        "android.intent.action.BOOT_COMPLETED",
        "android.intent.action.TIME_SET",
        "android.intent.action.TIMEZONE_CHANGED",
    ])]
public sealed class ReminderBroadcastReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.Action is not { } action)
        {
            return;
        }

        // Entry marker: its absence at the expected firing time is
        // what proves the alarm/OS delivery never reached the app, as
        // opposed to a decision or posting failure further down.
        EarlyLog.Mark(context, $"reminder-receiver: received action={action}");

        var pendingResult = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await HandleAsync(context, action);
            }
            catch (Exception ex)
            {
                EarlyLog.Mark(context, $"reminder-receiver: {action} FAILED: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                pendingResult?.Finish();
            }
        });
    }

    private static async Task HandleAsync(Context context, string action)
    {
        // Defensive: Application.OnCreate normally pins this first,
        // but an alarm can be the first thing this process does —
        // never open the old private database after the move.
        AndroidDataDirectory.ResolveAndPin(context);
        var options = StorageOptions.CreateDefault();
        if (!File.Exists(options.DatabasePath))
        {
            // Startup owns creation and upgrade of the data package.
            return;
        }

        var settings = new SqliteSettingsService(options);
        LocalizationBootstrap.Ensure();
        var language = await settings.GetAsync(SettingKeys.UiLanguage, "zh");
        if (Enum.TryParse<FuX.Core.Aot.Localization.LanguageType>(language, out var selected))
        {
            FuX.Core.Aot.Localization.LocalizationService.Instance.SetLanguage(selected);
        }

        var writingEnabled = await settings.GetAsync(
            SettingKeys.ReminderWritingEnabled, SettingKeys.DefaultReminderEnabled);
        var writingMinutes = await settings.GetAsync(
            SettingKeys.ReminderWritingTimeMinutes, SettingKeys.DefaultWritingReminderTimeMinutes);
        var onThisDayEnabled = await settings.GetAsync(
            SettingKeys.ReminderOnThisDayEnabled, SettingKeys.DefaultReminderEnabled);
        var onThisDayMinutes = await settings.GetAsync(
            SettingKeys.ReminderOnThisDayTimeMinutes, SettingKeys.DefaultOnThisDayReminderTimeMinutes);

        if (action == ReminderAlarmScheduler.ActionWriting && writingEnabled)
        {
            await FireWritingReminderAsync(context, settings, options);
        }
        else if (action == ReminderAlarmScheduler.ActionOnThisDay && onThisDayEnabled)
        {
            await FireOnThisDayAsync(context, options);
        }

        // Re-apply on EVERY receive: boot/time changes rebuild the
        // schedule from the persisted settings, and an alarm firing
        // re-arms its own next-day instance (or disarms a kind the
        // user switched off while an alarm was still outstanding).
        ReminderAlarmScheduler.Apply(
            context,
            ReminderPolicy.DesiredAlarms(writingEnabled, writingMinutes, onThisDayEnabled, onThisDayMinutes));
    }

    private static async Task FireWritingReminderAsync(Context context, ISettingsService settings, StorageOptions options)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var repository = new SqliteDiaryRepository(options);
        var writtenToday = (await ((Shiguang.Core.Repositories.IDiaryRepository)repository)
            .ListDiaryEntriesByDateAsync(today)).Count > 0;
        if (!ReminderPolicy.ShouldPostWritingReminder(enabled: true, writtenToday))
        {
            EarlyLog.Mark(context, "reminder-receiver: writing reminder skipped (today already written)");
            return;
        }

        var statistics = new DiaryStatisticsService(repository);
        var streak = (await statistics.GetStatisticsAsync(today)).CurrentStreak;
        var customText = await settings.GetAsync(SettingKeys.ReminderWritingText, string.Empty);
        ReminderNotifier.Post(
            context,
            ReminderNotifier.WritingChannelId,
            ReminderNotifier.WritingNotificationId,
            ReminderPolicy.WritingNotificationTitle(),
            ReminderPolicy.ComposeWritingReminderBody(customText, streak),
            target: null);
        EarlyLog.Mark(context, $"reminder-receiver: writing reminder posted (streak={streak})");
    }

    private static async Task FireOnThisDayAsync(Context context, StorageOptions options)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var statistics = new DiaryStatisticsService(new SqliteDiaryRepository(options));
        var entries = await statistics.GetOnThisDayAsync(today);
        var digest = ReminderPolicy.SummarizeOnThisDay(entries, today);
        if (digest is null)
        {
            EarlyLog.Mark(context, "reminder-receiver: on-this-day push skipped (no past-year entry today)");
            return;
        }

        ReminderNotifier.Post(
            context,
            ReminderNotifier.OnThisDayChannelId,
            ReminderNotifier.OnThisDayNotificationId,
            ReminderPolicy.OnThisDayNotificationTitle(),
            ReminderPolicy.ComposeOnThisDayBody(digest),
            target: ReminderNotifier.TargetOnThisDay);
        EarlyLog.Mark(context, $"reminder-receiver: on-this-day push posted (entries={digest.TotalCount}, years={digest.DistinctYears})");
    }
}
