using System.Globalization;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entries;

namespace Shiguang.App.Localization;

/// <summary>
/// Desktop display formatting. Stored diary values (titles, moods, weather)
/// are not rewritten; this only maps them for the current language.
/// "Untitled" stays the stored sentinel so existing rows and the mobile
/// blank-title check keep working.
/// </summary>
public static class UiFormat
{
    public const string UntitledSentinel = "Untitled";

    public static string Title(IFuXLocalizer localizer, string? title)
    {
        return string.IsNullOrWhiteSpace(title) || title == UntitledSentinel
            ? localizer.GetString("Diary.Untitled")
            : title;
    }

    public static string Mood(IFuXLocalizer localizer, string stored) =>
        Map(localizer, DiaryMoods.ResourceKey(stored), stored);

    public static string Weather(IFuXLocalizer localizer, string stored) =>
        Map(localizer, DiaryWeathers.ResourceKey(stored), stored);

    public static string Date(IFuXLocalizer localizer, DateOnly date) =>
        localizer.GetFormatString("Format.Date", date.ToDateTime(TimeOnly.MinValue));

    public static string DateTime(IFuXLocalizer localizer, DateTimeOffset value) =>
        localizer.GetFormatString("Format.DateTime", value.LocalDateTime);

    public static string DateWithWeekday(IFuXLocalizer localizer, DateOnly date)
    {
        var day = date.ToDateTime(TimeOnly.MinValue);
        var weekday = Culture(localizer).DateTimeFormat.GetDayName(day.DayOfWeek);
        return localizer.GetFormatString("Format.DateWithWeekday", day, weekday);
    }

    /// <summary>Short weekday name （周六 / Sat) for the mobile editor top bar.</summary>
    public static string WeekdayShort(IFuXLocalizer localizer, DateOnly date) =>
        Culture(localizer).DateTimeFormat.GetAbbreviatedDayName(date.DayOfWeek);

    public static string Month(IFuXLocalizer localizer, DateOnly month) =>
        localizer.GetFormatString("Format.Month", month.ToDateTime(TimeOnly.MinValue));

    /// <summary>
    /// Shortest weekday names in DayOfWeek order, Sunday first, matching the
    /// desktop month grid.
    /// </summary>
    public static IReadOnlyList<string> WeekdayHeaders(IFuXLocalizer localizer)
    {
        var names = Culture(localizer).DateTimeFormat.ShortestDayNames;
        return [.. Enumerable.Range(0, 7).Select(index => names[index])];
    }

    private static CultureInfo Culture(IFuXLocalizer localizer) =>
        localizer.CurrentLanguage.GetCultureInfo();

    private static string Map(IFuXLocalizer localizer, string? key, string stored) =>
        key is null ? stored : localizer.GetString(key);
}
