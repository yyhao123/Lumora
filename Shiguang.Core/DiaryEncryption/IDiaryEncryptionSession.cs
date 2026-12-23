using Shiguang.Core.Accounting;
using Shiguang.Core.Platform;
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
/// Outcome of one remembered-unlock attempt (cold-start automatic or
/// login-page one-tap). Mirrors the custody classification (review
/// M1): only <see cref="PermanentlyInvalidated"/> cleared the
/// wrapped key and may show the expiry line; transient outcomes
/// cleared nothing and the next cold start retries. Remembered
/// unlock never touches the password throttle in either direction.
/// </summary>
public enum DiaryRememberedUnlockResult
{
    Success,

    /// <summary>Remembered unlock is off on this device.</summary>
    NotEnabled,

    /// <summary>Manual lock suspended it: one password entry restores automatic entry.</summary>
    Suspended,

    /// <summary>No secure lock screen (review M2): suspended until one exists and the password is entered once.</summary>
    NoSecureLockScreen,

    /// <summary>Permanent invalidation; wrapped key + platform key already cleared, password required.</summary>
    PermanentlyInvalidated,

    /// <summary>Transient failure (locked device/BFU, Keystore/IO hiccup, timeout): nothing cleared.</summary>
    TransientFailure,

    Unsupported,
    NoEncryption,

    /// <summary>
    /// The attempt finished after a manual lock / disable / close
    /// superseded it; its late result was discarded and the diary
    /// stayed locked (review M4 — no lock-then-resurrect).
    /// </summary>
    Discarded,

    /// <summary>The one cold-start attempt for this process already ran (review M4).</summary>
    AlreadyAttempted,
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
/// raw key buffer never leaves the session except across the custody
/// trust boundary (remembered unlock, review M7: only between this
/// session and the platform custody implementation, copies zeroed
/// after use). An app restart starts locked unless remembered
/// unlock is enabled and not suspended, in which case the shell's
/// single cold-start attempt may unlock without the password.
/// </summary>
public interface IDiaryEncryptionSession
{
    /// <summary>True once diary key material has been found — independent of lock state.</summary>
    bool HasEncryption { get; }

    bool IsUnlocked { get; }

    /// <summary>Progressive-delay state for failed unlock attempts.</summary>
    UnlockThrottle Throttle { get; }

    /// <summary>Idle time after which <see cref="CheckAutoLock"/> locks the diary. Suppressed entirely while remembered unlock is enabled and not suspended (manual lock still truly locks; disabling remembered unlock re-arms this).</summary>
    TimeSpan AutoLockAfter { get; set; }

    /// <summary>Background time after which returning to the app locks the diary. Same remembered-unlock suppression as <see cref="AutoLockAfter"/>.</summary>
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

    /// <summary>True when this platform can remember the Diary Key at all (custody present and supported).</summary>
    bool IsRememberedUnlockSupported { get; }

    /// <summary>
    /// True after a permanent invalidation until the login page has
    /// shown the expiry line once (review M1: the line appears only
    /// for permanent invalidation, never for transient failure).
    /// </summary>
    bool RememberedUnlockInvalidatedNoticePending { get; }

    /// <summary>Consumes <see cref="RememberedUnlockInvalidatedNoticePending"/> after showing it.</summary>
    void ConsumeRememberedUnlockInvalidatedNotice();

    /// <summary>
    /// True after a remembered-unlock retrieval failed with a
    /// hardened platform failure (review H1/H2) and before the
    /// password entry that self-heals custody: remembered unlock
    /// is still enabled but temporarily unavailable. The management
    /// status line must say so (never a zombie "on" with the
    /// normal copy); the login page says "temporarily
    /// unavailable", never "expired" (that word is reserved for
    /// locally provable permanent invalidation).
    /// </summary>
    bool RememberedUnlockTemporarilyUnavailable { get; }

    /// <summary>
    /// Optional remembered-unlock diagnostic sink (review H5):
    /// self-heal trigger/result lines, same content red line as
    /// the custody sink (result codes only, review H6).
    /// </summary>
    Action<string>? RememberedDiagnosticSink { get; set; }

