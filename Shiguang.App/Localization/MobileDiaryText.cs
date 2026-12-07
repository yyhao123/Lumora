using System.Globalization;
using FuX.Core.Aot.Localization;

namespace Shiguang.App.Localization;

/// <summary>
/// Display strings for the mobile diary stream. List rows read the
/// process localizer when they are built; the diary view-models reload
/// those rows when the language changes, so the rows themselves do not
/// subscribe.
/// </summary>
public static class MobileDiaryText
{
    public static string Month(IFuXLocalizer localizer, int year, int month) =>
        localizer.GetFormatString("Format.Month", new DateTime(year, month, 1));

    public static string MonthEntries(IFuXLocalizer localizer, int year, int month, int entries) =>
        localizer.GetFormatString("Mobile.Diary.MonthEntries", Month(localizer, year, month), entries);

    public static string MonthWithExcerpts(IFuXLocalizer localizer, int year, int month, int entries, int excerpts) =>
        localizer.GetFormatString("Mobile.Diary.MonthWithExcerpts", Month(localizer, year, month), entries, excerpts);

    public static string MonthNumber(IFuXLocalizer localizer, int year, int month) =>
        localizer.GetFormatString("Mobile.Diary.MonthNumber", new DateTime(year, month, 1));

    public static string PieceCount(IFuXLocalizer localizer, int count) =>
        localizer.GetFormatString("Mobile.Diary.PieceCount", count);

    public static string Year(IFuXLocalizer localizer, int year) =>
        localizer.GetFormatString("Mobile.Diary.Year", year);

    public static string Weekday(IFuXLocalizer localizer, DayOfWeek day) =>
        Culture(localizer).DateTimeFormat.AbbreviatedDayNames[(int)day];

    public static string Footer(IFuXLocalizer localizer, DateOnly date, DateTimeOffset time) =>
        localizer.GetFormatString("Mobile.Diary.Footer", Weekday(localizer, date.DayOfWeek), time.LocalDateTime);

    public static bool ShowLunar(IFuXLocalizer localizer) =>
        localizer.CurrentLanguage == LanguageType.zh;

    private static CultureInfo Culture(IFuXLocalizer localizer) =>
        localizer.CurrentLanguage.GetCultureInfo();
}
