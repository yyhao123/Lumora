using Shiguang.Core.Vault;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>Outcome of one diary unlock attempt.</summary>
public enum DiaryUnlockResult
{
    Success,
    WrongPassword,
    NoEncryption,
    Throttled,
}

/// <summary>
/// The unlocked-diary session (Phase 3 B2, plan §八 B2): the ONLY place
/// the Diary Key exists outside its wrapped form. It mirrors
/// <see cref="IVaultSession"/> deliberately — same throttle
/// (<see cref="UnlockThrottle"/>), same auto-lock shape (idle timeout
/// plus background grace), same "one key buffer, zeroed on every lock
/// transition" discipline — so the two locks behave identically and
/// neither can be confused for the other: the Diary Key can never open
/// the vault and the Vault Key can never open the diary.
///
/// The session is also the encryption boundary's key holder: the
/// repository encrypts/decrypts entry content only through
/// <see cref="EncryptContent"/> / <see cref="DecryptContent"/>; the
/// raw key buffer never leaves the session. An app restart always
/// starts locked; setting the diary password (B3) is what creates the
/// key material the session unlocks against.
/// </summary>
public interface IDiaryEncryptionSession
{
    /// <summary>True once diary key material has been found — independent of lock state.</summary>
    bool HasEncryption { get; }

    bool IsUnlocked { get; }

    /// <summary>Progressive-delay state for failed unlock attempts.</summary>
    UnlockThrottle Throttle { get; }

    /// <summary>Idle time after which <see cref="CheckAutoLock"/> locks the diary.</summary>
    TimeSpan AutoLockAfter { get; set; }

    /// <summary>Background time after which returning to the app locks the diary.</summary>
    TimeSpan BackgroundLockAfter { get; set; }

    DateTimeOffset? LastActivityAt { get; }

    /// <summary>
    /// Optional KDF calibration signal (plan §三.1 / M16): receives the
    /// Argon2id derivation time of each unlock that actually runs a
    /// derivation. B5's device measurement plugs in here; null means
    /// timings are not collected.
    /// </summary>
    Action<TimeSpan>? UnlockTimingSink { get; set; }

    /// <summary>Raised after lock-state transitions (unlock, lock, auto-lock).</summary>
    event EventHandler? StateChanged;

    /// <summary>
    /// Creates the diary key material for <paramref name="password"/>
    /// (Phase 3 B3, plan §四): generates the random Diary Key, wraps it
    /// under the Argon2id KEK, persists the single meta row, and unlocks
    /// with the new key. Throws <see cref="InvalidOperationException"/>
    /// when key material already exists (use
    /// <see cref="ChangePasswordAsync"/> instead) and
    /// <see cref="ArgumentException"/> when the password is shorter
    /// than <see cref="DiaryPasswordPolicy.MinLength"/>. The meta row
    /// is the durability point: once it is on disk the diary counts as
    /// "password set" (plan §五.3 — a kill before the row lands means
    /// "not set up"), and the bulk job resumes from the
    /// <c>Encryption</c> column after a restart.
    /// </summary>
    /// <param name="bookId">
    /// Single-book placeholder (C1, alignment plan §2.3): the book this
    /// password belongs to. Today there is exactly one book and the
    /// single meta row is bound to it, so the id is threaded for the
    /// future per-book meta rows and otherwise unused;
    /// <see cref="Guid.Empty"/> means "the sole book" (legacy callers).
    /// </param>
    Task SetupAsync(
        string password,
        VaultKdfParameters? parameters = null,
        CancellationToken cancellationToken = default,
        Guid bookId = default);

    /// <summary>
    /// Re-wraps the same Diary Key under a KEK derived from
    /// <paramref name="newPassword"/> (Phase 3 B3, plan §三.1/§七):
    /// the current password is verified first (it must unlock the
    /// material AND match the key in memory), then only the wrapped
    /// blob / KDF parameters / <c>UpdatedAt</c> change — no entry
    /// ciphertext is touched and <c>KeyVersion</c> stays 1. Returns
    /// false when not unlocked, when the current password is wrong, or
    /// when the new password is too short. The old password stops
    /// working the moment the new meta row lands.
    /// </summary>
    /// <param name="bookId">See <see cref="SetupAsync"/> — threaded single-book placeholder.</param>
    Task<bool> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        VaultKdfParameters? parameters = null,
        CancellationToken cancellationToken = default,
        Guid bookId = default);

    /// <summary>
    /// Re-reads the key-material row (after setup elsewhere, or after
    /// the close-encryption flow deleted it). When the row is gone the
    /// session locks and <see cref="HasEncryption"/> drops to false.
    /// </summary>
    Task ReloadMetaAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// True when the idle timeout or the background grace period has
    /// elapsed — the same conditions <see cref="CheckAutoLock"/> /
    /// <see cref="CheckForegrounded"/> act on, but without locking.
    /// Lets the app-level lock procedure (save/lock mutual exclusion)
    /// decide when and how to lock.
    /// </summary>
    bool IsAutoLockDue(DateTimeOffset now);

    /// <summary>
    /// Loads diary key-material existence. Cheap and idempotent; call
    /// when the diary UI is entered or before the first repository use.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Attempts an unlock, honoring the throttle: while a forced wait is
    /// still running this returns <see cref="DiaryUnlockResult.Throttled"/>
    /// without even deriving a key.
    /// </summary>
    Task<DiaryUnlockResult> UnlockAsync(string password, CancellationToken cancellationToken = default);

    /// <summary>How long the caller must wait before the next unlock attempt is accepted.</summary>
    TimeSpan UnlockWaitRemaining(DateTimeOffset now);

    /// <summary>Zeroes the Diary Key and drops back to the locked state.</summary>
    void Lock();

    /// <summary>Records user activity, resetting the auto-lock clock. No-op while locked.</summary>
    void Touch(DateTimeOffset? now = null);

    /// <summary>Locks when the idle limit has passed. Returns true when it locked.</summary>
    bool CheckAutoLock(DateTimeOffset now);

    /// <summary>Records that the app went to the background.</summary>
    void NotifyBackgrounded(DateTimeOffset now);

    /// <summary>Locks when the app was backgrounded past the limit. Returns true when it locked.</summary>
    bool CheckForegrounded(DateTimeOffset now);

    /// <summary>
    /// Encrypts one entry's plaintext (UTF-8) under the Diary Key and
    /// returns the base64 envelope for the <c>Content</c> column.
    /// Throws <see cref="InvalidOperationException"/> while locked.
    /// </summary>
    string EncryptContent(Guid entryId, string plaintext);

    /// <summary>
    /// Decrypts a base64 envelope under the Diary Key and returns the
    /// plaintext (UTF-8). Throws
    /// <see cref="InvalidOperationException"/> while locked and
    /// <see cref="System.Security.Cryptography.CryptographicException"/>
    /// on any authentication failure — wrong key, tampering, AAD
    /// mismatch, unknown key version — never unauthenticated plaintext.
    /// </summary>
    string DecryptContent(Guid entryId, string envelopeBase64);
}
