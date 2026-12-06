using Shiguang.Core.Vault;

namespace Shiguang.Core.Entities;

/// <summary>
/// One vault entry as stored: an opaque AES-256-GCM cipher blob plus the
/// bookkeeping columns the repository itself needs. Following the plan's
/// field split (doc §3.2), EVERY content field — title, username,
/// password, URLs, notes, favorite/category flags — lives inside the
/// encrypted blob; no plaintext title or username column exists, so the
/// database alone cannot even reveal which sites the user has accounts
/// on. Decryption happens only in memory, after unlock.
/// </summary>
public sealed class PasswordEntryRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Entry kind discriminator (see <see cref="VaultEntryTypes"/>): the
    /// one plaintext bookkeeping value on the row, present so the
    /// repository can filter by kind without decrypting. It reveals the
    /// KIND of an entry, never its content. Rows written before schema
    /// v5 carry the default, <see cref="VaultEntryTypes.Login"/>.
    /// </summary>
    public string EntryType { get; set; } = VaultEntryTypes.Login;

    /// <summary>nonce ‖ ciphertext ‖ tag, as produced by VaultCrypto.Encrypt.</summary>
    public byte[] CipherBlob { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Soft-delete marker, mirroring DiaryEntry: null = live.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
}
