using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

public interface IAttachmentRepository
{
    Task<IReadOnlyList<DiaryAttachment>> ListByEntryAsync(Guid entryId, CancellationToken cancellationToken = default);

    /// <summary>One attachment by id (attachment-card open flow), or null when it no longer exists.</summary>
    Task<DiaryAttachment?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task SaveAsync(DiaryAttachment attachment, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
