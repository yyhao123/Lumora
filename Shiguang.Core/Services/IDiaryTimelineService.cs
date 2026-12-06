using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiaryTimelineService
{
    /// <summary>Live entries grouped by DiaryDate, newest date first (the eDiary-style timeline stream).</summary>
    Task<IReadOnlyList<DiaryTimelineDay>> GetTimelineAsync(CancellationToken cancellationToken = default);
}
