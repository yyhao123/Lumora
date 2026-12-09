using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;

namespace Shiguang.Core.Platform;

/// <summary>The two daily retention alarms; each is scheduled independently.</summary>
public enum ReminderKind
{
    /// <summary>The evening writing reminder (silent on days already written).</summary>
    Writing,

    /// <summary>The morning "on this day" memory push (silent when no past-year entry exists).</summary>
    OnThisDay
}

/// <summary>One daily alarm a platform scheduler should keep armed.</summary>
public sealed record ReminderAlarm(ReminderKind Kind, TimeOnly TimeOfDay);

/// <summary>
/// Factual summary of the entries written on this month/day in earlier
/// years, as the morning push's copy needs it. Built by
/// <see cref="ReminderPolicy.SummarizeOnThisDay"/>; a null digest means
/// "nothing to push".
/// </summary>
public sealed record OnThisDayDigest(
    int TotalCount,
    int DistinctYears,
    int NewestYearsAgo,
    int NewestYearCount);

/// <summary>
/// Pure decision rules for the retention reminders (daily writing
/// reminder + "on this day" morning push), kept free of UI, settings
/// storage and platform state so the whole matrix is unit-testable.
/// The rules, per the retention research sign-off:
/// <list type="bullet">
/// <item>The writing reminder never fires on a day that already has an
/// entry — nagging someone who already wrote is pure cost.</item>
/// <item>The on-this-day push only fires when at least one entry exists
/// from an earlier year on this month/day.</item>
/// <item>Each alarm is a one-shot that re-arms itself for the next day
/// after firing, so the "next trigger" is always strictly in the
/// future.</item>
/// </list>
/// The two alarms have independent switches and times (the writing
/// reminder defaults to the evening, the memory push to the morning —
/// one shared time would push the morning memory at night).
/// </summary>
public static class ReminderPolicy
{
    /// <summary>
    /// Writing-reminder copy used when the user has not customized it.
    /// Matches <c>Reminder.Writing.Default</c>. Custom text the user stored
    /// is returned verbatim and is not rewritten when the language changes.
    /// </summary>
    public const string DefaultWritingReminderText = "今天还没写日记，来记录一下今天吧。";

    public static string WritingNotificationTitle(IFuXLocalizer? localizer = null) =>
        Text(localizer).GetString("Reminder.Writing.Title");

    public static string OnThisDayNotificationTitle(IFuXLocalizer? localizer = null) =>
        Text(localizer).GetString("Reminder.OnThisDay.Title");

    /// <summary>Minutes-of-day values outside [0, 1439] clamp into range.</summary>
    public static TimeOnly TimeOfDayFromMinutes(int minutes) =>
        TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(Math.Clamp(minutes, 0, 24 * 60 - 1)));

    /// <summary>
    /// The next local moment the daily alarm at <paramref name="timeOfDay"/>
    /// should fire: today at that time when it is still ahead, otherwise
    /// tomorrow. "Strictly after" matters — an alarm computed at exactly
    /// its fire time must roll to the next day, not fire immediately.
    /// </summary>
    public static DateTime ComputeNextTrigger(DateTime nowLocal, TimeOnly timeOfDay)
    {
        var todayAt = nowLocal.Date + timeOfDay.ToTimeSpan();
        return todayAt > nowLocal ? todayAt : todayAt.AddDays(1);
    }

    /// <summary>
    /// The alarms the platform scheduler should keep armed for the given
    /// persisted switch/time values — one per enabled kind, none for a
    /// disabled kind (the scheduler disarms kinds missing from the list).
    /// </summary>
    public static IReadOnlyList<ReminderAlarm> DesiredAlarms(
        bool writingEnabled,
        int writingTimeMinutes,
        bool onThisDayEnabled,
        int onThisDayTimeMinutes)
    {
        var alarms = new List<ReminderAlarm>(2);
        if (writingEnabled)
        {
            alarms.Add(new ReminderAlarm(ReminderKind.Writing, TimeOfDayFromMinutes(writingTimeMinutes)));
        }

        if (onThisDayEnabled)
        {
            alarms.Add(new ReminderAlarm(ReminderKind.OnThisDay, TimeOfDayFromMinutes(onThisDayTimeMinutes)));
        }

        return alarms;
    }

    /// <summary>The writing reminder posts only when enabled and today is still unwritten.</summary>
    public static bool ShouldPostWritingReminder(bool enabled, bool writtenToday) =>
        enabled && !writtenToday;

    /// <summary>
    /// Summarizes the on-this-day entries (same month/day, earlier years —
    /// the caller passes exactly the statistics service's list). Returns
    /// null when there is nothing to remember, which is the push's
    /// silence condition.
    /// </summary>
    public static OnThisDayDigest? SummarizeOnThisDay(IReadOnlyList<DiaryEntry> entries, DateOnly today)
    {
        if (entries.Count == 0)
        {
            return null;
        }

        var years = entries.Select(entry => entry.DiaryDate.Year).Distinct().ToArray();
        var newestYear = years.Max();
        return new OnThisDayDigest(
            TotalCount: entries.Count,
            DistinctYears: years.Length,
            NewestYearsAgo: today.Year - newestYear,
            NewestYearCount: entries.Count(entry => entry.DiaryDate.Year == newestYear));
    }

    /// <summary>
    /// Writing-reminder body: the user's own text wins verbatim; the
    /// default copy gains a streak line once there is a streak worth
    /// protecting (2+ days) — the retention linkage between the streak
    /// display and the reminder.
    /// </summary>
    public static string ComposeWritingReminderBody(string? customText, int currentStreak, IFuXLocalizer? localizer = null)
    {
        if (!string.IsNullOrWhiteSpace(customText))
        {
            return customText.Trim();
        }

        var text = Text(localizer);
        var body = text.GetString("Reminder.Writing.Default");
        return currentStreak >= 2
            ? text.GetFormatString("Reminder.Writing.Streak", body, currentStreak)
            : body;
    }

    /// <summary>
    /// On-this-day body: a single source year reads as the research
    /// example ("3 年前的今天你写过 2 篇日记"); several years fall back
    /// to the total across them.
    /// </summary>
    public static string ComposeOnThisDayBody(OnThisDayDigest digest, IFuXLocalizer? localizer = null)
    {
        var text = Text(localizer);
        return digest.DistinctYears == 1
            ? text.GetFormatString("Reminder.OnThisDay.Single", digest.NewestYearsAgo, digest.NewestYearCount)
            : text.GetFormatString("Reminder.OnThisDay.Several", digest.TotalCount);
    }

    private static IFuXLocalizer Text(IFuXLocalizer? localizer) =>
        localizer ?? LocalizationService.Instance;
}
