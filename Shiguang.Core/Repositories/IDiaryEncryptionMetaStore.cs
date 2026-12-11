using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Vault;

namespace Shiguang.Core.Repositories;

/// <summary>
/// Persistence for the diary's key material: the single row of
/// <c>DiaryEncryptionMeta</c> (plan §三.3 / M5). The store only ever
/// sees the wrapped key and the verification blob — it never holds a
/// Diary Key, never decrypts, and never logs the row. The row is
/// created by the application layer when the diary password is set
/// (B3), never by the v13 migration.
/// </summary>
public interface IDiaryEncryptionMetaStore
{
    /// <summary>The diary's key material, or null when no diary password has been set yet.</summary>
    Task<DiaryEncryptionMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the diary's key material (setup / password change).</summary>
    Task SaveMetaAsync(DiaryEncryptionMetaRecord meta, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the diary's key material row. Only the close-encryption
    /// flow (B3) may call this, after verifying
    /// <c>COUNT(Encryption = 1) = 0</c> — deleting it while ciphertext
    /// rows remain would lose them permanently (plan §五.2 关门校验).
    /// </summary>
    Task DeleteMetaAsync(CancellationToken cancellationToken = default);
}
