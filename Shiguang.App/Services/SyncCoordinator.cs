using Shiguang.App.Diagnostics;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Sync;

namespace Shiguang.App.Services;

/// <summary>Outcome of the configure step (probe + custody + join assessment).</summary>
public sealed record SyncConfigureResult(
    bool Success,
    SyncJoinAssessment? Assessment,
    WebDavErrorKind? ErrorKind,
    string? ErrorDetail);

/// <summary>
/// Owns the WebDAV sync engine's lifecycle in the app (B3):
/// builds the transport from custody credentials, runs the
/// capability probe during configuration, and wires the
/// triggers — app open/close, debounced edits (5 s quiet /
/// 30 s interval, enforced by the engine), manual, and
/// unlock-resume (M14: manual lock pauses, unlock补一轮）.
/// Sync runs only in an unlocked session and only when the
/// user enabled it; there is no polling of the server (the
/// debounce timer only reads the local pending count).
/// </summary>
public sealed class SyncCoordinator : IDisposable
{
    private readonly ISyncLocalStore _store;
    private readonly IDiaryEncryptionSession _session;
    private readonly IWebDavCredentialCustodyService _custody;
    private readonly IWebDavRequestGate _gate;
    private readonly string _noBackupDirectory;
    private readonly Func<WebDavCredentials, bool, IWebDavClient> _clientFactory;
    private readonly DiarySearchIndexRebuildJob? _rebuildJob;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _appOpenDelay;
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private readonly ISyncV4LocalStore _v4Store;
    private readonly SemaphoreSlim _v4RoundLock = new(1, 1);
    private V4DiarySyncService? _v4;
    private WebDavCredentials? _credentials;
    private bool _allowInsecureHttp;
    private Timer? _debounceTimer;
    private Timer? _retryTimer;
    private DateTimeOffset? _lastRoundStartedAt;
    private long _backgroundedAtUtcTicks;
    private int _coldStartCheckPending;
    private int _coldStartRoundScheduled;
    // Unlock-reveal gate (unlock-performance fix): the unlock-resume
    // round used to fire the instant the session unlocked, competing
    // with the first-screen refresh for SQLite/CPU and then forcing a
    // second full surface refresh when it pulled changes. The gate is
    // armed at startup and on every lock; an unlock while armed only
    // records the pending round. The shell releases the gate once the
    // first screen is revealed, and exactly one UnlockResume round
    // runs then — every unlock still pulls the latest (no freshness
    // skip), it just no longer blocks the reveal. A safety timeout
    // releases the gate if a shell path forgets, so sync can never
    // wedge shut.
    private int _unlockGateArmed = 1;
    private int _unlockSyncPending;
    private int _unlockGateGeneration;
    private int _stuckPendingCount;
    private DateTimeOffset? _stuckRoundAt;
    private bool _initialized;
    private bool _disposed;
    private volatile bool _packagePaused;
    private int _activePackageRounds;

