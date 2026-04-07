using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

// Storage abstraction keeps ViewModels independent from SQLite and platform details.
public interface IDiaryRepository
{
    Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default);

    Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
