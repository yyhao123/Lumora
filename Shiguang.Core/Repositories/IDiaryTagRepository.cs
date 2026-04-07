using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

public interface IDiaryTagRepository
{
    Task<IReadOnlyList<DiaryTag>> ListAsync(CancellationToken cancellationToken = default);

    Task AssignAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default);

    Task RemoveAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default);
}
