using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiarySearchService
{
    Task<IReadOnlyList<DiarySearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default);

    /// <summary>Keyword search combined with structured filters; results are ordered by diary date, newest first.</summary>
    Task<IReadOnlyList<DiarySearchResult>> SearchAsync(DiarySearchQuery query, CancellationToken cancellationToken = default);
}
