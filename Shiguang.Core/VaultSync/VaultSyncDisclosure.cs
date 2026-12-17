namespace Shiguang.Core.VaultSync;

/// <summary>One line of the vault-sync enable disclosure, rendered from localized copy.</summary>
public sealed record VaultSyncDisclosureItem(string Id, string ResourceKey, bool IsWarning);

/// <summary>
/// The enable-flow disclosure catalogue (decision pack §5).
/// Non-negotiables baked into the copy keys: the server holds a
/// copy protected ONLY by master-password strength (meta enables
/// offline guessing at Argon2id cost — never claim "the server
/// sees nothing"), weak passwords are strongly warned but not
/// refused, forgetting the master password loses everything
/// (sync is not a recovery channel), changing the master
/// password does not revoke old server copies or old devices,
/// and an app password is recommended for 坚果云.
/// </summary>
public static class VaultSyncDisclosure
{
    public static readonly IReadOnlyList<VaultSyncDisclosureItem> Items =
    [
        new("offline-guessing", "VaultSync.Disclosure.OfflineGuessing", true),
        new("weak-password", "VaultSync.Disclosure.WeakPassword", true),
        new("forgotten", "VaultSync.Disclosure.Forgotten", true),
        new("server-visible", "VaultSync.Disclosure.ServerVisible", false),
        new("entries-encrypted", "VaultSync.Disclosure.EntriesEncrypted", false),
        new("change-not-revoke", "VaultSync.Disclosure.ChangeNotRevoke", true),
        new("app-password", "VaultSync.Disclosure.AppPassword", false),
        new("unlock-only", "VaultSync.Disclosure.UnlockOnly", false),
        new("disable-keeps-copy", "VaultSync.Disclosure.DisableKeepsCopy", false),

        // P1 review M6: rollback detection rests on per-device
        // high-water marks stored locally; a brand-new device has
        // none, so a server rolled back to an old snapshot is
        // undetectable at join time. Say so before enabling.
        new("fresh-device-rollback", "VaultSync.Disclosure.FreshDeviceRollback", true),
    ];
}

/// <summary>Machine-readable vault-sync failure taxonomy; UI maps kinds to copy.</summary>
public enum VaultSyncErrorKind
{
    /// <summary>No WebDAV credentials configured (shared diary-sync configuration missing).</summary>
    NotConfigured,

    /// <summary>Vault is locked; sync only runs in an unlocked session.</summary>
    Locked,

    /// <summary>Vault sync opt-in is off.</summary>
    Disabled,

    /// <summary>Server holds a different vault (fingerprint mismatch) — hard refusal to merge.</summary>
    ForeignVault,

    /// <summary>No vault found on the server to join.</summary>
    NoServerVault,

    /// <summary>Shard failed authentication / validation. Fail-closed, local untouched.</summary>
    Tampered,

    /// <summary>Server shard generation went backwards or replayed with different bytes.</summary>
    Rollback,

    /// <summary>Server meta KDF parameters outside accepted bounds; derivation refused.</summary>
    KdfOutOfBounds,

    /// <summary>Master password did not unwrap the server meta.</summary>
    WrongPassword,

    /// <summary>Concurrent master-password changes; user must pick which meta survives.</summary>
    MetaConflict,

    /// <summary>Another device publishes under this device's id (or a restored backup).</summary>
    DeviceIdCollision,

    /// <summary>Transport failure; see the inner WebDAV kind.</summary>
    Transport,

    /// <summary>
    /// Local rows/meta kept changing during the round; the round
    /// aborted before apply (bounded retries exhausted) so no
    /// in-flight edit was overwritten. Next trigger retries.
    /// </summary>
    LocalChanged,
}

public sealed class VaultSyncException : Exception
{
    public VaultSyncException(
        VaultSyncErrorKind kind, string detail, Exception? innerException = null)
        : base($"Vault sync failed: {kind} ({detail}).", innerException)
    {
        Kind = kind;
        Detail = detail;
    }

    public VaultSyncErrorKind Kind { get; }

    /// <summary>Log-safe detail token (never credentials, URLs, or entry content).</summary>
    public string Detail { get; }
}

/// <summary>Outcome of one sync round.</summary>
public sealed record VaultSyncResult(
    bool Published,
    int EntryCount,
    int UnresolvedConflicts,
    int NewConflicts,
    int DeleteVsEditNotices,
    bool MetaConflict,
    bool AdoptedRemoteMeta,
    DateTimeOffset SyncedAt);

/// <summary>What the server currently holds, from plaintext shard headers only.</summary>
public sealed record VaultSyncServerAssessment(
    bool HasServerVault,
    IReadOnlyList<string> Fingerprints,
    long MaxMetaGeneration,
    int ShardCount,
    IReadOnlyList<VaultMetaDto> MetaCandidates);
