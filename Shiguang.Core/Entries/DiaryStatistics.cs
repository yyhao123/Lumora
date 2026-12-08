namespace Shiguang.Core.Entries;

/// <summary>
/// Aggregate writing statistics over all live (non-deleted) entries.
/// <see cref="CurrentStreak"/> counts consecutive diary days ending today,
/// or ending yesterday when nothing has been written yet today.
/// <see cref="HasEntryToday"/> separates those two cases, which the
/// streak number alone cannot: the streak banner's copy ("keep it up"
/// vs "don't let it break") depends on it.
/// </summary>
public sealed record DiaryStatistics(
    int TotalEntries,
    int TotalDays,
    int CurrentStreak,
    int LongestStreak,
    int TotalWords,
    bool HasEntryToday = false);
