using System.Security.Cryptography;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Vault;

namespace Shiguang.Core.Services;

/// <summary>
/// Default <see cref="IVaultSession"/>. Managed memory cannot guarantee
/// physical erasure, so the defense here is minimization: exactly one
/// key buffer, zeroed on every lock transition, and no decrypted state
/// cached anywhere in the session (entries are decrypted by callers on
/// demand and dropped with the page).
/// </summary>
public sealed class VaultSession : IVaultSession
{
    /// <summary>Storage format version written into PasswordVaultMeta.FormatVersion.</summary>
    public const int CurrentFormatVersion = 1;

    private readonly IPasswordVaultRepository _repository;
    private PasswordVaultMetaRecord? _meta;
    private byte[]? _vaultKey;
    private DateTimeOffset? _backgroundedAt;
    private DateTimeOffset _nextUnlockAllowedAt = DateTimeOffset.MinValue;

    public VaultSession(IPasswordVaultRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public bool HasVault => _meta is not null;

    public bool IsUnlocked => _vaultKey is not null;

    public UnlockThrottle Throttle { get; } = new();

    public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

    public DateTimeOffset? LastActivityAt { get; private set; }

    public event EventHandler? StateChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _meta = await _repository.GetMetaAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default)
    {
        if (HasVault)
        {
            throw new InvalidOperationException("A vault already exists.");
        }

        var (material, vaultKey) = VaultCrypto.CreateVault(masterPassword);
        var now = DateTimeOffset.UtcNow;
        _meta = new PasswordVaultMetaRecord(
            CurrentFormatVersion,
            material.KdfParameters.Serialize(),
            material.WrappedVaultKey,
            material.VerificationBlob,
            now,
            now);
        await _repository.SaveMetaAsync(_meta, cancellationToken).ConfigureAwait(false);
        SetUnlockedKey(vaultKey);
    }

    public async Task<VaultUnlockResult> UnlockAsync(
        string masterPassword,
        CancellationToken cancellationToken = default)
    {
        if (_meta is null)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
            if (_meta is null)
            {
                return VaultUnlockResult.NoVault;
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (now < _nextUnlockAllowedAt)
        {
            return VaultUnlockResult.Throttled;
        }

        if (!VaultKdfParameters.TryParse(_meta.KdfParameters, out var parameters) || parameters is null)
        {
            // Corrupted metadata: indistinguishable from a wrong password
            // to the caller, and nothing here may leak why.
            return VaultUnlockResult.WrongPassword;
        }

        var material = new VaultKeyMaterial(parameters, _meta.WrappedVaultKey, _meta.VerificationBlob);
        var vaultKey = VaultCrypto.Unlock(material, masterPassword);
        if (vaultKey is null)
        {
            Throttle.RecordFailure();
            _nextUnlockAllowedAt = now + Throttle.CurrentDelay;
            return VaultUnlockResult.WrongPassword;
        }

        Throttle.RecordSuccess();
        _nextUnlockAllowedAt = DateTimeOffset.MinValue;
        SetUnlockedKey(vaultKey);
        return VaultUnlockResult.Success;
    }

    public TimeSpan UnlockWaitRemaining(DateTimeOffset now)
    {
        var remaining = _nextUnlockAllowedAt - now;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public async Task<bool> ChangeMasterPasswordAsync(
        string currentMasterPassword,
        string newMasterPassword,
        CancellationToken cancellationToken = default)
    {
        if (_meta is null || _vaultKey is null)
        {
            return false;
        }

        if (!VaultKdfParameters.TryParse(_meta.KdfParameters, out var parameters) || parameters is null)
        {
            return false;
        }

        var material = new VaultKeyMaterial(parameters, _meta.WrappedVaultKey, _meta.VerificationBlob);
        var verifiedKey = VaultCrypto.Unlock(material, currentMasterPassword);
        if (verifiedKey is null)
        {
            return false;
        }

        try
        {
            // The password being changed must unlock THIS session's key —
            // a mismatch here means the in-memory state is inconsistent.
            if (!CryptographicOperations.FixedTimeEquals(verifiedKey, _vaultKey))
            {
                return false;
            }

            var reWrapped = VaultCrypto.ChangeMasterPassword(newMasterPassword, _vaultKey);
            _meta = _meta with
            {
                KdfParameters = reWrapped.KdfParameters.Serialize(),
                WrappedVaultKey = reWrapped.WrappedVaultKey,
                VerificationBlob = reWrapped.VerificationBlob,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await _repository.SaveMetaAsync(_meta, cancellationToken).ConfigureAwait(false);
            Touch();
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(verifiedKey);
        }
    }

    public void Lock()
    {
        if (_vaultKey is not null)
        {
            CryptographicOperations.ZeroMemory(_vaultKey);
            _vaultKey = null;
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

    public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext)
    {
        return VaultCrypto.Encrypt(RequireKey(), plaintext);
    }

    public byte[] DecryptPayload(ReadOnlySpan<byte> blob)
    {
        return VaultCrypto.Decrypt(RequireKey(), blob);
    }

    public bool TryCopyVaultKey(out byte[] vaultKey)
    {
        if (_vaultKey is null)
        {
            vaultKey = [];
            return false;
        }

        vaultKey = _vaultKey.ToArray();
        return true;
    }

    public Task AdoptJoinedVaultAsync(
        PasswordVaultMetaRecord meta, byte[] vaultKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(vaultKey);
        _meta = meta;
        SetUnlockedKey(vaultKey);
        return Task.CompletedTask;
    }

    public void ReplaceMeta(PasswordVaultMetaRecord meta)
    {
        ArgumentNullException.ThrowIfNull(meta);
        _meta = meta;
    }

    public void ResetAfterDestroy()
    {
        Lock();
        _meta = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private byte[] RequireKey()
    {
        return _vaultKey ?? throw new InvalidOperationException("The vault is locked.");
    }

    private void SetUnlockedKey(byte[] vaultKey)
    {
        if (_vaultKey is not null)
        {
            CryptographicOperations.ZeroMemory(_vaultKey);
        }

        _vaultKey = vaultKey;
        LastActivityAt = DateTimeOffset.UtcNow;
        _backgroundedAt = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
