using Shiguang.App.Diagnostics;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Sync;

namespace Shiguang.App.Services;

/// <summary>Outcome of the configure step (probe + custody + join assessment).</summary>
public sealed record SyncConfigureResult(
    bool Success,
    WebDavProbeResult? Probe,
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
    private readonly SemaphoreSlim _engineLock = new(1, 1);
    private readonly ISyncV4LocalStore? _v4Store;
    private readonly SemaphoreSlim _v4RoundLock = new(1, 1);
    private SyncEngine? _engine;
    private V4DiarySyncService? _v4;
    private WebDavCredentials? _credentials;
    private bool _allowInsecureHttp;
    private Timer? _debounceTimer;
    private Timer? _retryTimer;
    private DateTimeOffset? _lastRoundStartedAt;
    private long _backgroundedAtUtcTicks;
    private int _coldStartCheckPending;
    private int _coldStartRoundScheduled;
    private int _stuckPendingCount;
    private DateTimeOffset? _stuckRoundAt;
    private bool _initialized;
    private bool _disposed;
    private volatile bool _packagePaused;
    private int _activePackageRounds;

    internal async Task PauseForPackageSwitchAsync(CancellationToken cancellationToken)
    {
        _packagePaused = true;
        Task? housekeeping;
        lock (_housekeepingLock)
        {
            housekeeping = _housekeepingTask;
        }
        if (housekeeping is not null)
        {
            try
            {
                await housekeeping.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (housekeeping.IsCanceled && !cancellationToken.IsCancellationRequested)
            {
                // An already-cancelled housekeeping run has released its resources.
            }
        }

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
        DiarySearchIndexRebuildJob? rebuildJob = null,
        TimeProvider? timeProvider = null,
        TimeSpan? appOpenDelay = null,
        ISyncV4LocalStore? v4Store = null,
        bool useV4Candidate = false)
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
        _v4Store = v4Store;
        UsesV4Candidate = useV4Candidate && v4Store is not null;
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

    /// <summary>
    /// Candidate builds route the diary line through the V4
    /// content engine exclusively; normal builds keep the
    /// legacy engine. Accounting/vault are unaffected either way.
    /// </summary>
    public bool UsesV4Candidate { get; }

    /// <summary>Latest V4 progress snapshot (candidate builds).</summary>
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
            await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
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
        SyncCoreAsync(trigger, cancellationToken, null);

    internal async Task<SyncResult?> SyncCoreAsync(
        SyncTrigger trigger, CancellationToken cancellationToken, Action<Task>? trackClock)
    {
        Interlocked.Increment(ref _activePackageRounds);
        try
        {
            return _packagePaused || _disposed
                ? null
                : await RunRoundAsync(trigger, cancellationToken, trackClock).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _activePackageRounds);
        }
    }

    private async Task<SyncResult?> RunRoundAsync(
        SyncTrigger trigger, CancellationToken cancellationToken, Action<Task>? trackClock)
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

        if (UsesV4Candidate)
        {
            return await RunV4RoundAsync(trigger, cancellationToken)
                .ConfigureAwait(false);
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        IsSyncing = true;
        _lastRoundStartedAt = _timeProvider.GetUtcNow();
        if (trigger is SyncTrigger.AppOpen or SyncTrigger.UnlockResume
            or SyncTrigger.Manual or SyncTrigger.Foreground)
        {
            Interlocked.Exchange(ref _coldStartCheckPending, 0);
        }
        Notify();
        try
        {
            var result = await engine.SyncAsync(trigger, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            LastResult = result;
            LastRoundMetrics = result.Metrics;
            // One counts-only line per round using the exact
            // per-round counter (isolated from historical window
            // restore, rolling-window expiry, and concurrent
            // accounting/vault rounds).
            if (result.Metrics is { } metrics)
            {
                CrashLog.Step(metrics.ToLogLine(
                    result.Outcome.ToString(),
                    _gate.RequestsInWindow,
                    _gate.Budget));
            }
            else
            {
                CrashLog.Step(
                    $"sync-round: line=diary trigger={trigger} outcome={result.Outcome} "
                    + $"requests=0 gateUsed={_gate.RequestsInWindow}/{_gate.Budget} "
                    + $"pushed={result.Pushed} pulled={result.Pulled} "
                    + $"gcDeleted={result.GcDeleted} pending={result.PendingCount}");
            }
            ScheduleRetryIfDeferred(result);
            await LogPendingIfStuckAsync(trigger, result, cancellationToken)
                .ConfigureAwait(false);
            // Skip background housekeeping and clock-skew HEAD
            // on AppClose (shutting down) and on idle NoChange
            // EditorExit rounds.
            var runMaintenance = trigger != SyncTrigger.AppClose
                && !(trigger == SyncTrigger.EditorExit && result.Outcome == SyncOutcome.NoChange);
            if (runMaintenance && result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
            {
                // Background housekeeping: observe shard
                // activity and, at most once a day, retire one
                // provably inactive old shard. Fire-and-forget;
                // the unified coordinator joins the same task
                // when it needs the verdict for mirror cleanup.
                _ = RunAutoHousekeepingAsync();
                if (trigger is SyncTrigger.AppOpen or SyncTrigger.Manual or SyncTrigger.Foreground)
                {
                    if (trackClock is null)
                    {
                        _ = engine.MeasureClockSkewAsync(CancellationToken.None);
                    }
                    else
                    {
                        trackClock(engine.MeasureClockSkewAsync(cancellationToken));
                    }
                }
            }

            if (result.Outcome == SyncOutcome.Completed)
            {
                RaiseLocalDataChanged();
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash("SyncCoordinator.SyncNowAsync", ex);
            LastResult = new SyncResult(SyncOutcome.Failed, Detail: ex.Message);
            return LastResult;
        }
        finally
        {
            IsSyncing = false;
            Notify();
        }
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
            return new SyncConfigureResult(false, null, null, ex.Kind, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new SyncConfigureResult(
                false, null, null, WebDavErrorKind.ClientError, ex.Message);
        }

        var client = _clientFactory(credentials, allowInsecureHttp);
        if (UsesV4Candidate)
        {
            return await ConfigureV4Async(
                credentials, allowInsecureHttp, assessment, client,
                deferAssessment, cancellationToken).ConfigureAwait(false);
        }

        WebDavErrorKind? probeError = null;
        // Joining an existing library: one marker GET replaces
        // the full scratch probe (the tier is already recorded
        // in library.json) — first-join request budget matters
        // on 坚果云 (2026-12-21 perf pass). A fresh server
        // (no marker) still runs the full probe.
        WebDavProbeResult? probe;
        try
        {
            probe = await WebDavCapabilityProbe.TryExistingLibraryAsync(
                client, assessment.ServerBindingFingerprint,
                diagnosticSink: CrashLog.Step,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (WebDavSyncException ex)
        {
            DisposeClient(client);
            return new SyncConfigureResult(false, null, null, ex.Kind, null);
        }

        probe ??= await WebDavCapabilityProbe.RunAsync(
            client, assessment.ServerBindingFingerprint,
            errorSink: failure => probeError = failure.Kind,
            // Per-step probe trail (stage/outcome/status only,
            // never credentials or the server URL).
            diagnosticSink: CrashLog.Step,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (probeError is WebDavErrorKind.Unauthorized
            or WebDavErrorKind.CertificateError)
        {
            DisposeClient(client);
            return new SyncConfigureResult(false, probe, null, probeError, null);
        }

        if (probe.SetupFailure is { } setupFailure)
        {
            // Configuration/path failure before any capability
            // measurement (e.g. read-only server root): report
            // the real stage + status, never a tier verdict.
            DisposeClient(client);
            return new SyncConfigureResult(
                false, probe, null, setupFailure.Kind,
                $"probe-setup:{setupFailure.Stage}:"
                + (setupFailure.StatusCode?.ToString() ?? "none"));
        }

        if (probe.RequiresUserDecision)
        {
            DisposeClient(client);
            return new SyncConfigureResult(
                false, probe, null, probeError, "neither-tier");
        }

        var stored = await _custody.StoreAsync(credentials, cancellationToken)
            .ConfigureAwait(false);
        if (stored != WebDavCredentialStoreResult.Stored)
        {
            DisposeClient(client);
            return new SyncConfigureResult(
                false, probe, null, null, "custody:" + stored);
        }

        await _store.SetMetaAsync(SyncMetaKeys.InsecureHttpAcknowledged,
            allowInsecureHttp ? "1" : null, cancellationToken).ConfigureAwait(false);
        _allowInsecureHttp = allowInsecureHttp;

        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DisposeClient(_engineClient);
            _credentials = credentials;
            _engineClient = client;
            _engine = BuildEngine(client);
        }
        finally
        {
            _engineLock.Release();
        }

        await _engine!.SaveProbeResultAsync(probe, cancellationToken)
            .ConfigureAwait(false);
        // The wizard always re-assesses after disclosure. Avoid downloading a
        // view here that would be stale by the time the user confirms.
        var join = deferAssessment ? null : await _engine.AssessJoinAsync(cancellationToken)
            .ConfigureAwait(false);
        // Configuration counts as initialization for trigger
        // purposes: unlock-resume and the debounce timer must
        // work in the same session that just joined.
        _initialized = true;
        StartDebounceTimer();
        Notify();
        return new SyncConfigureResult(true, probe, join, null, null);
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

        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _v4?.AdvanceBindingGeneration();
            _v4 = null;
            DisposeClient(_engineClient);
            _engineClient = null;
            _engine = null;
            _credentials = null;
        }
        finally
        {
            _engineLock.Release();
        }

        Notify();
    }

    internal Task MeasureJoinClockSkewAsync(CancellationToken token) =>
        UsesV4Candidate
            ? Task.CompletedTask
            : _engine is { } engine
                ? engine.MeasureClockSkewAsync(token)
                : Task.CompletedTask;

    public async Task<SyncStatus?> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            if (v4 is not null)
            {
                return await v4.GetStatusAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            var engine = await EnsureEngineAsync(cancellationToken)
                .ConfigureAwait(false);
            if (engine is not null)
            {
                return await engine.GetStatusAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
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

    // ---- engine delegations for the wizard UI ----

    public async Task<SyncJoinAssessment?> AssessJoinAsync(
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            return v4 is null
                ? null
                : await v4.AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        return engine is null
            ? null
            : await engine.AssessJoinAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> InitializeLibraryAsync(
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            if (v4 is null)
            {
                return null;
            }

            var v4Result = await v4.InitializeLibraryAsync(
                await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return await AfterJoinAsync(v4Result, cancellationToken)
                .ConfigureAwait(false);
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        var mode = await DeterminedModeAsync(cancellationToken).ConfigureAwait(false);
        var result = await engine.InitializeLibraryAsync(
            mode, await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> JoinEmptyBookAsync(
        string libraryPassword, CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            if (v4 is null)
            {
                return null;
            }

            var v4Result = await v4.JoinEmptyBookAsync(
                libraryPassword,
                await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return await AfterJoinAsync(v4Result, cancellationToken)
                .ConfigureAwait(false);
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        var result = await engine.JoinEmptyBookAsync(
            libraryPassword,
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> MergeSameKeyAsync(
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            if (v4 is null)
            {
                return null;
            }

            var v4Result = await v4.MergeSameKeyAsync(
                await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return await AfterJoinAsync(v4Result, cancellationToken)
                .ConfigureAwait(false);
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        var result = await engine.MergeSameKeyAsync(
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> ClearLocalAndJoinAsync(
        string libraryPassword, CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            if (v4 is null)
            {
                return null;
            }

            var v4Result = await v4.ClearLocalAndJoinAsync(
                libraryPassword,
                await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
            return await AfterJoinAsync(v4Result, cancellationToken)
                .ConfigureAwait(false);
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        var result = await engine.ClearLocalAndJoinAsync(
            libraryPassword,
            await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> WipeServerAndInitializeAsync(
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            // The candidate never deletes server data. The UI
            // hides this choice; this refusal is the backstop.
            return new SyncResult(
                SyncOutcome.LibraryInconsistent,
                Detail: "候选版不提供清空服务端。请换一个全新的空目录初始化，或用该库口令加入。");
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        var mode = await DeterminedModeAsync(cancellationToken).ConfigureAwait(false);
        var result = await engine.WipeServerAndInitializeAsync(
            mode, await BindingFingerprintAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return await AfterJoinAsync(result, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SyncResult?> AlignPasswordAsync(
        string newPassword, CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            var v4 = await EnsureV4Async(cancellationToken).ConfigureAwait(false);
            if (v4 is null)
            {
                return null;
            }

            var v4Result = await v4.AlignPasswordAsync(
                newPassword, cancellationToken).ConfigureAwait(false);
            LastResult = v4Result;
            Notify();
            return v4Result;
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return null;
        }

        var result = await engine.AlignPasswordAsync(newPassword, cancellationToken)
            .ConfigureAwait(false);
        LastResult = result;
        Notify();
        return result;
    }

    public async Task ResolveExpiredAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keep,
        IReadOnlyList<(string ObjectType, string ObjectId)> discard,
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            // V4 has no expired-device adjudication; a plain
            // round is the whole resolution.
            Notify();
            RaiseLocalDataChanged();
            await SyncNowAsync(SyncTrigger.Manual, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null)
        {
            return;
        }

        await engine.ResolveExpiredAsync(keep, discard, cancellationToken)
            .ConfigureAwait(false);
        Notify();
        RaiseLocalDataChanged();
        await SyncNowAsync(SyncTrigger.Manual, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SyncObjectSummary>> DescribeObjectsAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> objects,
        CancellationToken cancellationToken = default) =>
        _store.DescribeObjectsAsync(objects, cancellationToken);

    /// <summary>
    /// Client + diary device id for sync-center device
    /// inventory (housekeeping across lines lives in the
    /// unified coordinator, not the diary sync paths).
    /// </summary>
    public async Task<(IWebDavClient Client, string DeviceId)?>
        InventoryAccessAsync(CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            // The device inventory reads the legacy layout and
            // its cleanup deletes by legacy mirror rules; neither
            // may run against a V4 library. Accounting/vault
            // housekeeping that depends on it simply skips.
            return null;
        }

        var engine = await EnsureEngineAsync(cancellationToken).ConfigureAwait(false);
        if (engine is null || _engineClient is null)
        {
            return null;
        }

        var deviceId = await _store.EnsureDeviceIdAsync(
            _noBackupDirectory, cancellationToken).ConfigureAwait(false);
        return (_engineClient, deviceId);
    }

    /// <summary>Request-gate usage for housekeeping budget checks.</summary>
    public int BudgetUsed => _gate.RequestsInWindow;

    public int Budget => _gate.Budget;

    private readonly object _housekeepingLock = new();
    private Task<AutoRetirementHousekeepingResult?>? _housekeepingTask;

    /// <summary>
    /// Background automatic old-shard retirement after a
    /// successful round (user ruling 2026-12-22: never ask the
    /// user to retire anything). Single-flight: the unified
    /// coordinator awaiting housekeeping joins the background
    /// run the diary round already started instead of racing
    /// it. Deliberately does not set <see cref="IsSyncing"/> —
    /// the user should not see a spinner for housekeeping —
    /// and failures only log; the engine backs off and retries
    /// on a later check.
    /// </summary>
    public Task<AutoRetirementHousekeepingResult?> RunAutoHousekeepingAsync(
        CancellationToken cancellationToken = default)
    {
        if (UsesV4Candidate)
        {
            // Legacy shard retirement must never inspect or
            // delete inside a V4 library.
            return Task.FromResult<AutoRetirementHousekeepingResult?>(null);
        }

        lock (_housekeepingLock)
        {
            if (_packagePaused || _disposed)
            {
                return Task.FromResult<AutoRetirementHousekeepingResult?>(null);
            }

            if (_housekeepingTask is { IsCompleted: false } running)
            {
                return running;
            }

            _housekeepingTask = RunAutoHousekeepingCoreAsync(cancellationToken);
            return _housekeepingTask;
        }
    }

    private async Task<AutoRetirementHousekeepingResult?>
        RunAutoHousekeepingCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var engine = await EnsureEngineAsync(cancellationToken)
                .ConfigureAwait(false);
            if (engine is null)
            {
                return null;
            }

            var result = await engine.RunAutoRetirementHousekeepingAsync(
                cancellationToken).ConfigureAwait(false);
            // State distinguishes observed / adopted (logical
            // retirement, physical deletion deferred) /
            // physically deleted.
            CrashLog.Step(
                $"auto-retire: acted={result.Acted} reason={result.Reason} "
                + $"elected={result.Elected} state={result.State} "
                + $"physicalDeletionDeferred={result.PhysicalDeletionDeferred} "
                + $"gateUsed={_gate.RequestsInWindow}/{_gate.Budget}");
            return result;
        }
        catch (Exception ex) when (
            ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            CrashLog.WriteCrash("SyncCoordinator.AutoHousekeeping", ex);
            return null;
        }
    }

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
        DisposeClient(_engineClient);
    }

    private IWebDavClient? _engineClient;

    // ---- V4 candidate routing ----

    private V4DiarySyncService BuildV4(IWebDavClient client)
    {
        _v4?.AdvanceBindingGeneration();
        var v4 = new V4DiarySyncService(
            client, _store, _v4Store!, _session, _gate,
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

        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                _engineClient = _clientFactory(credentials, _allowInsecureHttp);
            }
            catch (Exception ex) when (ex is WebDavSyncException or ArgumentException)
            {
                CrashLog.Step("sync: stored endpoint refused by policy");
                return null;
            }

            _credentials = credentials;
            _v4 = BuildV4(_engineClient);
            return _v4;
        }
        finally
        {
            _engineLock.Release();
        }
    }

    /// <summary>
    /// Candidate configure: V4 needs no conditional-write tier,
    /// so the legacy scratch probe (which writes probe files and
    /// can reject servers V4 works on) is replaced by a read-only
    /// connectivity + auth check — marker GET, and a root
    /// PROPFIND when no library exists yet. Nothing is written
    /// before disclosure and the join decision.
    /// </summary>
    private async Task<SyncConfigureResult> ConfigureV4Async(
        WebDavCredentials credentials,
        bool allowInsecureHttp,
        WebDavEndpointAssessment assessment,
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
            return new SyncConfigureResult(false, null, null, ex.Kind, null);
        }

        var probe = new WebDavProbeResult(
            assessment.ServerBindingFingerprint,
            IfMatchEnforced: null,
            IfNoneMatchEnforced: null,
            PropFindDepth1Works: true,
            DeleteWorks: false,
            StrongETags: null,
            FailureStage: null,
            CheckedAtUtc: _timeProvider.GetUtcNow());

        var stored = await _custody.StoreAsync(credentials, cancellationToken)
            .ConfigureAwait(false);
        if (stored != WebDavCredentialStoreResult.Stored)
        {
            DisposeClient(client);
            return new SyncConfigureResult(
                false, probe, null, null, "custody:" + stored);
        }

        await _store.SetMetaAsync(SyncMetaKeys.InsecureHttpAcknowledged,
            allowInsecureHttp ? "1" : null, cancellationToken).ConfigureAwait(false);
        _allowInsecureHttp = allowInsecureHttp;

        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _v4?.AdvanceBindingGeneration();
            DisposeClient(_engineClient);
            _credentials = credentials;
            _engineClient = client;
            _v4 = BuildV4(client);
        }
        finally
        {
            _engineLock.Release();
        }

        var join = deferAssessment
            ? null
            : await _v4!.AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        _initialized = true;
        StartDebounceTimer();
        Notify();
        return new SyncConfigureResult(true, probe, join, null, null);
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

    private SyncEngine BuildEngine(IWebDavClient client)
    {
        var engine = new SyncEngine(
            _store, _session, client,
            new SyncEngineOptions
            {
                NoBackupDirectory = _noBackupDirectory,
                TimeProvider = _timeProvider,
            },
            _gate);
        engine.StateChanged += (_, _) => Notify();
        return engine;
    }

    private async Task<SyncEngine?> EnsureEngineAsync(CancellationToken cancellationToken)
    {
        if (_engine is not null)
        {
            return _engine;
        }

        await _engineLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_engine is not null)
            {
                return _engine;
            }

            var retrieved = await _custody.TryRetrieveAsync(cancellationToken)
                .ConfigureAwait(false);
            if (retrieved.Credentials is not { } credentials)
            {
                return null;
            }

            try
            {
                _engineClient = _clientFactory(credentials, _allowInsecureHttp);
            }
            catch (Exception ex) when (ex is WebDavSyncException or ArgumentException)
            {
                // Stored endpoint no longer passes policy (e.g.
                // http acknowledgement lost): stay unconfigured
                // rather than reaching the network unassessed.
                CrashLog.Step("sync: stored endpoint refused by policy");
                return null;
            }

            _credentials = credentials;
            _engine = BuildEngine(_engineClient);
            return _engine;
        }
        finally
        {
            _engineLock.Release();
        }
    }

    private async Task<string> DeterminedModeAsync(CancellationToken cancellationToken)
    {
        // Probe bits persisted at configure time decide the tier
        // a fresh library records (plan §四: mode is the
        // library's property, fixed at initialization).
        var ifMatch = await _store.GetMetaAsync(
            SyncMetaKeys.ProbeIfMatchEnforced, cancellationToken).ConfigureAwait(false);
        return ifMatch == "1" ? SyncMode.Central : SyncMode.Sharded;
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
        if (result.Outcome == SyncOutcome.Completed
            || (UsesV4Candidate && result.Pulled > 0))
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

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        Notify();
        if (_session.IsUnlocked && IsEnabled && _initialized)
        {
            // Claim any deferred cold-start check so startup while
            // locked performs exactly one remote check on unlock.
            if (Interlocked.Exchange(ref _coldStartCheckPending, 0) == 1)
            {
                if (!IsSyncing && _lastRoundStartedAt is null)
                {
                    _ = SyncNowAsync(SyncTrigger.UnlockResume);
                }

                return;
            }

            // M14: manual lock paused sync; unlock补一轮.
            if (!IsSyncing)
            {
                _ = SyncNowAsync(SyncTrigger.UnlockResume);
            }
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
