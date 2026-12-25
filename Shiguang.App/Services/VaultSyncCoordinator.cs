using System.Security.Cryptography;
using System.Text;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;

namespace Shiguang.App.Services;

/// <summary>
/// Owns the vault-sync engine's lifecycle in the app. Shares the
/// diary-sync WebDAV configuration wholesale — same credential
/// custody, same request gate (shared rate-limit budget), same
/// client factory — but the opt-in, disclosure and triggers are
/// independent (decision pack §4): vault sync runs ONLY inside an
/// unlocked vault session (unlock pull, debounced publish after
/// changes, manual, best-effort publish before manual lock).
/// Locked vaults never background-merge.
/// </summary>
public sealed class VaultSyncCoordinator : IDisposable
{
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PublishBeforeLockTimeout = TimeSpan.FromSeconds(8);

    private readonly IVaultSyncLocalStore _store;
    private readonly IPasswordVaultRepository _repository;
    private readonly IVaultSession _session;
    private readonly IWebDavCredentialCustodyService _custody;
    private readonly ISyncLocalStore _diarySyncStore;
    private readonly Func<WebDavCredentials, bool, IWebDavClient> _clientFactory;
    private readonly SemaphoreSlim _engineLock = new(1, 1);

    // Serializes coordinator operations so an engine rebuild
    // (M2 credential/insecure-flag change) can never dispose a
    // client while a round is using it.
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private VaultSyncEngine? _engine;
    private IWebDavClient? _engineClient;

    // Hash of the credentials + insecure-http flag the cached
    // engine was built from; rechecked every operation (M2).
    private string? _engineFingerprint;
    private Timer? _debounceTimer;
    private bool _disposed;
    private volatile bool _packagePaused;

    internal async Task PauseForPackageSwitchAsync(CancellationToken cancellationToken)
    {
        _packagePaused = true;
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        _operationLock.Release();
    }

    internal void ResumeAfterPackageSwitchFailure() => _packagePaused = false;
    private readonly AsyncLocal<bool> _joining = new();

