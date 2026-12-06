using Shiguang.Core.Entities;
using Shiguang.Core.Entries;

namespace Shiguang.Core.Repositories;

// Storage abstraction keeps ViewModels independent from SQLite and platform details.
// All list methods exclude soft-deleted entries and order pinned entries
// first, then most recently updated first.
public interface IDiaryRepository
{
    Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The (single) diary book every entry belongs to, created on first
    /// use exactly like entry saves create it. Used by the book info page.
    /// </summary>
    Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default);

    Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deleted entries (the recycle bin), most recently deleted first.
    /// This is the only list method that returns deleted rows.
    /// </summary>
    Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears an entry's soft-delete marker so it returns to the live
    /// lists (and the search index). A no-op for live or missing entries.
    /// </summary>
    Task RestoreAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Irreversibly deletes a soft-deleted entry: its row, tag links,
    /// attachment records and search-index entry are all removed. Only
    /// recycled entries can be purged — a live entry is left untouched,
    /// so callers must soft-delete first.
    /// </summary>
    Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default);
}
