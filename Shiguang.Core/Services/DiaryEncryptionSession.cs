using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Vault;

namespace Shiguang.Core.Services;

/// <summary>
/// Default <see cref="IDiaryEncryptionSession"/>. Mirrors
/// <see cref="VaultSession"/> on purpose: the same throttle, the same
/// auto-lock shape (idle timeout plus background grace), and the same
/// "exactly one key buffer, zeroed on every lock transition"
/// discipline. Managed memory cannot guarantee physical erasure, so
/// the defense here is minimization: the Diary Key lives in a single
/// byte array, decrypted entry plaintext exists only while callers
/// hold it, and the key never enters a log, a crash report, or a
/// status message.
/// </summary>
public sealed class DiaryEncryptionSession : IDiaryEncryptionSession
{
    private readonly IDiaryEncryptionMetaStore _store;
    private readonly IDiaryKeyCustodyService? _custody;
    private readonly Func<CancellationToken, Task<Guid>>? _defaultBookIdProvider;

    // Remembered-unlock serialization (review M4): custody
    // operations run one at a time through this gate, and every
    // superseding act (lock, suspend, disable, clear, password
    // unlock) bumps the generation so a late-finishing unwrap is
    // discarded instead of resurrecting an unlocked session.
    private readonly SemaphoreSlim _custodyGate = new(1, 1);
    private long _generation;
    private bool _coldStartRememberedAttempted;
    private bool _rememberedInvalidatedNoticePending;

    // Review H2 self-heal: set when a retrieval fails with a
    // hardened platform failure (custody retained); the next
    // successful PASSWORD unlock re-stores custody. Manual/M2
    // suspension password entries never set it (retrieval was not
    // attempted, the wrapped blob is unharmed), and suspending /
    // disabling / clearing cancels a pending heal.
    private bool _rememberedSelfHealPending;

    // Remembered unlock active (enabled, not suspended, not
    // corrupt) suppresses idle/background auto-lock entirely: with
    // one-tap/cold-start entry the auto-lock page protects nothing
    // beyond the device lock screen and only interrupts (user
    // ruling 2026-12-18). Manual lock still suspends remembered
    // unlock and truly locks; disabling remembered unlock restores
    // the 5-minute idle / 1-minute background auto-lock. Cached
    // synchronously because the auto-lock checks are synchronous;
    // refreshed on every custody state transition below and on
    // initialize / password unlock. Unknown state fails closed
    // (auto-lock stays armed).
    private bool _rememberedUnlockActive;

    private DiaryEncryptionMetaRecord? _meta;
    private DiaryKeyMaterial? _material;
    private byte[]? _diaryKey;
    private DateTimeOffset? _backgroundedAt;
    private DateTimeOffset _nextUnlockAllowedAt = DateTimeOffset.MinValue;
    private bool _initialized;

    /// <param name="custody">
    /// Remembered-unlock custody (plan §2.3); null means the
    /// platform does not support it and every remembered path
    /// reports unsupported.
    /// </param>
    /// <param name="defaultBookIdProvider">
    /// Resolves the sole book's real id for the custody AAD binding
    /// (review M5 — never Guid.Empty). Production wires this to
    /// <c>IDiaryRepository.GetDefaultBookAsync</c>.
    /// </param>
    public DiaryEncryptionSession(
        IDiaryEncryptionMetaStore store,
        IDiaryKeyCustodyService? custody = null,
        Func<CancellationToken, Task<Guid>>? defaultBookIdProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _custody = custody;
        _defaultBookIdProvider = defaultBookIdProvider;
    }

    /// <summary>
    /// Bound on one remembered-unlock attempt; expiry is a transient
    /// failure (review M4) and the late result is discarded.
    /// </summary>
    public TimeSpan RememberedUnlockTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public bool IsRememberedUnlockSupported => _custody?.IsSupported == true;

    public bool RememberedUnlockInvalidatedNoticePending => _rememberedInvalidatedNoticePending;

    public void ConsumeRememberedUnlockInvalidatedNotice() =>
        _rememberedInvalidatedNoticePending = false;

    public bool RememberedUnlockTemporarilyUnavailable => _rememberedSelfHealPending;

    public Action<string>? RememberedDiagnosticSink { get; set; }

    private void LogRememberedDiagnostic(string line)
    {
        try
        {
            RememberedDiagnosticSink?.Invoke(line);
        }
        catch
        {
            // Diagnostics are best-effort by definition (H5).
        }
    }

    public bool HasEncryption => _meta is not null;

    public bool IsUnlocked => _diaryKey is not null;

    public UnlockThrottle Throttle { get; } = new();

    public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

    public DateTimeOffset? LastActivityAt { get; private set; }

    public Action<TimeSpan>? UnlockTimingSink { get; set; }

