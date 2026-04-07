using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiarySearchService
{
    Task<IReadOnlyList<DiarySearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default);
}
