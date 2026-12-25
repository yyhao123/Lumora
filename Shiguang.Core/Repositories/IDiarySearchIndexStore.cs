namespace Shiguang.Core.Repositories;

/// <summary>
/// One encrypted row as the search-index rebuild sees it (Phase 3 B4,
/// plan §六.3): the stored <c>Content</c> column verbatim — the base64
/// envelope — plus the metadata the index row needs. The rebuild
/// decrypts through the session and hands the plaintext back through
/// <see cref="IDiarySearchIndexStore.UpsertIndexRowAsync"/>; the store
/// never sees a Diary Key.
/// </summary>
public sealed record DiarySearchIndexRow(
    Guid Id,
    string Title,
    string StoredContent,
    string? Mood);

/// <summary>
/// The storage surface the FTS index rebuild and the lock-time index
/// clearing need (Phase 3 B4, plan §六.3). Implemented by
/// <c>SqliteDiaryRepository</c>.
///
/// The rebuild's resume rule is the same idempotent pattern as the
/// bulk-encryption job (plan §五.2): the only durable record of
/// "indexed" is the index row itself, so an interrupted rebuild
/// resumes from <see cref="ListUnindexedEncryptedRowsAsync"/> — rows
/// already indexed are never processed twice. Soft-deleted rows are
/// never indexed (the index only covers live entries, like
/// <c>SearchIndexUpdater</c>).
/// </summary>
public interface IDiarySearchIndexStore
{
    /// <summary>
    /// Up to <paramref name="limit"/> live encrypted rows that have no
    /// index row yet, in stable Id order. These are the rebuild's
    /// remaining work; an empty result means the rebuild is complete.
    /// </summary>
    Task<IReadOnlyList<DiarySearchIndexRow>> ListUnindexedEncryptedRowsAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Live encrypted rows without an index row — the rebuild's remaining count.</summary>
    Task<int> CountUnindexedEncryptedRowsAsync(CancellationToken cancellationToken = default);

    /// <summary>Live encrypted rows — the rebuild's progress denominator.</summary>
    Task<int> CountLiveEncryptedRowsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// (Re)creates the index row for one encrypted entry from the
    /// plaintext the caller decrypted. The plaintext is handed over at
    /// the encryption boundary, exactly like the repository's save
    /// path — the store never reads the <c>Content</c> column for this.
    /// </summary>
    Task UpsertIndexRowAsync(Guid entryId, string plaintextContent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Batch twin of <see cref="UpsertIndexRowAsync"/> for the
    /// unlock-triggered rebuild (unlock-performance fix): one
    /// connection, one transaction per batch instead of a connection
    /// + journal fsync per row. Returns the ids that failed; every
    /// other id is indexed (or correctly has no index row because it
    /// was deleted/missing). The default implementation loops the
    /// single-row method; SQLite overrides with a real batch.
    /// </summary>
    async Task<IReadOnlySet<Guid>> UpsertIndexRowsAsync(
        IReadOnlyList<(Guid EntryId, string PlaintextContent)> rows,
        CancellationToken cancellationToken = default)
    {
        var failed = new HashSet<Guid>();
        foreach (var (entryId, plaintext) in rows)
        {
            try
            {
                await UpsertIndexRowAsync(entryId, plaintext, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                failed.Add(entryId);
            }
        }

        return failed;
    }

    /// <summary>
    /// Deletes every index row that belongs to an encrypted entry
    /// (plan §六.3, lock-time clearing): the rows built while unlocked
    /// hold plaintext of encrypted entries and must not survive the
    /// lock. Returns how many rows were removed; 0 means there was
    /// nothing to clear. Index rows of plaintext entries are untouched
    /// — their content is plaintext already.
    /// </summary>
    Task<int> ClearEncryptedIndexRowsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reclaims the freed pages after a clearing or a bulk run (plan
    /// §六.3): deleted index rows and overwritten plaintext pages stay
    /// recoverable from the file until VACUUM. Best-effort — callers
    /// treat a failure here as non-fatal.
    /// </summary>
    Task VacuumAsync(CancellationToken cancellationToken = default);
}
