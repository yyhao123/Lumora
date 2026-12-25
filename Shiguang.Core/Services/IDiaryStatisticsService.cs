using Shiguang.Core.Entities;
using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiaryStatisticsService
{
    /// <summary>Statistics as of <paramref name="today"/> (the date streaks are anchored to).</summary>
    Task<DiaryStatistics> GetStatisticsAsync(
        DateOnly today,
        IReadOnlyList<Shiguang.Core.Entities.DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Entries written on the same month/day as <paramref name="today"/> in
    /// earlier years ("On this day"), newest date first. Entries dated
    /// <paramref name="today"/> itself are not included.
    /// </summary>
    Task<IReadOnlyList<DiaryEntry>> GetOnThisDayAsync(
        DateOnly today,
        IReadOnlyList<DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default);
}
