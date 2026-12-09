using System.Text.Json;

namespace Shiguang.Core.Vault;

/// <summary>
/// The plaintext shape of one vault entry. An instance of this is
/// serialized to JSON and encrypted as ONE blob (plan doc §3.2, the
/// Proton Pass "every field encrypted" model): title, username, URL and
/// notes get exactly the same protection as the password itself, and
/// nothing about the entry exists in plaintext outside the process
/// memory of an unlocked session.
/// </summary>
public sealed class PasswordEntryPayload
{
    /// <summary>Payload schema version. Bump when fields change meaning; readers must tolerate older versions.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Schema version this payload was written with. Payloads written
    /// before versioning existed (all vault entries up to schema v4)
    /// have no such field in their JSON and deserialize with the
    /// default below — that default IS version 1's meaning.
    /// </summary>
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    public string Title { get; set; } = string.Empty;

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public string Url { get; set; } = string.Empty;

    public string Notes { get; set; } = string.Empty;

    public bool IsFavorite { get; set; }

    /// <summary>Free-form category label (kept inside the blob; no separate table in v1).</summary>
    public string Category { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = [];

    /// <summary>Last time the entry was opened or its password copied; drives the 最近使用 filter.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    public byte[] Serialize()
    {
        // Source-generated metadata (trimming phase 2): byte-identical
        // to the reflection call this replaces — see VaultJsonContext.
        return JsonSerializer.SerializeToUtf8Bytes(this, VaultJsonContext.Default.PasswordEntryPayload);
    }

    public static PasswordEntryPayload Deserialize(byte[] plaintext)
    {
        return JsonSerializer.Deserialize(plaintext, VaultJsonContext.Default.PasswordEntryPayload)
            ?? throw new InvalidDataException("Vault entry payload is empty.");
    }

    /// <summary>
    /// Username as the vault list may show it: enough to recognize the
    /// account, not enough to use it. E-mail addresses keep the domain
    /// and a 3-character local prefix (<c>hao_****@qq.com</c>); anything
    /// else keeps 2 characters (<c>62****</c> for card-like ids, which is
    /// why the list shows the card's last digits from the title instead
    /// when the user puts them there).
    /// </summary>
    public string MaskedUsername
    {
        get
        {
            if (string.IsNullOrEmpty(Username))
            {
                return string.Empty;
            }

            var at = Username.IndexOf('@');
            if (at > 0)
            {
                var local = Username[..at];
                var prefix = local.Length <= 3 ? local[..1] : local[..3];
                return $"{prefix}****{Username[at..]}";
            }

            return Username.Length <= 2 ? $"{Username[..1]}****" : $"{Username[..2]}****";
        }
    }
}
