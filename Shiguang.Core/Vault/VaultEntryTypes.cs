namespace Shiguang.Core.Vault;

/// <summary>
/// Discriminator for vault entry records, stored as the one plaintext
/// bookkeeping column on the entry row (alongside Id and the timestamps)
/// so the repository can filter by kind WITHOUT decrypting anything.
/// This is a structural tag only — it says "this blob is an SSH host",
/// never which host: every content field (name, address, credentials)
/// stays inside the encrypted payload, exactly as login entries keep
/// their titles and usernames inside the blob. The values are stable
/// wire strings; never rename one once shipped.
/// </summary>
public static class VaultEntryTypes
{
    /// <summary>The original password-manager entry (PasswordEntryPayload).</summary>
    public const string Login = "login";

    /// <summary>SSH host entry (SshHostEntryPayload), added by the SSH MVP.</summary>
    public const string SshHost = "ssh-host";

    public static bool IsKnown(string? entryType)
    {
        return entryType is Login or SshHost;
    }
}
