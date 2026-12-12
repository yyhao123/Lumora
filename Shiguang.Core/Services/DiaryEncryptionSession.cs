using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.DiaryEncryption;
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
    private DiaryEncryptionMetaRecord? _meta;
    private DiaryKeyMaterial? _material;
    private byte[]? _diaryKey;
    private DateTimeOffset? _backgroundedAt;
    private DateTimeOffset _nextUnlockAllowedAt = DateTimeOffset.MinValue;
    private bool _initialized;

    public DiaryEncryptionSession(IDiaryEncryptionMetaStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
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

        var diaryKey = DiaryKeyMaterial.Unlock(_material, password, UnlockTimingSink);
        if (diaryKey is null)
        {
            Throttle.RecordFailure();
            _nextUnlockAllowedAt = now + Throttle.CurrentDelay;
            return DiaryUnlockResult.WrongPassword;
        }

        Throttle.RecordSuccess();
        _nextUnlockAllowedAt = DateTimeOffset.MinValue;
        SetUnlockedKey(diaryKey);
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
            // cached key must go with it.
            Lock();
        }
    }

    public bool IsAutoLockDue(DateTimeOffset now)
    {
        if (!IsUnlocked)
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
        if (IsUnlocked && LastActivityAt is { } last && now - last >= AutoLockAfter)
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
        if (IsUnlocked && _backgroundedAt is { } since && now - since >= BackgroundLockAfter)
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

    private byte[] RequireKey()
    {
        return _diaryKey ?? throw new InvalidOperationException("The diary is locked.");
    }

    private void SetUnlockedKey(byte[] diaryKey)
    {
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
