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

    private static readonly Dictionary<string, string> MoodKeys = new(StringComparer.Ordinal)
    {
        ["开心"] = "Diary.Mood.Happy",
        ["平静"] = "Diary.Mood.Calm",
        ["难过"] = "Diary.Mood.Sad",
        ["疲惫"] = "Diary.Mood.Tired",
        ["兴奋"] = "Diary.Mood.Excited",
        ["焦虑"] = "Diary.Mood.Anxious",
    };

    private static readonly Dictionary<string, string> WeatherKeys = new(StringComparer.Ordinal)
    {
        ["晴"] = "Diary.Weather.Sunny",
        ["多云"] = "Diary.Weather.Cloudy",
        ["阴"] = "Diary.Weather.Overcast",
        ["雨"] = "Diary.Weather.Rain",
        ["雪"] = "Diary.Weather.Snow",
        ["风"] = "Diary.Weather.Wind",
    };

    public static string Title(IFuXLocalizer localizer, string? title)
    {
        return string.IsNullOrWhiteSpace(title) || title == UntitledSentinel
            ? localizer.GetString("Diary.Untitled")
            : title;
    }

    public static string Mood(IFuXLocalizer localizer, string stored) =>
        Map(localizer, stored, MoodKeys);

    public static string Weather(IFuXLocalizer localizer, string stored) =>
        Map(localizer, stored, WeatherKeys);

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

    private static string Map(IFuXLocalizer localizer, string stored, Dictionary<string, string> keys)
    {
        return keys.TryGetValue(stored, out var key) ? localizer.GetString(key) : stored;
    }
}
