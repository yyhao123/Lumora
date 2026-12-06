using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Expected values were cross-checked against
/// System.Globalization.ChineseLunisolarCalendar's own output
/// (GetSexagenaryYear / GetCelestialStem / GetTerrestrialBranch /
/// GetMonth / GetLeapMonth) before being written down here.
/// </summary>
public sealed class LunarDateTextTests
{
    [Theory]
    // The date from the eDiary reference screenshot: 丙午 马年 二月廿六.
    [InlineData(2026, 4, 13, "丙午 马年 二月廿六")]
    // Chinese New Year 2024: 甲辰 龙年 正月初一.
    [InlineData(2024, 2, 10, "甲辰 龙年 正月初一")]
    // Chinese New Year 2025: 乙巳 蛇年 正月初一.
    [InlineData(2025, 1, 29, "乙巳 蛇年 正月初一")]
    // Chinese New Year 2026: 丙午 马年 正月初一.
    [InlineData(2026, 2, 17, "丙午 马年 正月初一")]
    // 2023 has a leap second month; 2023-03-22 is its first day.
    [InlineData(2023, 3, 22, "癸卯 兔年 闰二月初一")]
    // The regular second month of 2023 starts a month earlier.
    [InlineData(2023, 2, 20, "癸卯 兔年 二月初一")]
    public void Format_ReturnsSexagenaryZodiacAndLunarMonthDay(int year, int month, int day, string expected)
    {
        var result = LunarDateText.Format(new DateOnly(year, month, day));

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Format_ReturnsEmptyOutsideTheSupportedRange()
    {
        // ChineseLunisolarCalendar supports 1901-02-19 … 2101-01-28.
        Assert.Equal(string.Empty, LunarDateText.Format(new DateOnly(1900, 1, 1)));
        Assert.Equal(string.Empty, LunarDateText.Format(new DateOnly(2102, 1, 1)));
    }
}
