namespace Shiguang.Core.Entries;

/// <summary>
/// Aggregate writing statistics over all live (non-deleted) entries.
/// <see cref="CurrentStreak"/> counts consecutive diary days ending today,
/// or ending yesterday when nothing has been written yet today.
/// </summary>
public sealed record DiaryStatistics(
    int TotalEntries,
    int TotalDays,
    int CurrentStreak,
    int LongestStreak,
    int TotalWords);
