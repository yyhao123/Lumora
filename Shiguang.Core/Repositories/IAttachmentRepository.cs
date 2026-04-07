using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

public interface IAttachmentRepository
{
    Task<IReadOnlyList<DiaryAttachment>> ListByEntryAsync(Guid entryId, CancellationToken cancellationToken = default);

    Task SaveAsync(DiaryAttachment attachment, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
