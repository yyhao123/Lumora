using System.Buffers.Binary;
using System.Text;

namespace Shiguang.Core.Platform;

/// <summary>
/// Outcome of storing (enabling) remembered unlock. The refusal
/// outcomes are deliberately distinct result codes, never a silent
/// downgrade: no secure lock screen (review M2) and a software-level
/// Keystore key (review M5) both refuse to enable, and the caller
/// (F2 switch UI) must be able to say which.
/// </summary>
public enum DiaryKeyCustodyStoreResult
{
    Stored,
    Unsupported,
    NoSecureLockScreen,
    SoftwareKeyRefused,
    TransientFailure,
}

/// <summary>
/// Outcome of one remembered-unlock retrieval. The permanent /
/// transient split is the load-bearing distinction of the whole
/// feature (review M1, hardened by review H1): only
/// <see cref="PermanentlyInvalidated"/> clears the wrapped key and
/// the platform key and may show the "remembered unlock has expired"
/// line on the login page, and it may only be reached on locally
/// provable evidence (corrupt state file, non-32-byte plaintext,
/// verification-blob mismatch). A platform unwrap failure is never
/// proof of permanence — OEM exception taxonomies are unreliable
/// (1.0.25 device bug) — so every platform failure is transient:
/// the wrapped key and the switch are kept, the password is the
/// fallback this time, and a successful password entry self-heals
/// custody by re-storing (review H2).
/// </summary>
public enum DiaryKeyCustodyRetrieveOutcome
{
    Retrieved,

    /// <summary>Remembered unlock is off (no wrapped key stored).</summary>
    NotEnabled,

    /// <summary>Enabled but suspended (manual lock): password required once.</summary>
    Suspended,

    /// <summary>
    /// The device no longer has a secure lock screen (review M2):
    /// retrieval was refused, the suspension flag was persisted, and
    /// a password unlock after a secure lock screen is restored
    /// clears it. Not an invalidation — nothing was deleted.
    /// </summary>
    NoSecureLockScreen,

    /// <summary>
    /// Permanent invalidation on locally provable evidence only
    /// (review H1): corrupt/malformed state file, unwrapped
    /// plaintext that is not exactly one Diary Key, or a
    /// verification-blob mismatch. Platform unwrap failures (tag
    /// failure, alias missing, KeyPermanentlyInvalidated, DPAPI
    /// refusal) are NOT this outcome. The wrapped key and platform
    /// key have already been cleared when this is returned.
    /// </summary>
    PermanentlyInvalidated,

    /// <summary>
    /// Transient failure (reviews M1/H1): any platform unwrap
    /// failure — device locked / BFU, face unlock not
    /// re-authorizing the key, tag failure, alias missing,
    /// KeyPermanentlyInvalidated, DPAPI refusal, a Keystore or IO
    /// error, or a timeout upstream. Nothing was cleared; the next
    /// cold start retries and a password unlock self-heals (H2).
    /// </summary>
    TransientFailure,

    Unsupported,
}

/// <summary>
/// Result of one retrieval. On <see cref="DiaryKeyCustodyRetrieveOutcome.Retrieved"/>
/// <see cref="DiaryKey"/> carries the unwrapped Diary Key and
/// ownership passes to the caller (the session), which zeroes it
/// after taking it over; on every other outcome it is null.
/// </summary>
public sealed record DiaryKeyCustodyRetrieveResult(
    DiaryKeyCustodyRetrieveOutcome Outcome,
    byte[]? DiaryKey)
{
    public static DiaryKeyCustodyRetrieveResult Fail(DiaryKeyCustodyRetrieveOutcome outcome) =>
        new(outcome, null);
}

/// <summary>Security level of the platform wrapping key, recorded at generation (review M5).</summary>
public enum DiaryKeyCustodySecurityLevel
{
    Unknown = 0,

    /// <summary>Software-only key: enabling is refused, so this is never persisted by a successful store.</summary>
    Software = 1,

    TrustedEnvironment = 2,
    StrongBox = 3,

    /// <summary>Hardware-backed, exact level not reported by the platform.</summary>
    HardwareUnspecified = 4,

