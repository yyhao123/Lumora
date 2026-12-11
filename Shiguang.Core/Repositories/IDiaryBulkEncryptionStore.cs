namespace Shiguang.Core.Repositories;

/// <summary>
/// One row as the bulk-encryption job sees it (Phase 3 B3, plan §五.2):
/// the stored <c>Content</c> column verbatim (plaintext for the forward
/// job, the base64 envelope for the reverse job) plus the
/// <c>UpdatedAt</c> value exactly as stored in the database.
///
/// <see cref="RawUpdatedAt"/> is the raw TEXT from the column, not a
/// re-formatted parse: the job's CAS predicate compares against the
/// stored string, so the snapshot must be byte-identical to what the
/// database holds. (L8(b) — see
/// <see cref="DiaryEncryption.DiaryBulkEncryptionJob"/>.)
/// </summary>
public sealed record DiaryBulkRow(
    Guid Id,
    string StoredContent,
    string RawUpdatedAt,
    int WordCount);

/// <summary>
/// The storage surface the bulk-encryption job needs (Phase 3 B3, plan
/// §五.2): row listing, row-level compare-and-swap writes, and the
/// counts the job derives its progress from. Implemented by
/// <c>SqliteDiaryRepository</c>; the job never touches
/// <c>SaveAsync</c> (which would rewrite <c>UpdatedAt</c> and
/// <c>WordCount</c> — M9(b)).
///
/// Soft-deleted (recycled) rows are included in both directions: they
/// still hold diary content, and the close-encryption gate counts every
/// <c>Encryption = 1</c> row — a recycled ciphertext row left behind
/// would be lost forever when the key material is deleted.
/// </summary>
public interface IDiaryBulkEncryptionStore
{
    /// <summary>Up to <paramref name="limit"/> still-plaintext rows, in stable Id order.</summary>
    Task<IReadOnlyList<DiaryBulkRow>> ListPlaintextRowsAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Up to <paramref name="limit"/> still-encrypted rows, in stable Id order.</summary>
    Task<IReadOnlyList<DiaryBulkRow>> ListEncryptedRowsAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Row-level CAS encrypt-write: sets <c>Content</c> to the envelope
    /// and <c>Encryption</c> to 1 only when the row is still plaintext
    /// and both the <c>UpdatedAt</c> snapshot and the plaintext still
    /// match what the job read. Returns true when exactly one row was
    /// updated; false means the row changed under the job (a later user
    /// edit) and must be re-read / re-queued, never force-overwritten.
    /// <c>UpdatedAt</c> and <c>WordCount</c> are left untouched.
    /// </summary>
    Task<bool> TryEncryptRowAsync(
        Guid id,
        string envelopeBase64,
        string rawUpdatedAt,
        string originalPlaintext,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Row-level CAS decrypt-write: the reverse of
    /// <see cref="TryEncryptRowAsync"/> — sets <c>Content</c> back to
    /// plaintext and <c>Encryption</c> to 0 only when the row is still
    /// encrypted and both the <c>UpdatedAt</c> snapshot and the envelope
    /// still match. <c>UpdatedAt</c> and <c>WordCount</c> untouched.
    /// </summary>
    Task<bool> TryDecryptRowAsync(
        Guid id,
        string plaintext,
        string rawUpdatedAt,
        string originalEnvelope,
        CancellationToken cancellationToken = default);

    /// <summary>Remaining plaintext rows — the forward job's progress denominator.</summary>
    Task<int> CountPlaintextRowsAsync(CancellationToken cancellationToken = default);

    /// <summary>Remaining encrypted rows — the reverse job's progress denominator, and the close-encryption gate.</summary>
    Task<int> CountEncryptedRowsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reclaims the freed pages after a bulk run (plan §六.3): the old
    /// plaintext pages stay recoverable from the file until VACUUM.
    /// Best-effort — the job treats a failure here as non-fatal.
    /// </summary>
    Task VacuumAsync(CancellationToken cancellationToken = default);
}