    internal async Task PauseForPackageSwitchAsync(CancellationToken cancellationToken)
    {
        _packagePaused = true;
        while (Volatile.Read(ref _activePackageRounds) != 0)
        {
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    internal void ResumeAfterPackageSwitchFailure() => _packagePaused = false;

    public SyncCoordinator(
        ISyncLocalStore store,
        IDiaryEncryptionSession session,
        IWebDavCredentialCustodyService custody,
        IWebDavRequestGate gate,
        string noBackupDirectory,
        Func<WebDavCredentials, bool, IWebDavClient> clientFactory,
        ISyncV4LocalStore v4Store,
        DiarySearchIndexRebuildJob? rebuildJob = null,
        TimeProvider? timeProvider = null,
        TimeSpan? appOpenDelay = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _custody = custody ?? throw new ArgumentNullException(nameof(custody));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _noBackupDirectory = noBackupDirectory
            ?? throw new ArgumentNullException(nameof(noBackupDirectory));
        _clientFactory = clientFactory
            ?? throw new ArgumentNullException(nameof(clientFactory));
        _rebuildJob = rebuildJob;
        _v4Store = v4Store ?? throw new ArgumentNullException(nameof(v4Store));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _appOpenDelay = appOpenDelay ?? TimeSpan.FromSeconds(3);
        _session.StateChanged += OnSessionStateChanged;
    }

    /// <summary>Raised whenever status-visible state may have changed.</summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Raised after a sync round / join applied
    /// changes to the local store (pulled entries, tombstones,
    /// categories, templates, settings). Shells subscribe to
    /// reload diary surfaces — list, statistics, category/tag
    /// counts — which otherwise keep their pre-sync values
    /// (2026-12-15 desktop acceptance: entries pulled but the
    /// statistics rail stayed at 0). May fire off the UI thread.
    /// </summary>
    public event EventHandler? LocalDataChanged;

    public bool IsCustodySupported => _custody.IsSupported;

    /// <summary>Latest V4 progress snapshot.</summary>
    public ContentSyncV4Progress? LastV4Progress { get; private set; }

    public bool IsEnabled { get; private set; }

    public bool IsConfigured => _credentials is not null;

    public string? ServerUrl => _credentials?.ServerUrl;

    public string? Username => _credentials?.Username;

    public bool IsSyncing { get; private set; }

    /// <summary>
    /// True while a diary editing session is open (mobile editor
    /// page / desktop dirty editor). Automatic edit-driven rounds
    /// stay silent so sync never reloads surfaces under the
    /// cursor or spins the button mid-writing (2026-12-20 user
    /// report: cursor jumped to first line); local autosave and
    /// dirty marks are unaffected, and leaving the editor runs
    /// one EditorExit round. Foreground rounds (window
    /// re-activated mid-edit) stay silent too — alt-tabbing
    /// back into a half-written entry must not spin the
    /// button or reload surfaces; the EditorExit round on
    /// leaving covers the pull. Manual and app-close rounds
    /// remain explicit user/device actions and still run.
    /// </summary>
    public bool IsEditingSession { get; private set; }

    public void SetEditingSession(bool editing)
    {
        if (IsEditingSession == editing) return;
        IsEditingSession = editing;
        Notify();
    }

    /// <summary>Editor closed / entry switched: end the session and sync only if local changes are pending.</summary>
    public async Task NotifyEditorExitedAsync(CancellationToken cancellationToken = default)
    {
        var wasEditing = IsEditingSession;
        IsEditingSession = false;
        Notify();
        if (!wasEditing || !IsEnabled || !_session.IsUnlocked || IsSyncing)
        {
            return;
        }

        // Only run an EditorExit upload round when local work
        // is actually pending (avoids burning requests on
        // unmodified views, reverted edits, or edits an
        // autosave already synced).
        var pending = await _store.PendingCountAsync(cancellationToken)
            .ConfigureAwait(false);
        if (pending == 0)
        {
            CrashLog.Step(
                "sync-round: line=diary trigger=EditorExit outcome=NoChange requests=0 "
                + $"gateUsed={_gate.RequestsInWindow}/{_gate.Budget} "
                + "pushed=0 pulled=0 gcDeleted=0 pending=0 skipped=no-pending");
            return;
        }

        await SyncNowAsync(SyncTrigger.EditorExit, cancellationToken)
            .ConfigureAwait(false);
    }

    public SyncResult? LastResult { get; private set; }

    /// <summary>Per-round metrics from the last diary sync round (isolated from rolling window).</summary>
    public SyncRoundMetrics? LastRoundMetrics { get; private set; }

    /// <summary>
    /// Loads enabled/credentials state and, when enabled and
    /// unlocked, runs the app-open round. Called by both shells
    /// after their own initialization; idempotent.
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        try
        {
            IsEnabled = await _store.GetMetaAsync(
                SyncMetaKeys.Enabled, cancellationToken).ConfigureAwait(false) == "1";
            _allowInsecureHttp = await _store.GetMetaAsync(
                SyncMetaKeys.InsecureHttpAcknowledged, cancellationToken)
                .ConfigureAwait(false) == "1";
            await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            StartDebounceTimer();
            Notify();
            if (IsEnabled)
            {
                // Cold start must always run one lightweight
                // remote check (ignoring the 5-minute idle
                // freshness gate): local PendingCount == 0
                // cannot prove another device did not upload
                // while this app was closed. If the session is
                // locked at startup, keep the pending flag so
                // unlock runs that deferred startup check once.
                Interlocked.Exchange(ref _coldStartCheckPending, 1);
                if (_session.IsUnlocked)
                {
                    ScheduleColdStartRoundOnce();
                }
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncCoordinator.InitializeAsync", ex);
        }
    }

    /// <summary>
    /// Records when the app actually went to the background
    /// (mobile Deactivated/Background or desktop minimized) so
    /// resuming can distinguish a brief window switch from a
    /// real return after time away.
    /// </summary>
    public void NotifyBackgrounded()
    {
        Interlocked.Exchange(ref _backgroundedAtUtcTicks, _timeProvider.GetUtcNow().UtcTicks);
    }

    /// <summary>
    /// Foreground trigger: the user just came back to this
    /// device (desktop window activated / mobile app resumed).
    /// There is no server polling, so without this a phone edit
    /// uploaded while the desktop sat open in the background
    /// stayed invisible until a manual sync or a restart
    /// (2026-12-19 user report). Throttled to one round per
    /// 20 s across all triggers (5 min while nothing is
    /// pending locally) so alt-tabbing cannot spend
    /// the 坚果云 request budget, while switching back after
    /// time away still pulls promptly; locked/disabled/
    /// uninitialized or a pending cold-start check is a no-op.
    /// </summary>
    public async Task NotifyForegroundAsync(
        CancellationToken cancellationToken = default)
    {
        if (_disposed || !_initialized || !IsEnabled
            || !_session.IsUnlocked || IsSyncing)
        {
            return;
        }

        // Initial window activation during cold start must not
        // race with or duplicate the scheduled AppOpen check.
        if (Volatile.Read(ref _coldStartCheckPending) == 1)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        var backgroundedTicks = Interlocked.Exchange(ref _backgroundedAtUtcTicks, 0);
        if (backgroundedTicks != 0)
        {
            var bg = new DateTimeOffset(backgroundedTicks, TimeSpan.Zero);
            var away = now - bg;
            if (away < TimeSpan.FromSeconds(20))
            {
                return;
            }

            if (away < AutomaticRoundFreshness
                && _lastRoundStartedAt is not null
                && await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false) == 0)
            {
                return;
            }
        }
        else if (_lastRoundStartedAt is null
                 && !await IsAutomaticRoundDueAsync(cancellationToken)
                     .ConfigureAwait(false))
        {
            // No round has run in this session yet and no
            // cold-start check is pending; apply the idle
            // freshness gate.
            return;
        }
        else if (_lastRoundStartedAt is { } last)
        {
            var sinceLast = now - last;
            if (sinceLast < TimeSpan.FromSeconds(20))
            {
                return;
            }

            // Idle throttle (2026-12-22 budget pass): with
            // nothing pending locally, a foreground round is a
            // pure pull check that still re-reads every shard;
            // alt-tabbing every minute burned the request
            // budget. Five minutes when idle, 20 s when there
            // is local work to push. Manual sync is unaffected.
            if (sinceLast < AutomaticRoundFreshness
                && await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false) == 0)
            {
                return;
            }
        }

        await SyncNowAsync(SyncTrigger.Foreground, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Freshness window for automatic foreground/resume rounds:
    /// a successful sync younger than this with nothing pending
    /// locally needs no repeat round on ordinary window
    /// activation. Cold start always performs one lightweight
    /// remote check regardless of this window. Manual sync is
    /// never gated.
    /// </summary>
    internal static readonly TimeSpan AutomaticRoundFreshness =
        TimeSpan.FromMinutes(5);

    public async Task<bool> IsAutomaticRoundDueAsync(
        CancellationToken cancellationToken = default)
    {
        if (await _store.PendingCountAsync(cancellationToken)
                .ConfigureAwait(false) > 0)
        {
            return true;
        }

        var raw = await _store.GetMetaAsync(
            SyncMetaKeys.LastSyncAtUtc, cancellationToken)
            .ConfigureAwait(false);
        return !DateTimeOffset.TryParse(raw,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out var lastSync)
            || _timeProvider.GetUtcNow() - lastSync >= AutomaticRoundFreshness;
    }

    private void ScheduleColdStartRoundOnce()
    {
        if (Interlocked.CompareExchange(ref _coldStartRoundScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = RunAppOpenRoundDelayedAsync();
    }

    private async Task RunAppOpenRoundDelayedAsync()
    {
        try
        {
            if (_appOpenDelay > TimeSpan.Zero)
            {
                await Task.Delay(_appOpenDelay).ConfigureAwait(false);
            }

            if (_disposed || !IsEnabled || !_session.IsUnlocked || IsSyncing
                || _lastRoundStartedAt is not null)
            {
                Interlocked.Exchange(ref _coldStartCheckPending, 0);
                return;
            }

            if (Interlocked.Exchange(ref _coldStartCheckPending, 0) == 0)
            {
                return;
            }

            await SyncNowAsync(SyncTrigger.AppOpen).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncCoordinator.AppOpenDelayed", ex);
        }
    }

    public async Task FlushPendingOnDesktopCloseAsync()
    {
        if (!IsEnabled || !_session.IsUnlocked || IsSyncing
            || await _store.PendingCountAsync().ConfigureAwait(false) == 0)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await NotifyAppCloseAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            // The next sync resumes from the last checkpoint.
        }
    }

    /// <summary>App-close / backgrounding trigger (best effort, unlocked only).</summary>
    public async Task NotifyAppCloseAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEnabled || !_session.IsUnlocked)
        {
            return;
        }

        await SyncNowAsync(SyncTrigger.AppClose, cancellationToken).ConfigureAwait(false);
    }

    public Task<SyncResult?> SyncNowAsync(
        SyncTrigger trigger, CancellationToken cancellationToken = default) =>
        SyncCoreAsync(trigger, cancellationToken);

    internal async Task<SyncResult?> SyncCoreAsync(
        SyncTrigger trigger, CancellationToken cancellationToken)
    {
        if (trigger is SyncTrigger.Manual or SyncTrigger.AppOpen or SyncTrigger.EditorExit)
        {
            // This round pulls the latest itself; a deferred
            // unlock-resume round would only repeat it as an idle
            // check when the gate releases.
            Interlocked.Exchange(ref _unlockSyncPending, 0);
        }

        Interlocked.Increment(ref _activePackageRounds);
        try
        {
            return _packagePaused || _disposed
                ? null
                : await RunRoundAsync(trigger, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activePackageRounds);
        }
    }

    private async Task<SyncResult?> RunRoundAsync(
        SyncTrigger trigger, CancellationToken cancellationToken)
    {
        if (IsEditingSession && trigger is SyncTrigger.DebouncedEdit
                or SyncTrigger.UnlockResume or SyncTrigger.Foreground)
        {
            // Silent while editing; NotifyEditorExitedAsync runs
            // the round when the session ends.
            return new SyncResult(SyncOutcome.Deferred,
                PendingCount: await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false),
                Detail: "editing-session");
        }

        return await RunV4RoundAsync(trigger, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Configure step: assess endpoint, probe capabilities,
    /// persist credentials in custody + probe bits, then assess
    /// the join case. Nothing is enabled yet — disclosure and
    /// the join decision come after (visual spec 03/04 order:
    /// configure → disclosure → four-way).
    /// </summary>
    public async Task<SyncConfigureResult> ConfigureAsync(
        WebDavCredentials credentials,
        bool allowInsecureHttp,
        CancellationToken cancellationToken = default,
        bool deferAssessment = false)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        WebDavEndpointAssessment assessment;
        try
        {
            assessment = WebDavEndpointPolicy.Assess(
                credentials.ServerUrl, credentials.Username, allowInsecureHttp);
        }
        catch (WebDavSyncException ex)
        {
            return new SyncConfigureResult(false, null, ex.Kind, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new SyncConfigureResult(
                false, null, WebDavErrorKind.ClientError, ex.Message);
        }

        var client = _clientFactory(credentials, allowInsecureHttp);
        _ = assessment; // endpoint policy already enforced above
        return await ConfigureCoreAsync(
            credentials, allowInsecureHttp, client,
            deferAssessment, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetEnabledAsync(
        bool enabled, CancellationToken cancellationToken = default)
    {
        IsEnabled = enabled;
        await _store.SetMetaAsync(SyncMetaKeys.Enabled,
            enabled ? "1" : null, cancellationToken).ConfigureAwait(false);
        Notify();
    }

    /// <summary>Forget the server: clear custody, disable, drop the binding (local data kept).</summary>
    public async Task ForgetServerAsync(CancellationToken cancellationToken = default)
    {
        await SetEnabledAsync(false, cancellationToken).ConfigureAwait(false);
        await _custody.ClearAsync(cancellationToken).ConfigureAwait(false);
        foreach (var key in new[]
                 {
                     SyncMetaKeys.LibraryId, SyncMetaKeys.Mode,
                     SyncMetaKeys.KeyFingerprint, SyncMetaKeys.ManifestWatermark,
                     SyncMetaKeys.ServerBindingFingerprint,
                     SyncMetaKeys.ProbeIfMatchEnforced,
                     SyncMetaKeys.ProbeIfNoneMatchEnforced,
                     SyncMetaKeys.ProbeStrongETags, SyncMetaKeys.ProbePropFindWorks,
                     SyncMetaKeys.InsecureHttpAcknowledged,
                 })
        {
            await _store.SetMetaAsync(key, null, cancellationToken).ConfigureAwait(false);
        }

        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _v4?.AdvanceBindingGeneration();
            _v4 = null;
            DisposeClient(_client);
            _client = null;
            _credentials = null;
        }
        finally
        {
            _clientLock.Release();
        }

        Notify();
    }

    public async Task<SyncStatus?> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is not null)
        {
            return await v4.GetStatusAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        // Not configured: the pending count still shows
        // (M14 locked display uses the same number).
        return new SyncStatus(
            PendingCount: await _store.PendingCountAsync(cancellationToken)
                .ConfigureAwait(false),
            LastSyncAt: null, BackoffUntil: null,
            WaitingForBudget: _gate.IsWaitingForBudget,
            RequestsInWindow: _gate.RequestsInWindow,
            RequestBudget: _gate.Budget,
            BudgetRecoveryAt: _gate.NextBudgetRecoveryAt,
            UploadedBytesThisMonth: 0,
            MissingAttachments: [],
            Capabilities: new SyncCapabilityInfo(null, null, null, null),
            PasswordChangedElsewhere: false, KeyMaterialConflict: false,
            DeviceId: null, LibraryId: null, Mode: null);
    }

    // ---- V4 delegations for the wizard UI ----

    public async Task<SyncJoinAssessment?> AssessJoinAsync(
        CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        return v4 is null
            ? null
            : await v4.AssessJoinAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> InitializeLibraryAsync(
        CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is null)
        {
            return null;
        }

        var result = await v4.InitializeLibraryAsync(
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SyncResult?> JoinEmptyBookAsync(string libraryPassword, CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is null)
        {
            return null;
        }

        var result = await v4.JoinEmptyBookAsync(
            libraryPassword,
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SyncResult?> MergeSameKeyAsync(
        CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is null)
        {
            return null;
        }

        var result = await v4.MergeSameKeyAsync(
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SyncResult?> ClearLocalAndJoinAsync(string libraryPassword, CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is null)
        {
            return null;
        }

        var result = await v4.ClearLocalAndJoinAsync(
            libraryPassword,
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SyncResult?> AlignPasswordAsync(
        string newPassword, CancellationToken cancellationToken = default)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is null)
        {
            return null;
        }

        var result = await v4.AlignPasswordAsync(
            newPassword, cancellationToken).ConfigureAwait(false);
        LastResult = result;
        Notify();
        return result;
    }

    public Task<IReadOnlyList<SyncObjectSummary>> DescribeObjectsAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> objects,
        CancellationToken cancellationToken = default) =>
        _store.DescribeObjectsAsync(objects, cancellationToken);

    /// <summary>Request-gate usage for budget display.</summary>
    public int BudgetUsed => _gate.RequestsInWindow;

    public int Budget => _gate.Budget;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _v4?.AdvanceBindingGeneration();
        _session.StateChanged -= OnSessionStateChanged;
        _debounceTimer?.Dispose();
        _retryTimer?.Dispose();
        DisposeClient(_client);
    }

    private IWebDavClient? _client;

    // ---- V4 engine wiring ----

    private V4DiarySyncService BuildV4(IWebDavClient client)
    {
        _v4?.AdvanceBindingGeneration();
        var v4 = new V4DiarySyncService(
            client, _store, _v4Store, _session, _gate,
            _noBackupDirectory, _timeProvider);
        v4.ProgressChanged += (_, progress) =>
        {
            LastV4Progress = progress;
            Notify();
        };
        return v4;
    }

    private async Task<V4DiarySyncService?> EnsureV4Async(
        CancellationToken cancellationToken)
    {
        if (_v4 is not null)
        {
            return _v4;
        }

        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_v4 is not null)
            {
                return _v4;
            }

            var retrieved = await _custody.TryRetrieveAsync(cancellationToken)
                .ConfigureAwait(false);
            if (retrieved.Credentials is not { } credentials)
            {
                return null;
            }

            try
            {
                _client = _clientFactory(credentials, _allowInsecureHttp);
            }
            catch (Exception ex) when (ex is WebDavSyncException or ArgumentException)
            {
                CrashLog.Step("sync: stored endpoint refused by policy");
                return null;
            }

            _credentials = credentials;
            _v4 = BuildV4(_client);
            return _v4;
        }
        finally
        {
            _clientLock.Release();
        }
    }

    /// <summary>
    /// Configure: V4 needs no conditional-write tier, so there
    /// is no scratch probe writing probe files; instead a read-only
    /// connectivity + auth check — marker GET, and a root
    /// PROPFIND when no library exists yet. Nothing is written
    /// before disclosure and the join decision.
    /// </summary>
    private async Task<SyncConfigureResult> ConfigureCoreAsync(
        WebDavCredentials credentials,
        bool allowInsecureHttp,
        IWebDavClient client,
        bool deferAssessment,
        CancellationToken cancellationToken)
    {
        try
        {
            try
            {
                _ = await client.GetAsync(
                    SyncLayout.LibraryMarkerPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                try
                {
                    _ = await client.ListAsync(SyncLayout.Root, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WebDavSyncException listEx)
                    when (listEx.Kind == WebDavErrorKind.NotFound)
                {
                    // Fresh empty directory: the sync root does
                    // not exist yet, which is the expected
                    // first-device state.
                }
            }
        }
        catch (WebDavSyncException ex)
        {
            DisposeClient(client);
            return new SyncConfigureResult(false, null, ex.Kind, null);
        }

        var stored = await _custody.StoreAsync(credentials, cancellationToken)
            .ConfigureAwait(false);
        if (stored != WebDavCredentialStoreResult.Stored)
        {
            DisposeClient(client);
            return new SyncConfigureResult(
                false, null, null, "custody:" + stored);
        }

        await _store.SetMetaAsync(SyncMetaKeys.InsecureHttpAcknowledged,
            allowInsecureHttp ? "1" : null, cancellationToken).ConfigureAwait(false);
        _allowInsecureHttp = allowInsecureHttp;

        await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _v4?.AdvanceBindingGeneration();
            DisposeClient(_client);
            _credentials = credentials;
            _client = client;
            _v4 = BuildV4(client);
        }
        finally
        {
            _clientLock.Release();
        }

        var join = deferAssessment
            ? null
            : await _v4!.AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        _initialized = true;
        StartDebounceTimer();
        Notify();
        return new SyncConfigureResult(true, join, null, null);
    }

    /// <summary>
    /// One diary round on the V4 engine. Single-flight: an
    /// automatic trigger arriving mid-round defers instead of
    /// queueing a second full round behind the first (the
    /// legacy engine serialized internally; V4 rounds are
    /// longer and queueing burns the request budget). A manual
    /// trigger waits for the in-flight round, then runs.
    /// </summary>
    private async Task<SyncResult?> RunV4RoundAsync(
        SyncTrigger trigger, CancellationToken cancellationToken)
    {
        var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
        if (v4 is null)
        {
            return null;
        }

        // Debounce/backoff policy (5 s edit quiet, 30 s minimum
        // push interval for automatic triggers, rate-limit
        // backoff): the legacy engine enforced this internally;
        // the V4 engine does not, so the coordinator applies it
        // here. Manual/app-open/foreground/editor-exit rounds
        // are exempt from the push interval by policy.
        var now = _timeProvider.GetUtcNow();
        var backoffUntil = ParseMetaTime(await _store.GetMetaAsync(
            SyncMetaKeys.BackoffUntilUtc, cancellationToken)
            .ConfigureAwait(false));
        var (allowed, nextEligible) = SyncDebouncePolicy.Evaluate(
            trigger, now,
            ParseMetaTime(await _store.GetMetaAsync(
                SyncMetaKeys.LastEditAtUtc, cancellationToken)
                .ConfigureAwait(false)),
            ParseMetaTime(await _store.GetMetaAsync(
                "lastPushAtUtc", cancellationToken).ConfigureAwait(false)),
            backoffUntil);
        if (!allowed)
        {
            var deferred = new SyncResult(
                backoffUntil is { } b && now < b
                    ? SyncOutcome.Backoff
                    : SyncOutcome.Deferred,
                PendingCount: await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false),
                NextEligibleAt: nextEligible);
            LastResult = deferred;
            ScheduleRetryIfDeferred(deferred);
            Notify();
            return deferred;
        }

        if (!await _v4RoundLock.WaitAsync(0, cancellationToken)
                .ConfigureAwait(false))
        {
            if (trigger != SyncTrigger.Manual)
            {
                return new SyncResult(
                    SyncOutcome.Deferred,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    Detail: "同步正在进行中。");
            }

            await _v4RoundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            IsSyncing = true;
            _lastRoundStartedAt = _timeProvider.GetUtcNow();
            if (trigger is SyncTrigger.AppOpen or SyncTrigger.UnlockResume
                or SyncTrigger.Manual or SyncTrigger.Foreground)
            {
                Interlocked.Exchange(ref _coldStartCheckPending, 0);
            }

            Notify();
            var result = await v4.SyncMultiRoundAsync(trigger, cancellationToken)
                .ConfigureAwait(false);
            LastResult = result;
            LastRoundMetrics = result.Metrics;
            CrashLog.Step(
                $"sync-round: line=diary-v4 trigger={trigger} outcome={result.Outcome} "
                + $"gateUsed={_gate.RequestsInWindow}/{_gate.Budget} "
                + $"pushed={result.Pushed} pulled={result.Pulled} "
                + $"pending={result.PendingCount}");
            if (result.Pushed > 0
                && result.Outcome is SyncOutcome.Completed
                    or SyncOutcome.NoChange)
            {
                await _store.SetMetaAsync(
                    "lastPushAtUtc",
                    _timeProvider.GetUtcNow().ToString(
                        "O", System.Globalization.CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
            }

            ScheduleRetryIfDeferred(result);
            await LogPendingIfStuckAsync(trigger, result, cancellationToken)
                .ConfigureAwait(false);
            if (result.Outcome == SyncOutcome.Completed || result.Pulled > 0)
            {
                RaiseLocalDataChanged();
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash("SyncCoordinator.RunV4RoundAsync", ex);
            LastResult = new SyncResult(SyncOutcome.Failed, Detail: ex.Message);
            return LastResult;
        }
        finally
        {
            IsSyncing = false;
            _v4RoundLock.Release();
            Notify();
        }
    }

    private async Task<string?> BindingFingerprintAsync(CancellationToken cancellationToken)
    {
        if (_credentials is null)
        {
            return null;
        }

        try
        {
            return WebDavEndpointPolicy.Assess(
                _credentials.ServerUrl, _credentials.Username, _allowInsecureHttp)
                .ServerBindingFingerprint;
        }
        catch (Exception ex) when (ex is WebDavSyncException or ArgumentException)
        {
            return await _store.GetMetaAsync(
                SyncMetaKeys.ServerBindingFingerprint, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<SyncResult> AfterJoinAsync(
        SyncResult result, CancellationToken cancellationToken)
    {
        LastResult = result;
        if (result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
        {
            Interlocked.Exchange(ref _coldStartCheckPending, 0);
            _lastRoundStartedAt = _timeProvider.GetUtcNow();
            await SetEnabledAsync(true, cancellationToken).ConfigureAwait(false);
        }

        Notify();
        if (result.Outcome == SyncOutcome.Completed || result.Pulled > 0)
        {
            RaiseLocalDataChanged();
        }

        return result;
    }

    /// <summary>
    /// Local diary data just changed under the shells (sync round /
    /// join / expired resolution). Pulled encrypted rows land
    /// without FTS index rows, so the rebuild must (re)run here —
    /// the join path adopts the server key without going through
    /// the book-login unlock signal, and a mid-session pull
    /// postdates any completed rebuild, so unlock-only triggers
    /// left the "index rebuilding" notice up for the whole session
    /// (2026-12-19 Mac join report; same symptom as PR #61, a
    /// different missed trigger). Single-instance idempotent; a
    /// no-op scan when the index is already whole.
    /// </summary>
    private void RaiseLocalDataChanged()
    {
        LocalDataChanged?.Invoke(this, EventArgs.Empty);
        if (_rebuildJob is not null && _session.IsUnlocked)
        {
            _ = RunRebuildWithRetryAsync();
        }
    }

    private async Task RunRebuildWithRetryAsync()
    {
        try
        {
            while (_rebuildJob is not null && _session.IsUnlocked)
            {
                var (started, _) = await _rebuildJob.RunAsync()
                    .ConfigureAwait(false);
                if (started)
                {
                    return;
                }

                // A rebuild was already running when these rows
                // landed; it may have passed its final scan, so
                // wait for it and run once more.
                await _rebuildJob.WaitForCurrentRunAsync()
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncCoordinator.RunRebuildWithRetryAsync", ex);
        }
    }

    /// <summary>
    /// Releases the unlock-reveal gate: the shell calls this once the
    /// first screen after an unlock is on display. If an unlock round
    /// was deferred, exactly one UnlockResume round runs now. Safe to
    /// call repeatedly and when nothing is pending.
    /// </summary>
    public void ReleaseUnlockSyncGate()
    {
        Interlocked.Exchange(ref _unlockGateArmed, 0);
        Interlocked.Increment(ref _unlockGateGeneration);
        if (Interlocked.Exchange(ref _unlockSyncPending, 0) == 1
            && _session.IsUnlocked && IsEnabled && _initialized && !IsSyncing)
        {
            _ = SyncNowAsync(SyncTrigger.UnlockResume);
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        Notify();
        if (!_session.IsUnlocked)
        {
            // Re-arm for the next unlock: its resume round waits for
            // the first-screen reveal again.
            Interlocked.Exchange(ref _unlockGateArmed, 1);
            Interlocked.Exchange(ref _unlockSyncPending, 0);
            Interlocked.Increment(ref _unlockGateGeneration);
            return;
        }

        if (IsEnabled && _initialized)
        {
            // Claim any deferred cold-start check so startup while
            // locked performs exactly one remote check on unlock.
            var coldStartClaimed = Interlocked.Exchange(ref _coldStartCheckPending, 0) == 1;
            if (coldStartClaimed && _lastRoundStartedAt is not null)
            {
                // A round already ran this session; the cold-start
                // check is satisfied without another unlock round.
                return;
            }

            // M14: manual lock paused sync; unlock补一轮 — deferred
            // until the shell reveals the first screen (gate above).
            if (Volatile.Read(ref _unlockGateArmed) == 1)
            {
                Interlocked.Exchange(ref _unlockSyncPending, 1);
                var generation = Volatile.Read(ref _unlockGateGeneration);
                _ = ReleaseUnlockGateAfterTimeoutAsync(generation);
                return;
            }

            if (!IsSyncing)
            {
                _ = SyncNowAsync(SyncTrigger.UnlockResume);
            }
        }
    }

    private async Task ReleaseUnlockGateAfterTimeoutAsync(int generation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (!_disposed
                && Volatile.Read(ref _unlockGateGeneration) == generation
                && Volatile.Read(ref _unlockSyncPending) == 1)
            {
                ReleaseUnlockSyncGate();
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncCoordinator.ReleaseUnlockGateAfterTimeout", ex);
        }
    }

    private void StartDebounceTimer()
    {
        // 5 s tick: the engine's quiet period is 5 s, so a
        // coarser tick would dominate the edit-to-sync latency
        // (the tick itself is a local pending-count read only).
        _debounceTimer ??= new Timer(
            _ => _ = DebounceTickAsync(), null,
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private async Task DebounceTickAsync()
    {
        try
        {
            if (_disposed || !IsEnabled || !_session.IsUnlocked || IsSyncing
                || IsEditingSession)
            {
                return;
            }

            // Local check only — no server polling. The engine
            // applies the 5 s quiet / 30 s interval policy and
            // defers when it is too early (the deferred result
            // schedules its own retry at the eligible time).
            var pending = await _store.PendingCountAsync().ConfigureAwait(false);
            if (pending > 0)
            {
                // A round that completed yet left the same
                // pending count means those dirty rows are not
                // being acked by a normal round; re-running
                // every 5 s tick only burns the 坚果云 request
                // budget. Retry at most once a minute while
                // the count is unchanged — manual, foreground
                // and app-open rounds are unaffected, and a
                // changed count (new edit) runs immediately.
                if (pending == _stuckPendingCount
                    && _stuckRoundAt is { } stuckAt
                    && _timeProvider.GetUtcNow() - stuckAt
                        < TimeSpan.FromMinutes(1))
                {
                    return;
                }

                await SyncNowAsync(SyncTrigger.DebouncedEdit).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncCoordinator.DebounceTickAsync", ex);
        }
    }

    /// <summary>
    /// One diagnostic line whenever a round ends with items
    /// still pending: trigger, outcome, gate countdown and
    /// the pending composition (type/change-kind counts
    /// only). A completed round that leaves pending items is
    /// also remembered so the debounce tick stops re-running
    /// it every 5 seconds (see DebounceTickAsync).
    /// </summary>
    private async Task LogPendingIfStuckAsync(
        SyncTrigger trigger, SyncResult result,
        CancellationToken cancellationToken)
    {
        if (result.PendingCount <= 0)
        {
            _stuckPendingCount = 0;
            _stuckRoundAt = null;
            return;
        }

        if (result.Outcome is SyncOutcome.Completed
            or SyncOutcome.NoChange)
        {
            _stuckPendingCount = result.PendingCount;
            _stuckRoundAt = _timeProvider.GetUtcNow();
        }

        try
        {
            var breakdown = await _store.PendingBreakdownAsync(cancellationToken)
                .ConfigureAwait(false);
            var composition = string.Join(",",
                breakdown.Select(pair => $"{pair.Key}={pair.Value}"));
            var gateSeconds = result.NextEligibleAt is { } eligible
                ? Math.Max(0, (int)(eligible - _timeProvider.GetUtcNow()).TotalSeconds)
                : -1;
            CrashLog.Step(
                $"sync-pending: trigger={trigger} outcome={result.Outcome} "
                + $"pending={result.PendingCount} pushed={result.Pushed} "
                + $"pulled={result.Pulled} gateSeconds={gateSeconds} "
                + $"composition=[{composition}]");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.Step(
                $"sync-pending: trigger={trigger} outcome={result.Outcome} "
                + $"pending={result.PendingCount} breakdown-failed={ex.GetType().Name}");
        }
    }

    /// <summary>
    /// A deferred/backoff round must not be silently dropped:
    /// the debounce timer only fires on local pending changes,
    /// so an app-open pull deferred by the push interval (or a
    /// rate-limit backoff) previously never retried and the
    /// other device's edit stayed invisible. Schedule one
    /// retry at the eligible time; a still-deferred retry
    /// reschedules itself the same way. Locked/disabled at
    /// fire time drops it — unlock-resume covers that path.
    /// </summary>
    private static DateTimeOffset? ParseMetaTime(string? raw) =>
        DateTimeOffset.TryParse(
            raw, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private void ScheduleRetryIfDeferred(SyncResult result)
    {
        if (result.Outcome is not (SyncOutcome.Deferred
                or SyncOutcome.Backoff or SyncOutcome.RateLimited))
        {
            return;
        }

        var eligible = result.NextEligibleAt
            ?? _timeProvider.GetUtcNow() + SyncDebouncePolicy.MinimumPushInterval;
        var delay = eligible - _timeProvider.GetUtcNow()
            + TimeSpan.FromSeconds(1);
        if (delay < TimeSpan.FromSeconds(1))
        {
            delay = TimeSpan.FromSeconds(1);
        }

        if (delay > TimeSpan.FromMinutes(35))
        {
            delay = TimeSpan.FromMinutes(35);
        }

        _retryTimer?.Dispose();
        _retryTimer = new Timer(
            _ =>
            {
                if (!_disposed && IsEnabled && _session.IsUnlocked
                    && !IsSyncing && !IsEditingSession)
                {
                    _ = SyncNowAsync(SyncTrigger.Foreground);
                }
            },
            null, delay, Timeout.InfiniteTimeSpan);
    }

    private void Notify() => StateChanged?.Invoke(this, EventArgs.Empty);

    private static void DisposeClient(IWebDavClient? client)
    {
        (client as IDisposable)?.Dispose();
    }
}