    /// <summary>
    /// Windows DPAPI, current-user scope (F2, review M8): any process
    /// running as the same Windows user can unwrap, and the lock
    /// screen does not enforce anything — a deliberately weaker tier
    /// than Android hardware custody, disclosed as such in the UI.
    /// Recorded distinctly so the state file never claims a hardware
    /// level it does not have.
    /// </summary>
    DpapiCurrentUser = 5,

    /// <summary>macOS login Keychain: wrapping key readable by same-user processes the item ACL admits; weaker than Android hardware custody, disclosed in the UI.</summary>
    MacKeychain = 6,
}

/// <summary>
/// Snapshot of the remembered-unlock state model (F1 freezes the
/// shape; the F2 switch UI binds to it). The state lives only in the
/// custody directory's single state file — never in the settings
/// database, never synced (plan §2.2).
/// </summary>
public sealed record DiaryKeyCustodyState(
    bool IsSupported,
    bool IsEnabled,
    bool IsSuspended,
    DiaryKeyCustodySecurityLevel SecurityLevel,
    bool IsCorrupt)
{
    public static DiaryKeyCustodyState Unsupported { get; } =
        new(false, false, false, DiaryKeyCustodySecurityLevel.Unknown, false);

    public static DiaryKeyCustodyState Disabled { get; } =
        new(true, false, false, DiaryKeyCustodySecurityLevel.Unknown, false);

    /// <summary>One-tap / cold-start automatic unlock may be attempted right now.</summary>
    public bool CanAttemptUnlock => IsSupported && IsEnabled && !IsSuspended && !IsCorrupt;
}

/// <summary>
/// Default-on policy, approved by the user 2026-12-12 (E1): a brand
/// new book's setup checkbox defaults to checked, while an existing
/// user who already set a password stays off until they explicitly
/// enable it in book management (no silent downgrade on upgrade).
/// Absence of a custody state file therefore means disabled; the
/// wizard checkbox (F2) reads <see cref="DefaultCheckedForNewBook"/>.
/// </summary>
public static class RememberUnlockDefaults
{
    public const bool DefaultCheckedForNewBook = true;
    public const bool DefaultEnabledForExistingUser = false;
}

/// <summary>
/// The wrapped Diary Key format and its AAD (plan §2.1, review M5),
/// frozen: <c>version(1B) ‖ IV(12B) ‖ AES-256-GCM ciphertext(32B) ‖
/// tag(16B)</c> = exactly 61 bytes, strictly length-checked before
/// any unwrap attempt. The AAD binds the domain string, the format
/// version, the REAL book id (never <see cref="Guid.Empty"/> — the
/// single-book placeholder must not leak into the AAD, or multi-book
/// would inherit a meaningless binding) and the key version, with a
/// fixed encoding: UTF-8 domain ‖ version byte ‖ Guid raw bytes
/// (<see cref="Guid.ToByteArray()"/>) ‖ key version as a 4-byte
/// big-endian integer.
/// </summary>
public static class RememberedDiaryKeyFormat
{
    public const string Domain = "shiguang.diary.remembered.v1";
    public const byte FormatVersion = 1;
    public const int IvSizeBytes = 12;
    public const int TagSizeBytes = 16;
    public const int DiaryKeySizeBytes = 32;
    public const int WrappedSizeBytes = 1 + IvSizeBytes + DiaryKeySizeBytes + TagSizeBytes;

    public static byte[] BuildAad(Guid bookId, int keyVersion)
    {
        if (bookId == Guid.Empty)
        {
            throw new ArgumentException(
                "Remembered-unlock AAD must bind the real book id, never Guid.Empty.",
                nameof(bookId));
        }

        var domain = Encoding.UTF8.GetBytes(Domain);
        var aad = new byte[domain.Length + 1 + 16 + 4];
        domain.CopyTo(aad, 0);
        aad[domain.Length] = FormatVersion;
        bookId.ToByteArray().CopyTo(aad, domain.Length + 1);
        BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(domain.Length + 1 + 16), keyVersion);
        return aad;
    }

    /// <summary>Strict shape check (review M5): exact length and known version, before any unwrap.</summary>
    public static bool IsWellFormed(ReadOnlySpan<byte> wrapped) =>
        wrapped.Length == WrappedSizeBytes && wrapped[0] == FormatVersion;
}

