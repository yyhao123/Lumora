using Shiguang.Core.Accounting;
using Shiguang.Core.Sync;

namespace Shiguang.App.Services;

/// <summary>
/// Accounting WebDAV sync coordinator: V2-only rounds reusing
/// the diary-sync credential custody + insecure-http
/// acknowledgement + request gate (same WebDAV configuration,
/// own subtree). There is no per-line switch state here — the
/// unified master switch and its one-time disclosure are the
/// only gate, so callers authorize a round before starting it
/// and pass a recheck for the moment the round applies. Rounds
/// run only while the diary is unlocked; a schema/fingerprint
/// gate stops this line alone.
/// </summary>
public sealed class AccountingSyncCoordinator
{
    private readonly AccountingService _service;
    private readonly IWebDavCredentialCustodyService _custody;
    private readonly Func<CancellationToken, Task<bool>> _allowInsecureHttp;
    private readonly Func<WebDavCredentials, bool, IWebDavClient> _clientFactory;
    private readonly SemaphoreSlim _roundLock = new(1, 1);
    private volatile bool _packagePaused;

    internal async Task PauseForPackageSwitchAsync(CancellationToken cancellationToken)
    {
        _packagePaused = true;
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        _roundLock.Release();
    }

    internal void ResumeAfterPackageSwitchFailure() => _packagePaused = false;

    public AccountingSyncCoordinator(
        AccountingService service,
        IWebDavCredentialCustodyService custody,
        Func<CancellationToken, Task<bool>> allowInsecureHttp,
        Func<WebDavCredentials, bool, IWebDavClient> clientFactory)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _custody = custody ?? throw new ArgumentNullException(nameof(custody));
        _allowInsecureHttp = allowInsecureHttp
            ?? throw new ArgumentNullException(nameof(allowInsecureHttp));
        _clientFactory = clientFactory
            ?? throw new ArgumentNullException(nameof(clientFactory));
    }

    /// <summary>This device's accounting identity, if minted; never creates one.</summary>
    public async Task<string?> CurrentDeviceIdAsync(
        CancellationToken cancellationToken = default) =>
        await _service.Store.GetKvAsync(AccountingKvKeys.DeviceId, cancellationToken)
            .ConfigureAwait(false);

    /// <summary>Accounting is keyed by the diary key: locked diary = locked accounting.</summary>
    public bool IsUnlocked => _service.IsUnlocked;

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default)
    {
        var retrieved = await _custody.TryRetrieveAsync(cancellationToken).ConfigureAwait(false);
        return retrieved.Credentials is not null;
    }

    /// <summary>
    /// One round, authorized by the caller (unified master
    /// switch). Null when unconfigured, locked or paused —
    /// callers surface the reason separately.
    /// </summary>
    public Task<AccountingSyncResult?> SyncNowAsync(CancellationToken cancellationToken = default) =>
        SyncAfterAsync(Task.CompletedTask, cancellationToken);

    internal async Task<AccountingSyncResult?> SyncAfterAsync(
        Task diary, CancellationToken cancellationToken,
        Func<Task<bool>>? stillAllowed = null)
    {
        if (_packagePaused || !_service.IsUnlocked
            || (stillAllowed is not null
                && !await stillAllowed().ConfigureAwait(false)))
        {
            return null;
        }

        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_packagePaused)
            {
                return null;
            }

            var retrieved = await _custody.TryRetrieveAsync(cancellationToken)
                .ConfigureAwait(false);
            if (retrieved.Credentials is not { } credentials)
            {
                return null;
            }

            var allowInsecureHttp = await _allowInsecureHttp(cancellationToken)
                .ConfigureAwait(false);
            var client = _clientFactory(credentials, allowInsecureHttp);
            try
            {
                var engine = new AccountingSyncEngine(client, _service);
                if (diary.IsCompletedSuccessfully)
                {
                    if (stillAllowed is not null
                        && !await stillAllowed().ConfigureAwait(false))
                    {
                        return null;
                    }

                    return await engine.SyncAsync(cancellationToken).ConfigureAwait(false);
                }

                var fingerprint = _service.Fingerprint();
                return await engine.SyncAfterAsync(async () =>
                {
                    await diary.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_service.IsUnlocked
                        || (stillAllowed is not null
                            && !await stillAllowed().ConfigureAwait(false))
                        || fingerprint != _service.Fingerprint()
                        || (await _custody.TryRetrieveAsync(cancellationToken).ConfigureAwait(false)).Credentials != credentials
                        || await _allowInsecureHttp(cancellationToken).ConfigureAwait(false) != allowInsecureHttp)
                    {
                        throw new InvalidOperationException("Accounting sync configuration changed.");
                    }
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                (client as IDisposable)?.Dispose();
            }
        }
        finally
        {
            _roundLock.Release();
        }
    }
}
