using Shiguang.Core.Entities;
using Shiguang.Core.Platform;

namespace Shiguang.Tests;

/// <summary>
/// The retention reminders' decision matrix, pinned as pure logic: the
/// next trigger is always strictly in the future, the writing reminder
/// is silent on written days, the on-this-day push is silent without a
/// past-year entry, the desired-alarm set follows the two switches,
/// and both notification bodies compose from their facts (custom text
/// wins; the streak line joins the default copy at 2+ days; the
/// on-this-day copy distinguishes one source year from several).
/// </summary>
public sealed class ReminderPolicyTests
{
    [Fact]
    public void NextTrigger_BeforeTodaysTime_FiresToday()
    {
        var now = new DateTime(2026, 12, 8, 7, 30, 0);

        var trigger = ReminderPolicy.ComputeNextTrigger(now, new TimeOnly(21, 0));

        Assert.Equal(new DateTime(2026, 12, 8, 21, 0, 0), trigger);
    }

    [Fact]
    public void NextTrigger_AfterTodaysTime_RollsToTomorrow()
    {
        var now = new DateTime(2026, 12, 8, 21, 30, 0);

        var trigger = ReminderPolicy.ComputeNextTrigger(now, new TimeOnly(21, 0));

        Assert.Equal(new DateTime(2026, 12, 9, 21, 0, 0), trigger);
    }

    [Fact]
    public void NextTrigger_ExactlyAtTheTime_RollsToTomorrow()
    {
        // "Strictly after": an alarm computed at its own fire time must
        // not fire immediately — it belongs to the next day.
        var now = new DateTime(2026, 12, 8, 8, 0, 0);

        var trigger = ReminderPolicy.ComputeNextTrigger(now, new TimeOnly(8, 0));

        Assert.Equal(new DateTime(2026, 12, 9, 8, 0, 0), trigger);
    }

    [Fact]
    public void NextTrigger_MidnightTime_FromLateEvening_RollsToTomorrow()
    {
        var now = new DateTime(2026, 12, 8, 23, 59, 30);

        var trigger = ReminderPolicy.ComputeNextTrigger(now, new TimeOnly(0, 0));

        Assert.Equal(new DateTime(2026, 12, 9, 0, 0, 0), trigger);
    }

    [Theory]
    [InlineData(-30, 0, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(1260, 21, 0)]
    [InlineData(1439, 23, 59)]
    [InlineData(1440, 23, 59)]
    [InlineData(5000, 23, 59)]
    public void TimeOfDayFromMinutes_ClampsIntoTheDay(int minutes, int expectedHour, int expectedMinute)
    {
        Assert.Equal(new TimeOnly(expectedHour, expectedMinute), ReminderPolicy.TimeOfDayFromMinutes(minutes));
    }

    [Fact]
    public void DesiredAlarms_BothOff_IsEmpty()
    {
        var alarms = ReminderPolicy.DesiredAlarms(
            writingEnabled: false, writingTimeMinutes: 1260,
            onThisDayEnabled: false, onThisDayTimeMinutes: 480);

        Assert.Empty(alarms);
    }

    [Fact]
    public void DesiredAlarms_BothOn_CarriesEachKindAtItsOwnTime()
    {
        var alarms = ReminderPolicy.DesiredAlarms(
            writingEnabled: true, writingTimeMinutes: 1260,
            onThisDayEnabled: true, onThisDayTimeMinutes: 480);

        Assert.Equal(
            [
                new ReminderAlarm(ReminderKind.Writing, new TimeOnly(21, 0)),
                new ReminderAlarm(ReminderKind.OnThisDay, new TimeOnly(8, 0)),
            ],
            alarms);
    }

    [Fact]
    public void DesiredAlarms_WritingOnly_ExcludesOnThisDay()
    {
        var alarms = ReminderPolicy.DesiredAlarms(
            writingEnabled: true, writingTimeMinutes: 1200,
            onThisDayEnabled: false, onThisDayTimeMinutes: 480);

        Assert.Equal([new ReminderAlarm(ReminderKind.Writing, new TimeOnly(20, 0))], alarms);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)] // the定版 rule: already written today → silence
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void ShouldPostWritingReminder_OnlyWhenEnabledAndUnwritten(bool enabled, bool writtenToday, bool expected)
    {
        Assert.Equal(expected, ReminderPolicy.ShouldPostWritingReminder(enabled, writtenToday));
    }