/// <summary>
/// Platform custody for the remembered Diary Key (plan §2.2, shape
/// mirroring <see cref="IBiometricUnlockService"/>): Android wraps
/// the Diary Key under a non-exportable Keystore AES-256-GCM key and
/// keeps the wrapped blob plus the enabled/suspended flags in one
/// atomically-replaced file in the app-private no-backup directory;
/// every other platform gets the unsupported default in F1 (Windows
/// DPAPI is F2).
///
/// Trust boundary (review M7): the raw Diary Key crosses only
/// between the diary session and this service's implementation. The
/// session hands <see cref="StoreAsync"/> a copy it zeroes
/// immediately after the call, and takes ownership of the buffer
/// <see cref="TryRetrieveAsync"/> returns. View-models and shells
/// only ever see result codes and <see cref="DiaryKeyCustodyState"/>.
/// The password and the KEK are never stored anywhere by this
/// feature — only the Diary Key, wrapped.
/// </summary>
/// <summary>
/// Why custody was cleared (review H5): every clear is logged with
/// exactly one of these reasons, so a device log can distinguish a
/// user action from an invalidation without recording any key
/// material.
/// </summary>
public enum DiaryKeyCustodyClearReason
{
    SwitchDisabled,
    CloseEncryption,
    OrphanCleanup,
    CorruptState,
    VerificationMismatch,
    SuspensionPersistFailureDegrade,
    StoreFailureCleanup,
    SelfHealRebuild,
}

public interface IDiaryKeyCustodyService
{
    /// <summary>True when this platform has a custody implementation at all.</summary>
    bool IsSupported { get; }

    /// <summary>
    /// Optional diagnostic sink (review H5, mirroring the session's
    /// UnlockTimingSink precedent): receives one line per store /
    /// retrieve / clear / state-read classification. Lines carry
    /// only result codes, exception type full names, security
    /// levels and clear-reason enums — never key material, wrapped
    /// bytes, IVs, passwords, book ids or exception messages
    /// (review H6; the log file is user-retrievable).
    /// </summary>
    Action<string>? DiagnosticSink { get; set; }

    /// <summary>Current enabled/suspended snapshot; never throws, corrupt state reads fail-closed.</summary>
    Task<DiaryKeyCustodyState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Enables remembered unlock for <paramref name="bookId"/>:
    /// generates a fresh platform wrapping key (any same-alias key is
    /// deleted first), wraps <paramref name="diaryKey"/> and persists
    /// wrapped blob + enabled state atomically. Refuses with a
    /// distinct result code when there is no secure lock screen
    /// (M2) or the generated key is software-level (M5).
    /// </summary>
    Task<DiaryKeyCustodyStoreResult> StoreAsync(
        Guid bookId,
        int keyVersion,
        ReadOnlyMemory<byte> diaryKey,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One retrieval attempt, classified per reviews M1/H1 (see
    /// <see cref="DiaryKeyCustodyRetrieveOutcome"/>). Permanent
    /// invalidation (locally provable evidence only) clears the
    /// wrapped blob and the platform key before returning; every
    /// platform failure is transient and clears nothing.
    /// </summary>
    Task<DiaryKeyCustodyRetrieveResult> TryRetrieveAsync(
        Guid bookId,
        int keyVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists (fsync) or clears the manual-lock suspension flag
    /// (review M3). Returns false when the flag could not be
    /// persisted — the caller then degrades to clearing custody
    /// entirely rather than pretending the suspension holds.
    /// Clearing the suspension additionally requires a secure lock
    /// screen to be present again (review M2); without one it
    /// returns false and the suspension stands. No-op success when
    /// remembered unlock is not enabled.
    /// </summary>
    Task<bool> SetSuspendedAsync(bool suspended, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the wrapped blob, the state and the platform key
    /// (disable switch, close encryption, orphan cleanup). Best
    /// effort: returns whether everything is gone.
    /// <paramref name="reason"/> is logged with the clear (H5).
    /// </summary>
    Task<bool> ClearAsync(
        CancellationToken cancellationToken = default,
        DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.SwitchDisabled);
}