    /// <summary>Enabled/suspended snapshot for the login page and (F2) the management switch.</summary>
    Task<DiaryKeyCustodyState> GetRememberedUnlockStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// One remembered-unlock attempt (login-page one-tap): retrieve
    /// the wrapped Diary Key from custody, verify it against the
    /// verification blob, and only then enter the session exactly
    /// like a password unlock. No throttle is consulted or recorded.
    /// A result that lands after a manual lock / disable / close
    /// superseded the attempt is discarded (review M4).
    /// </summary>
    Task<DiaryRememberedUnlockResult> UnlockRememberedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The cold-start automatic attempt: at most once per process
    /// (the flag lives here, not in a view-model, so activity
    /// recreation cannot repeat it — review M4). Later calls return
    /// <see cref="DiaryRememberedUnlockResult.AlreadyAttempted"/>
    /// without touching custody.
    /// </summary>
    Task<DiaryRememberedUnlockResult> TryColdStartRememberedUnlockAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verifies a password against the CURRENT session key: derives
    /// the candidate key, compares it in fixed time, zeroes the
    /// candidate, and records throttle failure/success — without
    /// replacing the session key, touching activity, or clearing a
    /// suspension. False while locked.
    /// </summary>
    bool VerifyPassword(string password);

    /// <summary>
    /// Enables remembered unlock directly from the unlocked
    /// session: the switch is reachable only while unlocked (the
    /// password was already entered to get there), so no second
    /// password entry is asked. Hands custody a copy of the
    /// current Diary Key (zeroed here after the call) to wrap
    /// (Windows DPAPI / Android Keystore / macOS Keychain); the
    /// password itself is never stored. Locked callers get
    /// <see cref="EnableRememberedUnlockResult.NotUnlocked"/>.
    /// </summary>
    Task<EnableRememberedUnlockResult> EnableRememberedUnlockAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables remembered unlock: deletes the wrapped key and the
    /// platform key. No password required (disabling raises the
    /// protection level; reachable only from the unlocked book).
    /// </summary>
    Task DisableRememberedUnlockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the manual-lock suspension (fsync) BEFORE the lock
    /// lands (review M3). False means persistence failed and the
    /// caller must degrade to <see cref="ClearRememberedUnlockAsync"/>.
    /// </summary>
    Task<bool> SuspendRememberedUnlockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears custody unconditionally (close-encryption, orphan
    /// cleanup when no meta exists, suspension-persistence degrade).
    /// Also supersedes any in-flight remembered attempt.
    /// </summary>
    Task ClearRememberedUnlockAsync(
        CancellationToken cancellationToken = default,
        DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.CloseEncryption);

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

    /// <summary>
    /// Encrypts one accounting record payload under the HKDF-derived
    /// accounting key (info="shiguang-accounting-v1"). The AAD binds
    /// the whole envelope header, so the envelope must be fully
    /// constructed before its Cipher is filled. Throws while
    /// locked — the locked state therefore shows zero amounts.
    /// </summary>
    string EncryptAccounting(AccountingEnvelopeDto envelope, string plaintext);

    /// <summary>Decrypts an accounting envelope (header-authenticated). Throws while locked / on tampering.</summary>
    string DecryptAccounting(AccountingEnvelopeDto envelope);

    /// <summary>
    /// Accounting ledger fingerprint (HKDF sub-domain
    /// "shiguang-accounting-v1/fingerprint") for the sync manifest
    /// gate. Throws while locked.
    /// </summary>
    string AccountingFingerprint();

    /// <summary>
    /// Wraps one attachment's random DEK under the HKDF-derived
    /// attachment wrapping key (info="shiguang/diary-attachment/v1"),
    /// AAD-bound to the attachment + entry ids. The wrapped blob is
    /// what the attachment row stores; the Diary Key itself never
    /// leaves the session. Throws while locked. Default
    /// implementation throws so test fakes that never touch
    /// attachments need no change.
    /// </summary>
    byte[] WrapAttachmentDek(Guid attachmentId, Guid entryId, ReadOnlySpan<byte> dek) =>
        throw new NotSupportedException();

    /// <summary>
    /// Unwraps one attachment's DEK. Throws while locked and
    /// <see cref="Attachments.AttachmentDecryptionException"/> when
    /// the stored metadata is missing, tampered or transplanted.
    /// </summary>
    byte[] UnwrapAttachmentDek(Guid attachmentId, Guid entryId, ReadOnlySpan<byte> wrappedDek) =>
        throw new NotSupportedException();

    /// <summary>
    /// Encrypts one attachment's sync metadata (stage 2) under the
    /// HKDF-derived metadata key, AAD-bound to the entry id and the
    /// random server object id. Returns the base64 envelope that
    /// rides inside the entry payload; the server never sees the
    /// file name, plaintext hash or wrapped DEK. Throws while locked.
    /// </summary>
    string EncryptAttachmentMetadata(Guid entryId, string objectId, string metadataJson) =>
        throw new NotSupportedException();

    /// <summary>
    /// Decrypts a sync attachment-metadata envelope. Throws while
    /// locked and <see cref="Attachments.AttachmentDecryptionException"/>
    /// when the metadata is missing, tampered or transplanted.
    /// </summary>
    string DecryptAttachmentMetadata(Guid entryId, string objectId, string? envelopeBase64) =>
        throw new NotSupportedException();

    // ---- WebDAV sync key surface (plan freeze 1 / S1) ----
    // The sync key (HKDF domain shiguang/diary-sync/v1) is derived
    // inside the session from the Diary Key, used for exactly one
    // HMAC, and zeroed; it never leaves the session, is never an
    // encryption key, and exists only while unlocked. Callers get
    // hashes, never key material.

    /// <summary>Semantic hash (base64url) of a canonical payload under a sync label. Throws while locked.</summary>
    string ComputeSyncSemanticHash(string label, ReadOnlySpan<byte> canonicalPayload);

    /// <summary>Manifest HMAC (base64url) over the canonical manifest bytes. Throws while locked.</summary>
    string ComputeSyncManifestHmac(ReadOnlySpan<byte> canonicalManifestBytes);

    /// <summary>Key fingerprint for the join flow (freeze 3). Throws while locked.</summary>
    string SyncKeyFingerprint { get; }

    /// <summary>
    /// WebDAV join, empty-book arm (freeze 3 case 2): verifies
    /// <paramref name="password"/> unwraps the server library's
    /// key material AND that the unwrapped key's fingerprint
    /// equals <paramref name="expectedKeyFingerprint"/>, then
    /// replaces the local meta row and swaps the session key.
    /// The caller must have established the local book is empty
    /// (no entries) — entries encrypted under the discarded
    /// local key would become unreadable. Remembered-unlock
    /// custody wraps the OLD key, so it is cleared. A wrong
    /// password changes nothing on either side.
    /// </summary>
    Task<DiaryKeyAdoptionResult> AdoptRemoteKeyMaterialAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Verify-only arm of adoption: checks the password unwraps
    /// the library key and the fingerprint matches, WITHOUT
    /// persisting anything or touching the session. The
    /// export-clear-join flow runs this BEFORE clearing the
    /// local book, so a wrong library password can never cost
    /// the local data. Does not require the local book to be
    /// unlocked — the local book is being replaced, and the
    /// library password is the identity check.
    /// </summary>
    Task<DiaryKeyAdoptionResult> VerifyRemoteKeyMaterialAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>
    /// Adoption for the export-clear-join flow: the caller has
    /// exported a backup, verified the library password via
    /// <see cref="VerifyRemoteKeyMaterialAsync"/>, and cleared
    /// the local library. Unlike the empty-book arm this does
    /// NOT require the (discarded) local book to be unlocked —
    /// requiring that dead-ended the join with "locked" after
    /// the user had already exported and entered the library
    /// password (Mac, 2026-12-19).
    /// </summary>
    Task<DiaryKeyAdoptionResult> AdoptRemoteKeyMaterialReplacingLocalBookAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        CancellationToken cancellationToken = default) =>
        AdoptRemoteKeyMaterialAsync(
            record, password, expectedKeyFingerprint, cancellationToken);

    /// <summary>
    /// Password-changed-elsewhere alignment (freeze 3): verifies
    /// <paramref name="password"/> unwraps the manifest's newer
    /// key material to the SAME Diary Key this session holds,
    /// then replaces the local meta row so the new password
    /// becomes this device's password. The session key does not
    /// change; remembered unlock (which wraps the key, not the
    /// password) stays valid. Changing a password never revokes
    /// already-joined devices — this is alignment, not revocation.
    /// </summary>
    Task<DiaryKeyAdoptionResult> AlignKeyMaterialAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a sync key-material adoption/alignment attempt.</summary>
public enum DiaryKeyAdoptionResult
{
    Adopted,
    WrongPassword,

    /// <summary>Unwrapped key is not the library key the marker names (or not this session's key, for alignment).</summary>
    KeyMismatch,

    /// <summary>Material is malformed (bad KDF parameters / unsupported format or key version).</summary>
    InvalidMaterial,

    NotUnlocked,
}

/// <summary>Outcome of enabling remembered unlock (password verification + custody store).</summary>
public enum EnableRememberedUnlockResult
{
    Enabled,
    NotUnlocked,
    Unsupported,
    NoSecureLockScreen,
    SoftwareKeyRefused,
    TransientFailure,
}
