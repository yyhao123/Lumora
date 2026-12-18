using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>
/// Persistence for the password vault. The repository only ever sees
/// ciphertext: it stores the vault's wrapped key material and the entry
/// blobs verbatim, and never logs, indexes or otherwise inspects entry
/// content (the vault tables are excluded from the diary FTS index by
/// construction — they are separate tables the search updater never
/// touches).
/// </summary>
public interface IPasswordVaultRepository
{
    /// <summary>The vault's key material, or null when no vault exists yet.</summary>
    Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the vault's key material (create / master-password change).</summary>
    Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default);

    /// <summary>All live (not soft-deleted) entry records, newest-updated first. Blobs stay encrypted.</summary>
    Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Live entry records of one kind (see <see cref="Vault.VaultEntryTypes"/>),
    /// newest-updated first. Filtering happens on the plaintext type
    /// discriminator column — blobs are never decrypted to decide kind.
    /// </summary>
    Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(string entryType, CancellationToken cancellationToken = default);

    /// <summary>One live entry record by id, or null.</summary>
    Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Inserts or updates an entry record (matched by Id).</summary>
    Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default);

    /// <summary>Marks an entry deleted (soft delete; the blob row is kept, mirroring diary entries).</summary>
    Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// ALL entry records including soft-deleted ones (vault sync
    /// baseline / tombstone reconciliation). Default falls back to
    /// live entries for test doubles.
    /// </summary>
    Task<IReadOnlyList<PasswordEntryRecord>> ListAllEntriesAsync(
        CancellationToken cancellationToken = default) =>
        ListEntriesAsync(cancellationToken);

    /// <summary>
    /// Destroys the local vault: every entry row and the meta row.
    /// Only the explicit destroy-local-and-join flow calls this.
    /// </summary>
    Task DestroyVaultAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Vault destruction is not supported by this repository.");
}
