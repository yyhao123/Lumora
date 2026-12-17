using Shiguang.Core.Entities;
using Shiguang.Core.Vault;

namespace Shiguang.Core.Services;

/// <summary>Outcome of one unlock attempt.</summary>
public enum VaultUnlockResult
{
    Success,
    WrongPassword,
    NoVault,
    Throttled,
}

/// <summary>
/// The unlocked-vault session: the ONLY place the vault key exists
/// outside its wrapped form. The key lives in a single byte array that
/// is zeroed on lock; decrypted entry payloads exist only while callers
/// hold them. Auto-lock policy (plan doc §3.4): 5 minutes without
/// activity, or more than a minute in the background, locks the vault;
/// an app restart always starts locked.
/// </summary>
public interface IVaultSession
{
    /// <summary>True once vault metadata has been found (or created) — independent of lock state.</summary>
    bool HasVault { get; }

    bool IsUnlocked { get; }

    /// <summary>Progressive-delay state for failed unlock attempts.</summary>
    UnlockThrottle Throttle { get; }

    /// <summary>Idle time after which <see cref="CheckAutoLock"/> locks the vault.</summary>
    TimeSpan AutoLockAfter { get; set; }

    /// <summary>Background time after which returning to the app locks the vault.</summary>
    TimeSpan BackgroundLockAfter { get; set; }

    DateTimeOffset? LastActivityAt { get; }

    /// <summary>Raised after lock-state transitions (unlock, lock, auto-lock).</summary>
    event EventHandler? StateChanged;

    /// <summary>Loads vault metadata existence. Cheap; call when the vault UI is entered.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates the vault and leaves the session unlocked with the new key.</summary>
    Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts an unlock, honoring the throttle: while a forced wait is
    /// still running this returns <see cref="VaultUnlockResult.Throttled"/>
    /// without even deriving a key.
    /// </summary>
    Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default);

    /// <summary>How long the caller must wait before the next unlock attempt is accepted.</summary>
    TimeSpan UnlockWaitRemaining(DateTimeOffset now);

    /// <summary>
    /// Verifies the current master password and re-wraps the vault key
    /// under the new one. Requires an unlocked session. Returns false
    /// when the current password does not match.
    /// </summary>
    Task<bool> ChangeMasterPasswordAsync(
        string currentMasterPassword,
        string newMasterPassword,
        CancellationToken cancellationToken = default);

    /// <summary>Zeroes the vault key and drops back to the locked state.</summary>
    void Lock();

    /// <summary>Records user activity, resetting the auto-lock clock. No-op while locked.</summary>
    void Touch(DateTimeOffset? now = null);

    /// <summary>Locks when the idle limit has passed. Returns true when it locked.</summary>
    bool CheckAutoLock(DateTimeOffset now);

    /// <summary>Records that the app went to the background (the UI layer masks content separately).</summary>
    void NotifyBackgrounded(DateTimeOffset now);

    /// <summary>Locks when the app was backgrounded past the limit. Returns true when it locked.</summary>
    bool CheckForegrounded(DateTimeOffset now);

    /// <summary>Encrypts one entry payload under the vault key. Throws while locked.</summary>
    byte[] EncryptPayload(ReadOnlySpan<byte> plaintext);

    /// <summary>Decrypts one entry blob under the vault key. Throws while locked.</summary>
    byte[] DecryptPayload(ReadOnlySpan<byte> blob);

    /// <summary>
    /// Vault-sync only: copies the in-memory vault key for snapshot
    /// key derivation. The caller owns zeroing the copy. Returns
    /// false while locked. Default: unsupported (test doubles).
    /// </summary>
    bool TryCopyVaultKey(out byte[] vaultKey)
    {
        vaultKey = [];
        return false;
    }

    /// <summary>
    /// Adopts a joined vault: installs <paramref name="meta"/> as
    /// the session's key material and leaves the session unlocked
    /// with <paramref name="vaultKey"/> (ownership transfers).
    /// Used by vault-sync join after the meta was persisted.
    /// </summary>
    Task AdoptJoinedVaultAsync(
        PasswordVaultMetaRecord meta, byte[] vaultKey,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Joined-vault adoption is not supported by this session.");

    /// <summary>
    /// Replaces the session's meta after a remote master-password
    /// change was adopted (same vault key, new wrapping). The
    /// caller persists the meta first; the next unlock then needs
    /// the new password. No-op default for test doubles.
    /// </summary>
    void ReplaceMeta(PasswordVaultMetaRecord meta)
    {
    }

    /// <summary>
    /// Forgets the vault entirely after an explicit destroy-local
    /// (key zeroed, meta dropped). Default: plain lock.
    /// </summary>
    void ResetAfterDestroy() => Lock();
}
