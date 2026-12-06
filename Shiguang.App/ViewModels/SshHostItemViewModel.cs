using Shiguang.Core.Ssh;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One decrypted SSH host entry as the server list (and the vault's
/// ssh-host section) presents it. Exists only while the vault is
/// unlocked — the owning view-model drops the whole collection the
/// moment the session locks, so no host identity (name, address,
/// username) outlives the session. That is plan decision D3: while
/// locked, the host list is completely invisible.
/// </summary>
public sealed class SshHostItemViewModel
{
    public SshHostItemViewModel(Guid id, SshHostEntryPayload payload, DateTimeOffset updatedAt)
    {
        Id = id;
        Payload = payload;
        UpdatedAt = updatedAt;
    }

    public Guid Id { get; }

    public SshHostEntryPayload Payload { get; }

    public DateTimeOffset UpdatedAt { get; }

    public string Name => string.IsNullOrWhiteSpace(Payload.Name) ? "（未命名）" : Payload.Name;

    /// <summary>First character of the name, shown in the list's letter tile.</summary>
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    /// <summary>user@host:port — the line an SSH user recognizes.</summary>
    public string AddressText => $"{Payload.Username}@{Payload.Host}:{Payload.Port}";

    public bool UsesPrivateKey => Payload.AuthMethod == SshAuthMethod.PrivateKey;

    /// <summary>Auth-method tag shown on the row: 密码 / 私钥.</summary>
    public string AuthMethodLabel => UsesPrivateKey ? "私钥" : "密码";
}
