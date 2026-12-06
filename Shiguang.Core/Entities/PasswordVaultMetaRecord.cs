namespace Shiguang.Core.Entities;

/// <summary>
/// The vault's persisted key material (single row in
/// <c>PasswordVaultMeta</c>): everything needed to re-derive the KEK and
/// unwrap the vault key on the next unlock — and nothing that can decrypt
/// anything by itself. <see cref="KdfParameters"/> is the self-describing
/// Argon2id record from <see cref="Vault.VaultKdfParameters.Serialize"/>;
/// <see cref="WrappedVaultKey"/> and <see cref="VerificationBlob"/> are
/// AES-256-GCM blobs produced by <see cref="Vault.VaultCrypto"/>.
/// </summary>
public sealed record PasswordVaultMetaRecord(
    int FormatVersion,
    string KdfParameters,
    byte[] WrappedVaultKey,
    byte[] VerificationBlob,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
