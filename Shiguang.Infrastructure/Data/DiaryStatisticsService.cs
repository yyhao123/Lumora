using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Writing statistics computed from the live entries (the repository already
/// excludes soft-deleted rows and maintains WordCount on save).
/// </summary>
public sealed class DiaryStatisticsService : IDiaryStatisticsService
{
    private readonly IDiaryRepository _diaryRepository;

    public DiaryStatisticsService(IDiaryRepository diaryRepository)
    {
        _diaryRepository = diaryRepository;
    }

    public async Task<DiaryStatistics> GetStatisticsAsync(
        DateOnly today,
        IReadOnlyList<DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default)
    {
        // Metadata only: counts/streaks/word totals never need a body.
        var entries = snapshot
            ?? await _diaryRepository.ListDiaryEntryMetadataAsync(cancellationToken).ConfigureAwait(false);
        var days = entries.Select(entry => entry.DiaryDate).ToHashSet();

        return new DiaryStatistics(
            TotalEntries: entries.Count,
            TotalDays: days.Count,
            CurrentStreak: ComputeCurrentStreak(days, today),
            LongestStreak: ComputeLongestStreak(days),
            TotalWords: entries.Sum(entry => entry.WordCount),
            HasEntryToday: days.Contains(today));
    }

    public async Task<IReadOnlyList<DiaryEntry>> GetOnThisDayAsync(
        DateOnly today,
        IReadOnlyList<DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default)
    {
        // Metadata only: surfaces render title/date and hydrate the
        // one entry the user actually opens.
        var entries = snapshot
            ?? await _diaryRepository.ListDiaryEntryMetadataAsync(cancellationToken).ConfigureAwait(false);
        return entries
            .Where(entry => entry.DiaryDate.Month == today.Month
                && entry.DiaryDate.Day == today.Day
                && entry.DiaryDate.Year < today.Year)
            .OrderByDescending(entry => entry.DiaryDate)
            .ThenByDescending(entry => entry.UpdatedAt)
            .ToArray();
    }

    /// <summary>
    /// Consecutive diary days ending today — or ending yesterday when today
    /// has no entry yet (the streak is still alive until the day is over).
    /// </summary>
    internal static int ComputeCurrentStreak(IReadOnlySet<DateOnly> days, DateOnly today)
    {
        var end = days.Contains(today) ? today : today.AddDays(-1);
        if (!days.Contains(end))
        {
            return 0;
        }

        var streak = 0;
        for (var day = end; days.Contains(day); day = day.AddDays(-1))
        {
            streak++;
        }

        return streak;
    }

    internal static int ComputeLongestStreak(IReadOnlySet<DateOnly> days)
    {
        var longest = 0;
        var current = 0;
        DateOnly? previous = null;
        foreach (var day in days.OrderBy(day => day))
        {
            current = previous is { } prev && day == prev.AddDays(1) ? current + 1 : 1;
            longest = Math.Max(longest, current);
            previous = day;
        }

        return longest;
    }
}
