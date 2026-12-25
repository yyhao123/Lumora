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
    /// Entries in diary-kind directories only — the diary timeline /
    /// streak / reminder / report口径. Knowledge-directory entries
    /// are excluded; entries whose directory row is not known yet
    /// (sync race) are included so nothing silently vanishes.
    /// </summary>
    async Task<IReadOnlyList<DiaryEntry>> ListDiaryEntriesAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = await ListAsync(cancellationToken).ConfigureAwait(false);
        return entries.Where(e => e.DirectoryId == DirectoryDefaults.LifeDiaryId).ToList();
    }

    async Task<IReadOnlyList<DiaryEntry>> ListDiaryEntriesByDateAsync(
        DateOnly date, CancellationToken cancellationToken = default)
    {
        var entries = await ListDiaryEntriesAsync(cancellationToken).ConfigureAwait(false);
        return entries.Where(e => e.DiaryDate == date).ToList();
    }

    /// <summary>
    /// Metadata-only list (unlock-performance fix): same rows and
    /// order as <see cref="ListAsync"/>, but the Content column is
    /// never selected or decrypted — every returned entry has
    /// <see cref="DiaryEntry.ContentLoaded"/> = false and empty
    /// Content. List/calendar/statistics/archive/category surfaces
    /// only need metadata; decrypting every body on unlock made the
    /// wait grow linearly with library size (7 full decrypt passes
    /// at 1000 entries). Hydrate one entry via
    /// <see cref="GetByIdAsync"/> before editing it. The default
    /// implementation strips content from a full read (correct for
    /// in-memory fakes); the SQLite repository overrides it with a
    /// Content-free SELECT.
    /// </summary>
    async Task<IReadOnlyList<DiaryEntry>> ListMetadataAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = await ListAsync(cancellationToken).ConfigureAwait(false);
        return entries.Select(StripContent).ToList();
    }

    /// <summary>Diary-kind metadata only — the metadata twin of <see cref="ListDiaryEntriesAsync"/>.</summary>
    async Task<IReadOnlyList<DiaryEntry>> ListDiaryEntryMetadataAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = await ListMetadataAsync(cancellationToken).ConfigureAwait(false);
        return entries.Where(e => e.DirectoryId == DirectoryDefaults.LifeDiaryId).ToList();
    }

    /// <summary>
    /// Both metadata snapshots from ONE read: all live entries (for
    /// category counts, which span knowledge directories) and the
    /// diary-kind subset (timeline/statistics/calendar). An unlock
    /// refresh needs both; reading the library twice doubles the
    /// row-materialization cost at 10000 entries. SQLite overrides
    /// with a single Content-free SELECT plus the directory-kind
    /// filter; the default composes the two list methods.
    /// </summary>
    async Task<(IReadOnlyList<DiaryEntry> All, IReadOnlyList<DiaryEntry> Diary)>
        ListMetadataSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        var all = await ListMetadataAsync(cancellationToken).ConfigureAwait(false);
        var diary = await ListDiaryEntryMetadataAsync(cancellationToken).ConfigureAwait(false);
        return (all, diary);
    }

    /// <summary>Filtered metadata only — the metadata twin of <see cref="ListFilteredAsync"/>.</summary>
    async Task<IReadOnlyList<DiaryEntry>> ListFilteredMetadataAsync(
        DiaryListFilter filter, CancellationToken cancellationToken = default)
    {
        var entries = await ListFilteredAsync(filter, cancellationToken).ConfigureAwait(false);
        return entries.Select(StripContent).ToList();
    }

    /// <summary>
    /// Decrypted bodies for a small set of ids (first-screen snippet
    /// hydration). Ids that are missing/deleted/locked-unreadable are
    /// simply absent from the result. The default implementation
    /// reads each entry fully; SQLite overrides with one query.
    /// </summary>
    async Task<IReadOnlyDictionary<Guid, DiaryEntry>> GetByIdsAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, DiaryEntry>();
        foreach (var id in ids)
        {
            var entry = await GetByIdAsync(id, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
            {
                result[id] = entry;
            }
        }

        return result;
    }

    /// <summary>Shallow copy with the body removed and <see cref="DiaryEntry.ContentLoaded"/> cleared.</summary>
    static DiaryEntry StripContent(DiaryEntry entry) => new()
    {
        Id = entry.Id,
        Title = entry.Title,
        Content = string.Empty,
        ContentLoaded = false,
        EditorMode = entry.EditorMode,
        DiaryDate = entry.DiaryDate,
        BookId = entry.BookId,
        CategoryId = entry.CategoryId,
        DirectoryId = entry.DirectoryId,
        Source = entry.Source,
        Mood = entry.Mood,
        Weather = entry.Weather,
        IsPinned = entry.IsPinned,
        IsFavorite = entry.IsFavorite,
        DeletedAt = entry.DeletedAt,
        IsEncrypted = entry.IsEncrypted,
        DecryptionFailed = entry.DecryptionFailed,
        WordCount = entry.WordCount,
        CreatedAt = entry.CreatedAt,
        UpdatedAt = entry.UpdatedAt,
    };

    /// <summary>
    /// The (single) diary book every entry belongs to, created on first
    /// use exactly like entry saves create it. Used by the book info page.
    /// </summary>
    Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames one diary book (C1: the first-use wizard names the book it
    /// creates; today there is exactly one book, so callers pass the
    /// default book's id). A no-op for a missing book. The name is plain
    /// metadata — renaming never touches entries or key material.
    /// </summary>
    Task RenameBookAsync(Guid bookId, string name, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default);

    Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists a full entry (content + metadata). Refuses — throws
    /// <see cref="DiaryEncryption.DiaryEncryptionLockedException"/>
    /// while locked / without key material, and
    /// <see cref="DiaryEncryption.DiaryDecryptionFailedException"/>
    /// when the entry failed to decrypt (Phase 3 B4.5: the in-memory
    /// content is then the empty placeholder and must never overwrite
    /// the stored ciphertext). A refused save leaves the entry
    /// untouched so the caller can retry after unlock / a fresh read.
    /// </summary>
    Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Metadata-only update (Phase 3 B2, plan §六.2 / M12): pin /
    /// favorite / category / mood / weather / delete / restore and
    /// friends go through here instead of <see cref="SaveAsync"/>.
    /// The update touches metadata columns only — it never reads or
    /// writes <c>Content</c> or <c>Encryption</c>, so it is safe on
    /// encrypted rows while locked. <c>WordCount</c> is deliberately
    /// not written (it only ever changes with the content). Callers
    /// must pass a freshly-read entry: every metadata column on it is
    /// written back. A no-op for a missing entry.
    /// </summary>
    Task UpdateMetadataAsync(DiaryEntry entry, CancellationToken cancellationToken = default);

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

    /// <summary>
    /// Erases a just-created, never-synced draft entry without a
    /// trace: row, tag links, attachment rows, search-index entry
    /// and the sync journal's dirty mark all go, so the draft never
    /// reaches the recycle bin and never counts as pending sync.
    /// Returns false when the entry already reached the server (a
    /// synced hash or tombstone exists) — the caller must then use
    /// the soft-delete + permanent-delete path so other devices
    /// drop their copy too. The default implementation cannot
    /// prove "never synced", so it refuses.
    /// </summary>
    Task<bool> DiscardEntryAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}
