using System.Globalization;

namespace Shiguang.Core.Services;

/// <summary>
/// Formats a Gregorian date as a Chinese lunar date string in the eDiary
/// style — "丙午 马年 二月廿六" (sexagenary year, zodiac animal, lunar month
/// and day; leap months are prefixed 闰）. Pure wrapper over
/// <see cref="ChineseLunisolarCalendar"/>; dates outside that calendar's
/// supported range (1901-02-19 … 2101-01-28) yield an empty string.
/// </summary>
public static class LunarDateText
{
    // GetCelestialStem / GetTerrestrialBranch are 1-based.
    private static readonly string[] CelestialStems = ["甲", "乙", "丙", "丁", "戊", "己", "庚", "辛", "壬", "癸"];

    private static readonly string[] TerrestrialBranches = ["子", "丑", "寅", "卯", "辰", "巳", "午", "未", "申", "酉", "戌", "亥"];

    private static readonly string[] ZodiacAnimals = ["鼠", "牛", "虎", "兔", "龙", "蛇", "马", "羊", "猴", "鸡", "狗", "猪"];

    private static readonly string[] MonthNames =
        ["正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月"];

    private static readonly string[] DayNames =
    [
        "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
        "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
        "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十"
    ];

    public static string Format(DateOnly date)
    {
        var calendar = new ChineseLunisolarCalendar();
        var dateTime = date.ToDateTime(TimeOnly.MinValue);
        if (dateTime < calendar.MinSupportedDateTime || dateTime > calendar.MaxSupportedDateTime)
        {
            return string.Empty;
        }

        var sexagenaryYear = calendar.GetSexagenaryYear(dateTime);
        var stem = CelestialStems[calendar.GetCelestialStem(sexagenaryYear) - 1];
        var branchIndex = calendar.GetTerrestrialBranch(sexagenaryYear) - 1;
        var branch = TerrestrialBranches[branchIndex];
        var animal = ZodiacAnimals[branchIndex];

        // GetMonth returns the position in the year's month sequence, which
        // counts a leap month as its own slot: in a leap year every month
        // from the leap month on is shifted by one.
        var lunarYear = calendar.GetYear(dateTime);
        var monthSequence = calendar.GetMonth(dateTime);
        var leapMonthSequence = calendar.GetLeapMonth(lunarYear);
        var isLeapMonth = leapMonthSequence != 0 && monthSequence == leapMonthSequence;
        var month = leapMonthSequence != 0 && monthSequence >= leapMonthSequence
            ? monthSequence - 1
            : monthSequence;
        var day = calendar.GetDayOfMonth(dateTime);

        var monthText = (isLeapMonth ? "闰" : string.Empty) + MonthNames[month - 1];
        return $"{stem}{branch} {animal}年 {monthText}{DayNames[day - 1]}";
    }
}