    [Fact]
    public void SummarizeOnThisDay_NoEntries_IsNull()
    {
        Assert.Null(ReminderPolicy.SummarizeOnThisDay([], new DateOnly(2026, 12, 8)));
    }

    [Fact]
    public void SummarizeOnThisDay_SingleYear_ReportsThatYear()
    {
        var entries = new[]
        {
            Entry(new DateOnly(2023, 12, 8)),
            Entry(new DateOnly(2023, 12, 8)),
        };

        var digest = ReminderPolicy.SummarizeOnThisDay(entries, new DateOnly(2026, 12, 8));

        Assert.NotNull(digest);
        Assert.Equal(2, digest.TotalCount);
        Assert.Equal(1, digest.DistinctYears);
        Assert.Equal(3, digest.NewestYearsAgo);
        Assert.Equal(2, digest.NewestYearCount);
    }

    [Fact]
    public void SummarizeOnThisDay_SeveralYears_CountsAcrossAndPicksNewest()
    {
        var entries = new[]
        {
            Entry(new DateOnly(2020, 12, 8)),
            Entry(new DateOnly(2023, 12, 8)),
            Entry(new DateOnly(2025, 12, 8)),
            Entry(new DateOnly(2025, 12, 8)),
        };

        var digest = ReminderPolicy.SummarizeOnThisDay(entries, new DateOnly(2026, 12, 8));

        Assert.NotNull(digest);
        Assert.Equal(4, digest.TotalCount);
        Assert.Equal(3, digest.DistinctYears);
        Assert.Equal(1, digest.NewestYearsAgo);
        Assert.Equal(2, digest.NewestYearCount);
    }

    [Fact]
    public void WritingBody_CustomTextWinsVerbatim()
    {
        Assert.Equal("写日记啦", ReminderPolicy.ComposeWritingReminderBody(" 写日记啦 ", currentStreak: 9));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void WritingBody_BlankCustomTextFallsBackToDefault(string? customText)
    {
        Assert.Equal(
            ReminderPolicy.DefaultWritingReminderText,
            ReminderPolicy.ComposeWritingReminderBody(customText, currentStreak: 0));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(12, true)]
    public void WritingBody_StreakLineJoinsTheDefaultCopyAtTwoDays(int streak, bool expectStreakLine)
    {
        var body = ReminderPolicy.ComposeWritingReminderBody(null, streak);

        Assert.Equal(expectStreakLine, body.Contains($"连写 {streak} 天"));
        Assert.StartsWith(ReminderPolicy.DefaultWritingReminderText, body);
    }

    [Fact]
    public void OnThisDayBody_SingleYear_UsesTheYearsAgoPhrasing()
    {
        var body = ReminderPolicy.ComposeOnThisDayBody(new OnThisDayDigest(
            TotalCount: 2, DistinctYears: 1, NewestYearsAgo: 3, NewestYearCount: 2));

        Assert.Equal("3 年前的今天，你写过 2 篇日记，回去看看吧。", body);
    }

    [Fact]
    public void OnThisDayBody_SeveralYears_UsesTheTotalPhrasing()
    {
        var body = ReminderPolicy.ComposeOnThisDayBody(new OnThisDayDigest(
            TotalCount: 5, DistinctYears: 3, NewestYearsAgo: 1, NewestYearCount: 2));

        Assert.Equal("往年的今天，你一共写过 5 篇日记，回去看看吧。", body);
    }

    private static DiaryEntry Entry(DateOnly date) => new() { DiaryDate = date };
}
