using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiaryArchiveService
{
    Task<IReadOnlyList<DiaryArchiveNode>> GetArchiveAsync(
        IReadOnlyList<Shiguang.Core.Entities.DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default);
}