    public VaultSyncCoordinator(
        IVaultSyncLocalStore store,
        IPasswordVaultRepository repository,
        IVaultSession session,
        IWebDavCredentialCustodyService custody,
        ISyncLocalStore diarySyncStore,
        Func<WebDavCredentials, bool, IWebDavClient> clientFactory)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _custody = custody ?? throw new ArgumentNullException(nameof(custody));
        _diarySyncStore = diarySyncStore
            ?? throw new ArgumentNullException(nameof(diarySyncStore));
        _clientFactory = clientFactory
            ?? throw new ArgumentNullException(nameof(clientFactory));
        _session.StateChanged += OnSessionStateChanged;
    }

    /// <summary>Raised when status-visible state may have changed (may fire off UI thread).</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised after a round merged remote changes into the local vault.</summary>
    public event EventHandler? LocalDataChanged;

    public bool IsSyncing { get; private set; }

    public VaultSyncResult? LastResult { get; private set; }

    public VaultSyncException? LastError { get; private set; }

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var state = await _store.LoadAsync(cancellationToken).ConfigureAwait(false);
        return state.Enabled;
    }

    public async Task<VaultSyncLocalState> LoadStateAsync(
        CancellationToken cancellationToken = default) =>
        await _store.LoadAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>True when shared WebDAV credentials exist in custody.</summary>
    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default)
    {
        var retrieved = await _custody.TryRetrieveAsync(cancellationToken)
            .ConfigureAwait(false);
        return retrieved.Credentials is not null;
    }

    public async Task<VaultSyncServerAssessment> AssessServerAsync(
        CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
            return await engine.AssessServerAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public Task<VaultSyncResult> EnableAsync(
        string masterPassword, CancellationToken cancellationToken = default) =>
        RunAsync(
            engine => engine.EnableAsync(masterPassword, cancellationToken),
            cancellationToken);

    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
            if (engine is not null)
            {
                await engine.DisableAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _store.SetKvAsync(
                    new Dictionary<string, string?> { [VaultSyncKeys.Enabled] = null },
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _operationLock.Release();
        }

        Notify();
    }

    public Task<VaultSyncResult> JoinAsync(
        string masterPassword, string? chosenMetaHash = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(async engine =>
        {
            // Adoption raises StateChanged synchronously. The joining engine
            // already runs the authenticated pull under this operation lock.
            _joining.Value = true;
            try
            {
                return await engine.JoinAsync(masterPassword, chosenMetaHash, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally { _joining.Value = false; }
        }, cancellationToken);

    public Task<VaultSyncResult> DestroyLocalAndJoinAsync(
        string masterPassword, string localMasterPassword,
        string? chosenMetaHash = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(
            engine => engine.DestroyLocalAndJoinAsync(
                masterPassword, localMasterPassword, chosenMetaHash, cancellationToken),
            cancellationToken);

    public Task<VaultSyncResult> SyncNowAsync(CancellationToken cancellationToken = default) =>
        RunAsync(engine => engine.SyncNowAsync(cancellationToken), cancellationToken);

    // Borrow one request slot for the listing only. Keep the operation
    // lock so another local round cannot publish against this snapshot.
    internal Task<VaultSyncServerAssessment?> RunAfterAsync(
        Task predecessors, bool discover, Func<bool> allowed, CancellationToken token) =>
        RunAfterAsync(() => predecessors, discover, allowed, token);

    internal async Task<VaultSyncServerAssessment?> RunAfterAsync(
        Func<Task> waitForPredecessors, bool discover, Func<bool> allowed, CancellationToken token)
    {
        await _operationLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_packagePaused || !allowed()) return null;
            var enabled = await IsEnabledAsync(token).ConfigureAwait(false);
            if (!enabled && !discover) return null;
            var engine = await RequireEngineAsync(token).ConfigureAwait(false);
            async Task ResumeAsync()
            {
                await waitForPredecessors().ConfigureAwait(false);
                if (!allowed() || engine != await EnsureEngineAsync(token).ConfigureAwait(false)
                    || enabled != await IsEnabledAsync(token).ConfigureAwait(false))
                {
                    throw new VaultSyncException(VaultSyncErrorKind.Disabled, "configuration-changed");
                }
            }

            if (!enabled)
            {
                return await engine.AssessServerAfterAsync(ResumeAsync, token).ConfigureAwait(false);
            }

            if (!_session.IsUnlocked)
            {
                throw new VaultSyncException(VaultSyncErrorKind.Locked, "locked");
            }
            await RunLockedAsync(current => current.SyncAfterAsync(ResumeAsync, token), token, engine)
                .ConfigureAwait(false);
            return null;
        }
        finally { _operationLock.Release(); }
    }

    public async Task ResolveConflictAsync(
        string conflictId, bool keepLoser, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
            await engine.ResolveConflictAsync(conflictId, keepLoser, cancellationToken)
                .ConfigureAwait(false);
            Notify();
            LocalDataChanged?.Invoke(this, EventArgs.Empty);
            await RunLockedAsync(
                e => e.SyncNowAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public Task<VaultSyncResult> ResolveMetaConflictAsync(
        string chosenMetaHash, CancellationToken cancellationToken = default) =>
        RunAsync(
            engine => engine.ResolveMetaConflictAsync(chosenMetaHash, cancellationToken),
            cancellationToken);

    public async Task ResetDeviceIdentityAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var engine = await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
            await engine.ResetDeviceIdentityAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }

        Notify();
    }

    /// <summary>
    /// Debounced publish after a local vault change. The round
    /// itself decides whether anything actually needs uploading.
    /// </summary>
    public void NotifyVaultChanged()
    {
        if (_disposed || !_session.IsUnlocked)
        {
            return;
        }

        _debounceTimer ??= new Timer(
            _ => _ = DebounceTickAsync(), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _debounceTimer.Change(DebounceDelay, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Best-effort publish before a manual lock; bounded so it
    /// never blocks locking. Auto-lock cannot publish (the key is
    /// zeroed in the same transition) — the debounce + next
    /// unlock round cover it.
    /// </summary>
    public async Task PublishBeforeLockAsync()
    {
        try
        {
            if (!_session.IsUnlocked || !await IsEnabledAsync().ConfigureAwait(false))
            {
                return;
            }

            using var timeout = new CancellationTokenSource(PublishBeforeLockTimeout);
            await SyncNowAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CrashLog.Step($"vault-sync: publish-before-lock skipped ({ex.GetType().Name})");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.StateChanged -= OnSessionStateChanged;
        _debounceTimer?.Dispose();
        (_engineClient as IDisposable)?.Dispose();
        _engineClient = null;
        _engine = null;
        _engineFingerprint = null;
    }

    private async Task<VaultSyncResult> RunAsync(
        Func<VaultSyncEngine, Task<VaultSyncResult>> operation,
        CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunLockedAsync(operation, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task<VaultSyncResult> RunLockedAsync(
        Func<VaultSyncEngine, Task<VaultSyncResult>> operation,
        CancellationToken cancellationToken, VaultSyncEngine? engine = null)
    {
        engine ??= await RequireEngineAsync(cancellationToken).ConfigureAwait(false);
        IsSyncing = true;
        Notify();
        try
        {
            var result = await operation(engine).ConfigureAwait(false);
            LastResult = result;
            LastError = null;
            LocalDataChanged?.Invoke(this, EventArgs.Empty);
            return result;
        }
        catch (VaultSyncException ex)
        {
            LastError = ex;
            CrashLog.Step($"vault-sync: {ex.Kind} ({ex.Detail})");
            throw;
        }
        finally
        {
            IsSyncing = false;
            Notify();
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        Notify();
        if (_session.IsUnlocked && !_disposed && !_joining.Value)
        {
            // Unlock pull: the only background trigger, and only
            // while the vault key is in memory.
            _ = UnlockPullAsync();
        }
    }

    private async Task UnlockPullAsync()
    {
        try
        {
            if (await IsEnabledAsync().ConfigureAwait(false))
            {
                await SyncNowAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            CrashLog.Step($"vault-sync: unlock pull failed ({ex.GetType().Name})");
        }
    }

    private async Task DebounceTickAsync()
    {
        try
        {
            if (_disposed || !_session.IsUnlocked)
            {
                return;
            }

            if (await IsEnabledAsync().ConfigureAwait(false))
            {
                await SyncNowAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            CrashLog.Step($"vault-sync: debounced publish failed ({ex.GetType().Name})");
        }
    }

    private async Task<VaultSyncEngine> RequireEngineAsync(CancellationToken cancellationToken)
    {
        if (_packagePaused || _disposed)
        {
            throw new VaultSyncException(VaultSyncErrorKind.Disabled, "package-switch");
        }

        return await EnsureEngineAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new VaultSyncException(
                VaultSyncErrorKind.NotConfigured, "no-webdav-credentials");
    }

    /// <summary>
    /// M2: the cached engine is revalidated against custody
    /// credentials and the insecure-http acknowledgement on EVERY
    /// operation. Diary-sync reconfiguration (new server, new
    /// password, http acknowledgement flipped, credentials
    /// cleared) must not leave vault sync talking to the old
    /// endpoint with stale credentials — mismatch disposes the
    /// old client and rebuilds. Callers hold the operation lock,
    /// so disposal never races an in-flight round.
    /// </summary>
    private async Task<VaultSyncEngine?> EnsureEngineAsync(CancellationToken cancellationToken)
    {
        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var retrieved = await _custody.TryRetrieveAsync(cancellationToken)
                .ConfigureAwait(false);
            var allowInsecureHttp = await _diarySyncStore.GetMetaAsync(
                SyncMetaKeys.InsecureHttpAcknowledged, cancellationToken)
                .ConfigureAwait(false) == "1";
            var fingerprint = retrieved.Credentials is { } current
                ? EngineFingerprint(current, allowInsecureHttp)
                : null;

            if (_engine is not null && fingerprint == _engineFingerprint)
            {
                return _engine;
            }

            // Stale or vanished configuration: drop the cached
            // engine before rebuilding (or reporting unconfigured).
            (_engineClient as IDisposable)?.Dispose();
            _engineClient = null;
            _engine = null;
            _engineFingerprint = null;

            if (retrieved.Credentials is not { } credentials)
            {
                return null;
            }

            try
            {
                _engineClient = _clientFactory(credentials, allowInsecureHttp);
            }
            catch (Exception ex) when (ex is WebDavSyncException or ArgumentException)
            {
                CrashLog.Step("vault-sync: stored endpoint refused by policy");
                return null;
            }

            _engine = new VaultSyncEngine(_engineClient, _store, _repository, _session);
            _engineFingerprint = fingerprint;
            return _engine;
        }
        finally
        {
            _engineLock.Release();
        }
    }

    private static string EngineFingerprint(
        WebDavCredentials credentials, bool allowInsecureHttp)
    {
        // Hash only — the coordinator never retains a second
        // plaintext copy of the password for comparison.
        var material = string.Join(
            "\0",
            credentials.ServerUrl,
            credentials.Username,
            credentials.Password,
            allowInsecureHttp ? "insecure-http-ack" : "https-only");
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private void Notify() => StateChanged?.Invoke(this, EventArgs.Empty);
}
