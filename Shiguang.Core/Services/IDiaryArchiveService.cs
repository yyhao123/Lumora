using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiaryArchiveService
{
    Task<IReadOnlyList<DiaryArchiveNode>> GetArchiveAsync(CancellationToken cancellationToken = default);
}
