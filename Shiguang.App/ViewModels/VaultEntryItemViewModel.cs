using FuX.Core.Aot.Localization;
using Shiguang.Core.Vault;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One decrypted vault entry as the list and detail pages present it.
/// Exists only while the vault is unlocked — the shell drops the whole
/// collection on lock, so no plaintext outlives the session.
/// </summary>
public sealed class VaultEntryItemViewModel
{
    public VaultEntryItemViewModel(Guid id, PasswordEntryPayload payload, DateTimeOffset updatedAt)
    {
        Id = id;
        Payload = payload;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; }

    public PasswordEntryPayload Payload { get; }

    public DateTimeOffset UpdatedAt { get; }

    public string Title => string.IsNullOrWhiteSpace(Payload.Title)
        ? LocalizationService.Instance.GetString("Vault.Untitled")
        : Payload.Title;

    /// <summary>First character of the title, shown in the list's letter tile.</summary>
    public string Initial => Title.Length > 0 ? Title[..1].ToUpperInvariant() : "?";

    public string MaskedUsername => Payload.MaskedUsername;

    public bool HasUsername => !string.IsNullOrEmpty(Payload.Username);

    public bool IsFavorite => Payload.IsFavorite;

    public string FavoriteGlyph => IsFavorite ? "★" : "☆";
}