    public event EventHandler? StateChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        // Mark initialized BEFORE the store read: the store is backed
        // by the diary repository, whose schema guard must not
        // re-enter this method (it calls InitializeAsync itself after
        // migrating). A failed load clears the flag so the next call
        // retries instead of failing closed as "no encryption".
        _initialized = true;
        try
        {
            _meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
            _material = _meta?.ToMaterial();
            if (_meta is null)
            {
                // Review M8: no key material means any wrapped
                // remembered key is an orphan (close-encryption
                // crash window, restored data) — clear it and never
                // attempt an unlock against it.
                await ClearOrphanCustodyAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RefreshRememberedUnlockActiveAsync(cancellationToken).ConfigureAwait(false);
            }
            // A corrupt row (meta present, KDF parameter string
            // malformed) keeps _meta so HasEncryption stays true —
            // content operations must refuse rather than silently fall
            // back to plaintext. UnlockAsync reports it as
            // WrongPassword, like VaultSession does for corrupt vault
            // metadata.
        }
        catch
        {
            _initialized = false;
            throw;
        }
    }

    public async Task<DiaryUnlockResult> UnlockAsync(
        string password,
        CancellationToken cancellationToken = default)
    {
        if (_meta is null)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_meta is null)
            {
                return DiaryUnlockResult.NoEncryption;
            }
        }

        if (_material is null)
        {
            // Corrupt key-material row: indistinguishable from a wrong
            // password to the caller, and nothing here may leak why.
            return DiaryUnlockResult.WrongPassword;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < _nextUnlockAllowedAt)
        {
            return DiaryUnlockResult.Throttled;
        }

        // Argon2id derivation (64MiB/3/4, ~0.5 s by design) runs on a
        // thread-pool thread, never the caller's UI thread: the unlock
        // button's busy animation must keep moving instead of freezing
        // for the whole derivation (unlock-performance fix). Parameters
        // are unchanged — this is scheduling, not weakening.
        var material = _material;
        var diaryKey = await Task.Run(
            () => DiaryKeyMaterial.Unlock(material, password, UnlockTimingSink),
            cancellationToken).ConfigureAwait(false);
        if (diaryKey is null)
        {
            Throttle.RecordFailure();
            _nextUnlockAllowedAt = now + Throttle.CurrentDelay;
            return DiaryUnlockResult.WrongPassword;
        }

        Throttle.RecordSuccess();
        _nextUnlockAllowedAt = DateTimeOffset.MinValue;
        SetUnlockedKey(diaryKey);
        // One correct password entry lifts a manual-lock / lock-
        // screen-removal suspension (plan §三, review M2/M3). Best
        // effort: a persistence failure keeps the suspension (fail
        // closed) and never fails the unlock itself. ChangePassword
        // deliberately does NOT do this.
        await ClearSuspensionAfterPasswordUnlockAsync(cancellationToken).ConfigureAwait(false);
        // Review H2 self-heal: if the preceding retrieval failed
        // with a hardened platform failure, this password entry is
        // the trust basis (same grade as E6's enable re-entry) to
        // rebuild custody automatically. Never fails the unlock.
        if (_rememberedSelfHealPending)
        {
            _rememberedSelfHealPending = false;
            await SelfHealRememberedUnlockAsync(cancellationToken).ConfigureAwait(false);
        }

        // The password entry lifted any suspension (and may have
        // self-healed custody): re-read the authoritative state so
        // auto-lock suppression matches reality.
        await RefreshRememberedUnlockActiveAsync(cancellationToken).ConfigureAwait(false);
        return DiaryUnlockResult.Success;
    }

    public async Task SetupAsync(
        string password,
        VaultKdfParameters? parameters = null,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        // Single-book placeholder (C1 §2.3): bookId names the sole book
        // the single meta row binds to; nothing per-book exists yet to
        // route on. DiaryEncryptionService validates it against the
        // default book before calling here.
        _ = bookId;
        ArgumentNullException.ThrowIfNull(password);
        if (!DiaryPasswordPolicy.IsLongEnough(password))
        {
            throw new ArgumentException(
                $"Diary password must be at least {DiaryPasswordPolicy.MinLength} characters.",
                nameof(password));
        }

        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        if (_meta is not null)
        {
            throw new InvalidOperationException("A diary password is already set.");
        }

        // A wrapped key from a previous book incarnation must never
        // revive against the new Diary Key (review M8); the
        // verification-blob check would reject it, but clearing here
        // keeps custody honest from the start.
        await ClearOrphanCustodyAsync(cancellationToken).ConfigureAwait(false);

        var (material, diaryKey) = DiaryKeyMaterial.Create(password, parameters ?? VaultKdfParameters.CreateDefault());
        try
        {
            var now = DateTimeOffset.UtcNow;
            var record = DiaryEncryptionMetaRecord.FromMaterial(material, now);
            await _store.SaveMetaAsync(record, cancellationToken).ConfigureAwait(false);
            _meta = record;
            _material = material;
            SetUnlockedKey(diaryKey);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(diaryKey);
            throw;
        }
    }

    public async Task<bool> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        VaultKdfParameters? parameters = null,
        CancellationToken cancellationToken = default,
        Guid bookId = default)
    {
        _ = bookId; // Single-book placeholder, see SetupAsync.
        ArgumentNullException.ThrowIfNull(currentPassword);
        ArgumentNullException.ThrowIfNull(newPassword);
        if (!DiaryPasswordPolicy.IsLongEnough(newPassword))
        {
            return false;
        }

        if (_material is null || _meta is null || _diaryKey is null)
        {
            return false;
        }

        // Verify the current password against the material, and check
        // it unlocks THIS session's key — a mismatch means the
        // in-memory state is inconsistent (same guard as VaultSession).
        var verifiedKey = DiaryKeyMaterial.Unlock(_material, currentPassword);
        if (verifiedKey is null)
        {
            return false;
        }

        try
        {
            if (!CryptographicOperations.FixedTimeEquals(verifiedKey, _diaryKey))
            {
                return false;
            }

            var reWrapped = DiaryKeyMaterial.ChangePassword(
                newPassword, parameters ?? VaultKdfParameters.CreateDefault(), _diaryKey);
            var record = _meta.WithRewrappedMaterial(reWrapped, DateTimeOffset.UtcNow);
            await _store.SaveMetaAsync(record, cancellationToken).ConfigureAwait(false);
            _meta = record;
            _material = reWrapped;
            Touch();
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verifiedKey);
        }
    }

    public async Task ReloadMetaAsync(CancellationToken cancellationToken = default)
    {
        var meta = await _store.GetMetaAsync(cancellationToken).ConfigureAwait(false);
        _meta = meta;
        _material = meta?.ToMaterial();
        if (meta is null)
        {
            // The key material is gone (close-encryption flow): the
            // cached key must go with it, and so must the wrapped
            // remembered key and its platform key (review M8).
            Lock();
            await ClearOrphanCustodyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public bool IsAutoLockDue(DateTimeOffset now)
    {
        if (!IsUnlocked || _rememberedUnlockActive)
        {
            return false;
        }

        if (LastActivityAt is { } last && now - last >= AutoLockAfter)
        {
            return true;
        }

        return _backgroundedAt is { } since && now - since >= BackgroundLockAfter;
    }

    public TimeSpan UnlockWaitRemaining(DateTimeOffset now)
    {
        var remaining = _nextUnlockAllowedAt - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public void Lock()
    {
        // Supersede any in-flight remembered attempt (review M4).
        Interlocked.Increment(ref _generation);
        if (_diaryKey is not null)
        {
            CryptographicOperations.ZeroMemory(_diaryKey);
            _diaryKey = null;
        }

        LastActivityAt = null;
        _backgroundedAt = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Touch(DateTimeOffset? now = null)
    {
        if (IsUnlocked)
        {
            LastActivityAt = now ?? DateTimeOffset.UtcNow;
        }
    }

    public bool CheckAutoLock(DateTimeOffset now)
    {
        if (IsUnlocked && !_rememberedUnlockActive
            && LastActivityAt is { } last && now - last >= AutoLockAfter)
        {
            Lock();
            return true;
        }

        return false;
    }

    public void NotifyBackgrounded(DateTimeOffset now)
    {
        if (IsUnlocked)
        {
            _backgroundedAt = now;
        }
    }

    public bool CheckForegrounded(DateTimeOffset now)
    {
        if (IsUnlocked && !_rememberedUnlockActive
            && _backgroundedAt is { } since && now - since >= BackgroundLockAfter)
        {
            Lock();
            return true;
        }

        _backgroundedAt = null;
        return false;
    }

    public string EncryptContent(Guid entryId, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var key = RequireKey();
        return DiaryCrypto.Encrypt(key, entryId, Encoding.UTF8.GetBytes(plaintext));
    }

    public string DecryptContent(Guid entryId, string envelopeBase64)
    {
        ArgumentNullException.ThrowIfNull(envelopeBase64);
        var key = RequireKey();
        var plaintext = DiaryCrypto.Decrypt(key, entryId, envelopeBase64);
        return Encoding.UTF8.GetString(plaintext);
    }

    public string EncryptAccounting(
        Accounting.AccountingEnvelopeDto envelope, string plaintext)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(plaintext);
        return Accounting.AccountingCrypto.Encrypt(
            RequireKey(), envelope, Encoding.UTF8.GetBytes(plaintext));
    }

    public string DecryptAccounting(Accounting.AccountingEnvelopeDto envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var plaintext = Accounting.AccountingCrypto.Decrypt(RequireKey(), envelope);
        return Encoding.UTF8.GetString(plaintext);
    }

    public string AccountingFingerprint() =>
        Accounting.AccountingCrypto.Fingerprint(RequireKey());

    public byte[] WrapAttachmentDek(Guid attachmentId, Guid entryId, ReadOnlySpan<byte> dek) =>
        Attachments.AttachmentCrypto.WrapDek(RequireKey(), attachmentId, entryId, dek);

    public byte[] UnwrapAttachmentDek(
        Guid attachmentId, Guid entryId, ReadOnlySpan<byte> wrappedDek) =>
        Attachments.AttachmentCrypto.UnwrapDek(RequireKey(), attachmentId, entryId, wrappedDek);

    public string EncryptAttachmentMetadata(Guid entryId, string objectId, string metadataJson)
    {
        ArgumentNullException.ThrowIfNull(metadataJson);
        return Attachments.AttachmentCrypto.EncryptMetadata(
            RequireKey(), entryId, objectId, Encoding.UTF8.GetBytes(metadataJson));
    }

    public string DecryptAttachmentMetadata(Guid entryId, string objectId, string? envelopeBase64) =>
        Encoding.UTF8.GetString(Attachments.AttachmentCrypto.DecryptMetadata(
            RequireKey(), entryId, objectId, envelopeBase64));

    // ---- WebDAV sync key surface (plan freeze 1 / S1) ----
    // Derive-use-zero per call: the sync key is an HMAC key only,
    // lives in memory for the unlocked session, and is never
    // persisted, never in custody, never sent to the server.
    // Diary-content encryption (DiaryCrypto) is untouched.

    public string ComputeSyncSemanticHash(string label, ReadOnlySpan<byte> canonicalPayload)
    {
        var syncKey = Sync.SyncKeyDerivation.DeriveSyncKey(RequireKey());
        try
        {
            return Sync.SyncKeyDerivation.ComputeSemanticHash(syncKey, label, canonicalPayload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(syncKey);
        }
    }

    public string ComputeSyncManifestHmac(ReadOnlySpan<byte> canonicalManifestBytes)
    {
        var syncKey = Sync.SyncKeyDerivation.DeriveSyncKey(RequireKey());
        try
        {
            return Sync.SyncKeyDerivation.ComputeManifestHmac(syncKey, canonicalManifestBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(syncKey);
        }
    }

    public string SyncKeyFingerprint
    {
        get
        {
            var syncKey = Sync.SyncKeyDerivation.DeriveSyncKey(RequireKey());
            try
            {
                return Sync.SyncKeyDerivation.ComputeKeyFingerprint(syncKey);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(syncKey);
            }
        }
    }

    // ---- Remembered unlock (plan §2.3/§三, reviews M1/M2/M4/M7/M8) ----

    public async Task<DiaryKeyCustodyState> GetRememberedUnlockStateAsync(
        CancellationToken cancellationToken = default)
    {
        if (_custody is null)
        {
            return DiaryKeyCustodyState.Unsupported;
        }

        try
        {
            var state = await _custody.GetStateAsync(cancellationToken).ConfigureAwait(false);
            _rememberedUnlockActive = state.CanAttemptUnlock;
            return state;
        }
        catch
        {
            _rememberedUnlockActive = false;
            // State reads fail closed: report corrupt, never enabled.
            return new DiaryKeyCustodyState(
                _custody.IsSupported, false, false,
                DiaryKeyCustodySecurityLevel.Unknown, IsCorrupt: true);
        }
    }

    private async Task RefreshRememberedUnlockActiveAsync(CancellationToken cancellationToken)
    {
        if (_custody is null || !_custody.IsSupported)
        {
            _rememberedUnlockActive = false;
            return;
        }

        try
        {
            var state = await _custody.GetStateAsync(cancellationToken).ConfigureAwait(false);
            _rememberedUnlockActive = state.CanAttemptUnlock;
        }
        catch
        {
            _rememberedUnlockActive = false;
        }
    }

    public async Task<DiaryRememberedUnlockResult> TryColdStartRememberedUnlockAsync(
        CancellationToken cancellationToken = default)
    {
        // M4: at most one automatic attempt per process, flagged
        // here in the session so activity recreation or a second
        // shell cannot repeat it.
        if (_coldStartRememberedAttempted)
        {
            return DiaryRememberedUnlockResult.AlreadyAttempted;
        }

        _coldStartRememberedAttempted = true;
        return await UnlockRememberedAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DiaryRememberedUnlockResult> UnlockRememberedAsync(
        CancellationToken cancellationToken = default)
    {
        if (_custody is null || !_custody.IsSupported)
        {
            return DiaryRememberedUnlockResult.Unsupported;
        }

        if (IsUnlocked)
        {
            return DiaryRememberedUnlockResult.Success;
        }

        if (_meta is null)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_meta is null)
            {
                // M8: no meta, no attempt, and any orphan wrapped
                // key is cleared (InitializeAsync does this on the
                // cold path; repeat here for meta deleted since).
                await ClearOrphanCustodyAsync(cancellationToken).ConfigureAwait(false);
                return DiaryRememberedUnlockResult.NoEncryption;
            }
        }

        var generation = Interlocked.Read(ref _generation);
        var attempt = UnlockRememberedCoreAsync(generation, cancellationToken);
        var finished = await Task.WhenAny(
            attempt, Task.Delay(RememberedUnlockTimeout)).ConfigureAwait(false);
        if (finished != attempt)
        {
            // M4: timeout is transient, and bumping the generation
            // guarantees the late unwrap is discarded (and zeroed)
            // when it eventually lands. The attempt keeps holding
            // the custody gate until then, so no enable/disable can
            // interleave with its possible permanent-invalidation
            // clear.
            Interlocked.Increment(ref _generation);
            _ = attempt.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
            // A timeout is a retained-custody transient like any
            // other: the password entry that follows self-heals,
            // and the log says which branch ran (the silent
            // branches are what made the Windows occasional
            // unlock page undiagnosable).
            _rememberedSelfHealPending = true;
            LogRememberedDiagnostic("custody: retrieve result=TransientFailure exception=Timeout");
            return DiaryRememberedUnlockResult.TransientFailure;
        }

        return await attempt.ConfigureAwait(false);
    }

    private async Task<DiaryRememberedUnlockResult> UnlockRememberedCoreAsync(
        long generation,
        CancellationToken cancellationToken)
    {
        byte[]? diaryKey = null;
        await _custodyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsUnlocked)
            {
                return DiaryRememberedUnlockResult.Success;
            }

            if (_meta is null)
            {
                return DiaryRememberedUnlockResult.NoEncryption;
            }

            var bookId = await ResolveBookIdAsync(cancellationToken).ConfigureAwait(false);
            if (bookId == Guid.Empty)
            {
                // No real book id, no AAD binding, no attempt (M5).
                // Custody itself was never touched, so this is a
                // retained transient: mark self-heal pending so the
                // password entry that follows rebuilds custody
                // instead of leaving the next cold start to hit the
                // same silent branch again.
                _rememberedSelfHealPending = true;
                LogRememberedDiagnostic(
                    "custody: retrieve result=TransientFailure exception=BookIdUnavailable");
                return DiaryRememberedUnlockResult.TransientFailure;
            }

            var retrieved = await _custody!
                .TryRetrieveAsync(bookId, _meta.KeyVersion, cancellationToken)
                .ConfigureAwait(false);
            switch (retrieved.Outcome)
            {
                case DiaryKeyCustodyRetrieveOutcome.NotEnabled:
                    _rememberedUnlockActive = false;
                    return DiaryRememberedUnlockResult.NotEnabled;
                case DiaryKeyCustodyRetrieveOutcome.Suspended:
                    _rememberedUnlockActive = false;
                    return DiaryRememberedUnlockResult.Suspended;
                case DiaryKeyCustodyRetrieveOutcome.NoSecureLockScreen:
                    _rememberedUnlockActive = false;
                    return DiaryRememberedUnlockResult.NoSecureLockScreen;
                case DiaryKeyCustodyRetrieveOutcome.Unsupported:
                    _rememberedUnlockActive = false;
                    return DiaryRememberedUnlockResult.Unsupported;
                case DiaryKeyCustodyRetrieveOutcome.TransientFailure:
                    // H2: custody was retained; the password entry
                    // that follows self-heals it.
                    _rememberedSelfHealPending = true;
                    return DiaryRememberedUnlockResult.TransientFailure;
                case DiaryKeyCustodyRetrieveOutcome.PermanentlyInvalidated:
                    _rememberedUnlockActive = false;
                    _rememberedSelfHealPending = false;
                    _rememberedInvalidatedNoticePending = true;
                    return DiaryRememberedUnlockResult.PermanentlyInvalidated;
            }

            diaryKey = retrieved.DiaryKey;
            if (diaryKey is null || diaryKey.Length != DiaryKeyMaterial.DiaryKeySizeBytes)
            {
                if (diaryKey is not null)
                {
                    CryptographicOperations.ZeroMemory(diaryKey);
                    diaryKey = null;
                }

                await _custody.ClearAsync(
                    cancellationToken, DiaryKeyCustodyClearReason.VerificationMismatch)
                    .ConfigureAwait(false);
                _rememberedUnlockActive = false;
                _rememberedSelfHealPending = false;
                _rememberedInvalidatedNoticePending = true;
                return DiaryRememberedUnlockResult.PermanentlyInvalidated;
            }

            if (_material is null)
            {
                // Corrupt meta row: the unwrapped key cannot be
                // verified, so it must not enter the session — but
                // custody did nothing wrong, so nothing is cleared
                // (M1: not a permanent-invalidation class).
                CryptographicOperations.ZeroMemory(diaryKey);
                diaryKey = null;
                LogRememberedDiagnostic(
                    "custody: retrieve result=TransientFailure exception=CorruptMeta");
                return DiaryRememberedUnlockResult.TransientFailure;
            }

            // §2.1: the verification blob is the second gate — it
            // proves this is the CURRENT meta's Diary Key, which is
            // what stops a revived old wrapped blob.
            if (!DiaryKeyMaterial.VerifyVerificationBlob(diaryKey, _material.VerificationBlob))
            {
                CryptographicOperations.ZeroMemory(diaryKey);
                diaryKey = null;
                await _custody.ClearAsync(
                    cancellationToken, DiaryKeyCustodyClearReason.VerificationMismatch)
                    .ConfigureAwait(false);
                _rememberedUnlockActive = false;
                _rememberedSelfHealPending = false;
                _rememberedInvalidatedNoticePending = true;
                return DiaryRememberedUnlockResult.PermanentlyInvalidated;
            }

            if (Interlocked.Read(ref _generation) != generation)
            {
                // M4: a manual lock / disable / close landed while
                // the unwrap was in flight. Discard, stay locked,
                // clear nothing (the suspension stands).
                CryptographicOperations.ZeroMemory(diaryKey);
                diaryKey = null;
                return DiaryRememberedUnlockResult.Discarded;
            }

            // Same entry path as a password unlock; the throttle is
            // neither consulted nor recorded (plan §2.3).
            _rememberedSelfHealPending = false;
            _rememberedUnlockActive = true;
            SetUnlockedKey(diaryKey);
            diaryKey = null;
            return DiaryRememberedUnlockResult.Success;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (diaryKey is not null)
            {
                CryptographicOperations.ZeroMemory(diaryKey);
            }

            // M1: an unexpected custody/IO failure is transient,
            // custody retained, password entry self-heals (H2) —
            // and it must leave a diagnostic line, never a silent
            // branch.
            _rememberedSelfHealPending = true;
            LogRememberedDiagnostic(
                $"custody: retrieve result=TransientFailure exception={ex.GetType().FullName}");
            return DiaryRememberedUnlockResult.TransientFailure;
        }
        finally
        {
            _custodyGate.Release();
        }
    }

    public bool VerifyPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (_material is null || _diaryKey is null)
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < _nextUnlockAllowedAt)
        {
            return false;
        }

        // M7: derive the candidate and compare against the session
        // key; the candidate is always zeroed and the session key,
        // activity clock and suspension are untouched.
        var candidate = DiaryKeyMaterial.Unlock(_material, password);
        if (candidate is null)
        {
            Throttle.RecordFailure();
            _nextUnlockAllowedAt = now + Throttle.CurrentDelay;
            return false;
        }

        try
        {
            if (!CryptographicOperations.FixedTimeEquals(candidate, _diaryKey))
            {
                Throttle.RecordFailure();
                _nextUnlockAllowedAt = now + Throttle.CurrentDelay;
                return false;
            }

            Throttle.RecordSuccess();
            _nextUnlockAllowedAt = DateTimeOffset.MinValue;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidate);
        }
    }

    public async Task<EnableRememberedUnlockResult> EnableRememberedUnlockAsync(
        CancellationToken cancellationToken = default)
    {
        if (_custody is null || !_custody.IsSupported)
        {
            return EnableRememberedUnlockResult.Unsupported;
        }

        if (_meta is null || _diaryKey is null)
        {
            return EnableRememberedUnlockResult.NotUnlocked;
        }

        // No second password entry: enabling is reachable only
        // from the unlocked session, where the password was
        // already entered; wrap the current Diary Key directly.
        var bookId = await ResolveBookIdAsync(cancellationToken).ConfigureAwait(false);
        if (bookId == Guid.Empty)
        {
            return EnableRememberedUnlockResult.TransientFailure;
        }

        // M7 trust boundary: custody receives a copy; the copy is
        // zeroed here as soon as the store call returns.
        var generation = Interlocked.Read(ref _generation);
        var copy = (byte[])_diaryKey.Clone();
        await _custodyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Interlocked.Read(ref _generation) != generation || _diaryKey is null)
            {
                // A lock/disable superseded this enable while it
                // queued behind an attempt: do not resurrect
                // remembered unlock behind the manual lock.
                return EnableRememberedUnlockResult.TransientFailure;
            }

            var result = await _custody
                .StoreAsync(bookId, _meta.KeyVersion, copy, cancellationToken)
                .ConfigureAwait(false);
            _rememberedUnlockActive = result == DiaryKeyCustodyStoreResult.Stored;
            return result switch
            {
                DiaryKeyCustodyStoreResult.Stored => EnableRememberedUnlockResult.Enabled,
                DiaryKeyCustodyStoreResult.Unsupported => EnableRememberedUnlockResult.Unsupported,
                DiaryKeyCustodyStoreResult.NoSecureLockScreen =>
                    EnableRememberedUnlockResult.NoSecureLockScreen,
                DiaryKeyCustodyStoreResult.SoftwareKeyRefused =>
                    EnableRememberedUnlockResult.SoftwareKeyRefused,
                _ => EnableRememberedUnlockResult.TransientFailure,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EnableRememberedUnlockResult.TransientFailure;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
            _custodyGate.Release();
        }
    }

    public async Task DisableRememberedUnlockAsync(CancellationToken cancellationToken = default)
    {
        // Supersede any in-flight attempt before waiting for the
        // gate, so its late result is discarded (M4).
        Interlocked.Increment(ref _generation);
        _rememberedSelfHealPending = false;
        _rememberedUnlockActive = false;
        // Auto-lock re-arms from the disable moment, not from the
        // last activity before it (which may be long past while
        // remembered unlock suppressed locking).
        Touch();
        _backgroundedAt = null;
        await ClearCustodySerializedAsync(
            DiaryKeyCustodyClearReason.SwitchDisabled, cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearRememberedUnlockAsync(
        CancellationToken cancellationToken = default,
        DiaryKeyCustodyClearReason reason = DiaryKeyCustodyClearReason.CloseEncryption)
    {
        Interlocked.Increment(ref _generation);
        _rememberedSelfHealPending = false;
        _rememberedUnlockActive = false;
        await ClearCustodySerializedAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SuspendRememberedUnlockAsync(
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _generation);
        _rememberedUnlockActive = false;
        // H2 boundary: a manual/M2 suspension cancels any pending
        // self-heal — the password entry that lifts the suspension
        // must not rebuild custody behind the manual lock.
        _rememberedSelfHealPending = false;
        if (_custody is null || !_custody.IsSupported)
        {
            return true;
        }

        var operation = SuspendCoreAsync(cancellationToken);
        var finished = await Task.WhenAny(
            operation, Task.Delay(RememberedUnlockTimeout)).ConfigureAwait(false);
        if (finished != operation)
        {
            // Bounded wait (M3/M4): report persistence failure so the
            // lock coordinator degrades to clearing custody; the
            // queued suspension still runs serialized afterwards.
            _ = operation.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
            return false;
        }

        return await operation.ConfigureAwait(false);
    }

    private async Task<bool> SuspendCoreAsync(CancellationToken cancellationToken)
    {
        // Deliberately NOT behind the session custody gate: a
        // manual lock must persist its suspension while a one-tap
        // unwrap is still in flight (the generation bump already
        // discards that attempt). Custody's own gate orders this
        // against store/clear.
        try
        {
            return await _custody!.SetSuspendedAsync(true, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private async Task ClearCustodySerializedAsync(
        DiaryKeyCustodyClearReason reason,
        CancellationToken cancellationToken)
    {
        _rememberedUnlockActive = false;
        if (_custody is null || !_custody.IsSupported)
        {
            return;
        }

        var operation = ClearCoreAsync(reason, cancellationToken);
        var finished = await Task.WhenAny(
            operation, Task.Delay(RememberedUnlockTimeout)).ConfigureAwait(false);
        if (finished != operation)
        {
            _ = operation.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private async Task ClearCoreAsync(
        DiaryKeyCustodyClearReason reason,
        CancellationToken cancellationToken)
    {
        // Not behind the session custody gate, for the same reason
        // as SuspendCoreAsync: disable/close must land while an
        // unwrap is in flight; the generation bump discards it.
        try
        {
            await _custody!.ClearAsync(cancellationToken, reason).ConfigureAwait(false);
        }
        catch
        {
            // Best effort: orphan cleanup retries on the next cold
            // start / meta reload.
        }
    }

    private async Task ClearOrphanCustodyAsync(CancellationToken cancellationToken)
    {
        if (_custody is null || !_custody.IsSupported)
        {
            return;
        }

        await ClearCustodySerializedAsync(
            DiaryKeyCustodyClearReason.OrphanCleanup, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Review H2 self-heal: re-store custody after a hardened
    /// retrieval failure + successful password unlock. The trust
    /// basis is the just-completed password verification (E6
    /// grade); the user already had remembered unlock on, so this
    /// is not a silent downgrade. A failed re-store turns the
    /// switch honestly off (custody cleared) instead of leaving a
    /// zombie On. Bounded and best-effort: never fails the unlock.
    /// </summary>
    private async Task SelfHealRememberedUnlockAsync(CancellationToken cancellationToken)
    {
        if (_custody is null || !_custody.IsSupported || _meta is null || _diaryKey is null)
        {
            return;
        }

        LogRememberedDiagnostic("custody: self-heal triggered");
        var operation = SelfHealCoreAsync(cancellationToken);
        var finished = await Task.WhenAny(
            operation, Task.Delay(RememberedUnlockTimeout)).ConfigureAwait(false);
        if (finished != operation)
        {
            _ = operation.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
            LogRememberedDiagnostic("custody: self-heal result=Timeout");
        }
    }

    private async Task SelfHealCoreAsync(CancellationToken cancellationToken)
    {
        var bookId = await ResolveBookIdAsync(cancellationToken).ConfigureAwait(false);
        if (bookId == Guid.Empty || _meta is null || _diaryKey is null)
        {
            LogRememberedDiagnostic("custody: self-heal result=TransientFailure");
            return;
        }

        var copy = (byte[])_diaryKey.Clone();
        await _custodyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_diaryKey is null)
            {
                // Locked again while queued: do not rebuild behind
                // the lock; the next failure + password entry heals.
                LogRememberedDiagnostic("custody: self-heal result=Discarded");
                return;
            }

            var result = await _custody!
                .StoreAsync(bookId, _meta.KeyVersion, copy, cancellationToken)
                .ConfigureAwait(false);
            LogRememberedDiagnostic($"custody: self-heal result={result}");
            _rememberedUnlockActive = result == DiaryKeyCustodyStoreResult.Stored;
            if (result != DiaryKeyCustodyStoreResult.Stored)
            {
                // Honest off: no zombie switch.
                await _custody.ClearAsync(
                    cancellationToken, DiaryKeyCustodyClearReason.SelfHealRebuild)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _rememberedUnlockActive = false;
            LogRememberedDiagnostic(
                $"custody: self-heal result=TransientFailure exception={ex.GetType().FullName}");
            try
            {
                await _custody!.ClearAsync(
                    cancellationToken, DiaryKeyCustodyClearReason.SelfHealRebuild)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best effort; state reads fail closed regardless.
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
            _custodyGate.Release();
        }
    }

    private async Task ClearSuspensionAfterPasswordUnlockAsync(CancellationToken cancellationToken)
    {
        if (_custody is null || !_custody.IsSupported)
        {
            return;
        }

        // Bounded: a hung custody operation must never hang a
        // successful password unlock. The queued clear still runs
        // serialized afterwards; until it lands the suspension
        // stands (fail closed).
        var operation = ClearSuspensionCoreAsync(cancellationToken);
        var finished = await Task.WhenAny(
            operation, Task.Delay(RememberedUnlockTimeout)).ConfigureAwait(false);
        if (finished != operation)
        {
            _ = operation.ContinueWith(
                static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private async Task ClearSuspensionCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            // False (no secure lock screen yet, or IO failure) keeps
            // the suspension — fail closed, retry on the next
            // password unlock.
            await _custody!.SetSuspendedAsync(false, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Never fail a password unlock over suspension bookkeeping.
        }
    }

    /// <summary>
    /// Resolves the custody AAD book id with a short bounded
    /// retry. Production reads it from the diary database
    /// (<c>GetDefaultBookAsync</c> → schema guard), so a second
    /// not-yet-closed instance holding the database, or a
    /// momentary IO failure, used to fail the whole cold-start
    /// remembered attempt before custody was even consulted —
    /// the user saw the unlock page despite a healthy wrapped
    /// key (Windows report 2026-12-20). Three attempts over
    /// ~200 ms absorb that class; a provider that keeps failing
    /// still degrades to Guid.Empty (no AAD, no attempt, M5),
    /// now with a diagnostic line per failure instead of silence.
    /// </summary>
    private async Task<Guid> ResolveBookIdAsync(CancellationToken cancellationToken)
    {
        if (_defaultBookIdProvider is null)
        {
            return Guid.Empty;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await _defaultBookIdProvider(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogRememberedDiagnostic(
                    $"custody: book-id resolve attempt={attempt} "
                    + $"exception={ex.GetType().FullName}");
                if (attempt >= 3)
                {
                    return Guid.Empty;
                }

                await Task.Delay(
                    attempt == 1 ? 50 : 150, cancellationToken).ConfigureAwait(false);
            }
        }
    }


    private byte[] RequireKey()
    {
        return _diaryKey ?? throw new InvalidOperationException("The diary is locked.");
    }


    // ---- WebDAV sync key-material adoption / alignment (B3, freeze 3) ----

    public Task<DiaryKeyAdoptionResult> AdoptRemoteKeyMaterialAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        CancellationToken cancellationToken = default) =>
        AdoptRemoteKeyMaterialCoreAsync(
            record, password, expectedKeyFingerprint,
            replacingLocalBook: false, cancellationToken);

    public Task<DiaryKeyAdoptionResult> VerifyRemoteKeyMaterialAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedKeyFingerprint);
        var (result, candidateKey) = TryUnwrapLibraryKey(
            record, password, expectedKeyFingerprint);
        if (candidateKey is not null)
        {
            CryptographicOperations.ZeroMemory(candidateKey);
        }

        return Task.FromResult(result);
    }

    public Task<DiaryKeyAdoptionResult> AdoptRemoteKeyMaterialReplacingLocalBookAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        CancellationToken cancellationToken = default) =>
        AdoptRemoteKeyMaterialCoreAsync(
            record, password, expectedKeyFingerprint,
            replacingLocalBook: true, cancellationToken);

    /// <summary>
    /// Unwraps the library key and checks the marker
    /// fingerprint. On success the caller owns the key bytes
    /// and must zero them; on failure they are already zeroed.
    /// </summary>
    private (DiaryKeyAdoptionResult Result, byte[]? Key) TryUnwrapLibraryKey(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint)
    {
        var material = ValidateAdoptableMaterial(record);
        if (material is null)
        {
            return (DiaryKeyAdoptionResult.InvalidMaterial, null);
        }

        var candidateKey = DiaryKeyMaterial.Unlock(material, password, UnlockTimingSink);
        if (candidateKey is null)
        {
            return (DiaryKeyAdoptionResult.WrongPassword, null);
        }

        // The marker's fingerprint is the identity check: the
        // password may unwrap SOME key, but only the library
        // key may replace the local meta (freeze 3).
        var syncKey = Sync.SyncKeyDerivation.DeriveSyncKey(candidateKey);
        string fingerprint;
        try
        {
            fingerprint = Sync.SyncKeyDerivation.ComputeKeyFingerprint(syncKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(syncKey);
        }

        if (!string.Equals(fingerprint, expectedKeyFingerprint, StringComparison.Ordinal))
        {
            CryptographicOperations.ZeroMemory(candidateKey);
            return (DiaryKeyAdoptionResult.KeyMismatch, null);
        }

        return (DiaryKeyAdoptionResult.Adopted, candidateKey);
    }

    private async Task<DiaryKeyAdoptionResult> AdoptRemoteKeyMaterialCoreAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        string expectedKeyFingerprint,
        bool replacingLocalBook,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedKeyFingerprint);
        if (!replacingLocalBook && _meta is not null && _diaryKey is null)
        {
            // Existing book but locked: refuse. No book at all
            // (_meta null, first run) may adopt directly — the
            // password unwraps the library key and creates the
            // local book meta in one step. The replacing arm
            // (export-clear-join) skips this: the locked local
            // book is being discarded after backup export and
            // library-password verification.
            return DiaryKeyAdoptionResult.NotUnlocked;
        }

        var material = ValidateAdoptableMaterial(record);
        if (material is null)
        {
            return DiaryKeyAdoptionResult.InvalidMaterial;
        }

        var (unwrapResult, candidateKey) = TryUnwrapLibraryKey(
            record, password, expectedKeyFingerprint);
        if (unwrapResult != DiaryKeyAdoptionResult.Adopted || candidateKey is null)
        {
            return unwrapResult;
        }

        try
        {
            await _store.SaveMetaAsync(record, cancellationToken).ConfigureAwait(false);
            _meta = record;
            _material = material;
            // Custody wraps the discarded empty-book key; it must
            // never revive against the adopted key (review M8).
            await ClearOrphanCustodyAsync(cancellationToken).ConfigureAwait(false);
            SetUnlockedKey(candidateKey);
            candidateKey = null;
            return DiaryKeyAdoptionResult.Adopted;
        }
        finally
        {
            if (candidateKey is not null)
            {
                CryptographicOperations.ZeroMemory(candidateKey);
            }
        }
    }

    public async Task<DiaryKeyAdoptionResult> AlignKeyMaterialAsync(
        DiaryEncryptionMetaRecord record,
        string password,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(password);
        if (_diaryKey is null)
        {
            return DiaryKeyAdoptionResult.NotUnlocked;
        }

        var material = ValidateAdoptableMaterial(record);
        if (material is null)
        {
            return DiaryKeyAdoptionResult.InvalidMaterial;
        }

        var candidateKey = DiaryKeyMaterial.Unlock(material, password, UnlockTimingSink);
        if (candidateKey is null)
        {
            return DiaryKeyAdoptionResult.WrongPassword;
        }

        try
        {
            // Alignment only: the newer material must wrap the
            // very key this session already holds. Anything else
            // is a different library and must go through the join
            // flow, never a silent meta swap.
            if (!CryptographicOperations.FixedTimeEquals(candidateKey, _diaryKey))
            {
                return DiaryKeyAdoptionResult.KeyMismatch;
            }

            await _store.SaveMetaAsync(record, cancellationToken).ConfigureAwait(false);
            _meta = record;
            _material = material;
            Touch();
            return DiaryKeyAdoptionResult.Adopted;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(candidateKey);
        }
    }

    private static DiaryKeyMaterial? ValidateAdoptableMaterial(DiaryEncryptionMetaRecord record)
    {
        if (record.FormatVersion != DiaryEncryptionMetaRecord.CurrentFormatVersion
            || record.KeyVersion != DiaryEncryptionMetaRecord.CurrentKeyVersion
            || record.WrappedDiaryKey.Length == 0
            || record.VerificationBlob.Length == 0)
        {
            return null;
        }

        return record.ToMaterial();
    }

    private void SetUnlockedKey(byte[] diaryKey)
    {
        Interlocked.Increment(ref _generation);
        if (_diaryKey is not null)
        {
            CryptographicOperations.ZeroMemory(_diaryKey);
        }

        _diaryKey = diaryKey;
        LastActivityAt = DateTimeOffset.UtcNow;
        _backgroundedAt = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
