using System.Globalization;
using System.Text.Json;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;

namespace Shiguang.Core.Sync;

public enum SyncTrigger
{
    Manual,
    AppOpen,
    AppClose,
    DebouncedEdit,
    UnlockResume,
    Foreground,
    EditorExit,
}

public enum SyncOutcome
{
    Completed,
    NoChange,
    LockedPaused,
    EncryptionGateBlocked,
    NotInitialized,
    NotJoined,
    AlreadyInitialized,
    KeyMismatch,
    LibraryInconsistent,
    UpgradeRequired,
    IntegrityStopped,
    ExpiredDevice,
    Deferred,
    Backoff,
    RateLimited,
    Unauthorized,
    CertificateUnsupported,
    WrongLibraryPassword,
    Failed,
}

public sealed record SyncResult(
    SyncOutcome Outcome,
    int Pushed = 0,
    int Pulled = 0,
    int TombstonesApplied = 0,
    int GcDeleted = 0,
    int PendingCount = 0,
    DateTimeOffset? NextEligibleAt = null,
    IReadOnlyList<(string ObjectType, string ObjectId)>? SuspectedDeleted = null,
    string? Detail = null,
    SyncRoundMetrics? Metrics = null);

/// <summary>Capability bits the B3 wizard/settings must surface (B1 review deviation 4).</summary>
public sealed record SyncCapabilityInfo(
    bool? IfMatchEnforced, bool? IfNoneMatchEnforced,
    bool? StrongETags, bool? PropFindWorks);

/// <summary>Status-page data surface (B3 renders; B2 prepares).</summary>
public sealed record SyncStatus(
    int PendingCount,
    DateTimeOffset? LastSyncAt,
    DateTimeOffset? BackoffUntil,
    bool WaitingForBudget,
    int RequestsInWindow,
    long UploadedBytesThisMonth,
    IReadOnlyList<SyncMissingAttachment> MissingAttachments,
    SyncCapabilityInfo Capabilities,
    bool PasswordChangedElsewhere,
    bool KeyMaterialConflict,
    string? DeviceId,
    string? LibraryId,
    string? Mode,
    TimeSpan? ClockSkew = null,
    int RequestBudget = WebDavRequestGate.FreeTierBudget,
    DateTimeOffset? BudgetRecoveryAt = null);

public sealed record SyncEngineOptions
{
    /// <summary>No-backup directory holding the DeviceId check copy (M14).</summary>
    public required string NoBackupDirectory { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Checkpoint: manifest commit every N pushed objects (M12).</summary>
    public int CheckpointObjectCount { get; init; } = 100;

    /// <summary>Checkpoint: or every this long during a bulk push (M12).</summary>
    public TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromMinutes(5);

    public int MaxConditionalRetries { get; init; } = 3;
    public int MaxTransientRetries { get; init; } = 3;

    /// <summary>Injectable delay for transient retries (tests use zero).</summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayAsync { get; init; }

    /// <summary>
    /// True when the engine wraps the client with the gate
    /// itself; false when the production adapter already gates
    /// with the same gate instance (one spend per request).
    /// </summary>
    public bool EngineOwnsGating { get; init; }

    /// <summary>
    /// P2-C diary bootstrap snapshot cache (disposable
    /// acceleration for first join; never authoritative).
    /// Disabling stops both generation and consumption, which
    /// is also the rollback switch: existing packs on the
    /// server are simply ignored.
    /// </summary>
    public bool DiarySnapshotEnabled { get; init; } = true;

    /// <summary>Minimum entry/template objects before a snapshot is worth generating or probing.</summary>
    public int DiarySnapshotMinObjects { get; init; } = 8;

    /// <summary>Changed objects since the last generation before regenerating (with the interval below).</summary>
    public int DiarySnapshotMinChangedObjects { get; init; } = 4;

    /// <summary>Minimum time between snapshot generations on one device.</summary>
    public TimeSpan DiarySnapshotMinInterval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Regenerate after this long if anything changed, however little.</summary>
    public TimeSpan DiarySnapshotMaxStaleness { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Server-GC actual-request cap per round (2026-12-22
    /// request-budget pass): a first join into an old library
    /// queued ~70 superseded-version files and deleted them all
    /// in the join round, eating a large share of the 500/30 min
    /// budget. Cleanup now drains over later rounds; nothing
    /// user-visible waits on it. The cap counts every request GC
    /// itself makes — the reference recheck (manifest/shard
    /// re-read), tombstone-directory PROPFINDs, file and
    /// directory DELETEs, and DELETEs that answer 404 — not
    /// only successful deletions: counting successes alone let
    /// a backlog of already-gone candidates spend unbounded
    /// requests. Candidates the budget cannot reach stay queued
    /// for a later round. The budget must exceed the reference
    /// recheck cost (1 + shard count when sharded) or GC can
    /// never reach a deletion.
    /// </summary>
    public int GcDeleteBudgetPerRound { get; init; } = 20;

    /// <summary>
    /// How often an otherwise idle round may re-read the whole
    /// shard set just to recheck whether pending GC hashes are
    /// still referenced (orphan shards can pin them for a long
    /// time). Rounds that pushed or pulled recheck immediately —
    /// references may have just dropped.
    /// </summary>
    public TimeSpan GcReferenceRecheckInterval { get; init; } = TimeSpan.FromDays(1);
}

/// <summary>
/// Debounce double-parameter policy: push after 5 s without
/// edits, and at most one debounced push round per 30 s
/// (retuned 2026-12-19 — the old 60 s / 2 min pair made a
/// phone edit invisible on the desktop for minutes, which
/// read as "sync is broken"). Manual, app-open, app-close,
/// unlock-resume and foreground rounds cross the interval;
/// nothing crosses a persisted rate-limit backoff.
/// </summary>
public static class SyncDebouncePolicy
{
    public static readonly TimeSpan EditQuietPeriod = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MinimumPushInterval = TimeSpan.FromSeconds(30);

    public static (bool Allowed, DateTimeOffset? NextEligibleAt) Evaluate(
        SyncTrigger trigger, DateTimeOffset now,
        DateTimeOffset? lastEditAt, DateTimeOffset? lastPushAt,
        DateTimeOffset? backoffUntil)
    {
        if (backoffUntil is { } backoff && now < backoff)
        {
            return (false, backoff);
        }

        var next = now;
        if (trigger == SyncTrigger.DebouncedEdit && lastEditAt is { } edit)
        {
            var eligible = edit + EditQuietPeriod;
            if (eligible > next)
            {
                next = eligible;
            }
        }

        // Manual, app-open, app-close, unlock-resume (M14:
        // 解锁后自动补一轮）, and foreground (the user just came
        // back to this device; the coordinator throttles it)
        // cross the interval; backoff binds everyone. The
        // interval exists to coalesce debounced pushes, and
        // applying it to an app-open/foreground pull meant a
        // phone edit made just after this device's last push
        // stayed invisible until a manual sync (2026-12-19
        // user report) — opening the app must always pull.
        if (trigger is not (SyncTrigger.Manual or SyncTrigger.AppOpen
                or SyncTrigger.AppClose or SyncTrigger.UnlockResume
                or SyncTrigger.Foreground or SyncTrigger.EditorExit)
            && lastPushAt is { } push)
        {
            var eligible = push + MinimumPushInterval;
            if (eligible > next)
            {
                next = eligible;
            }
        }

        return next <= now ? (true, null) : (false, next);
    }
}

/// <summary>429/403 backoff: Retry-After wins, else exponential 1 min → 30 min cap + jitter (M12).</summary>
public static class SyncBackoffPolicy
{
    public static readonly TimeSpan BaseDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(30);

    public static TimeSpan Compute(int attempt, TimeSpan? retryAfter, double jitterFraction = 0)
    {
        if (retryAfter is { } hint && hint > TimeSpan.Zero)
        {
            return hint > MaxDelay ? MaxDelay : hint;
        }

        var exponential = BaseDelay * Math.Pow(2, Math.Min(attempt, 5));
        if (exponential > MaxDelay)
        {
            exponential = MaxDelay;
        }

        var jitter = TimeSpan.FromTicks((long)(exponential.Ticks * 0.25 * jitterFraction));
        return exponential + jitter;
    }
}

/// <summary>Thrown internally when remote data fails integrity checks; sync stops, local data untouched.</summary>
public sealed class SyncIntegrityException : Exception
{
    public SyncIntegrityException(string message) : base(message)
    {
    }

    public SyncIntegrityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// The sync engine (plan §五 B2): pull manifest → three-way
/// compare → total-order adjudication → push (attachment
/// blobs → version files → manifest commit point), with
/// bounded conditional-write retry, checkpointed bulk push,
/// persisted rate-limit backoff, tombstone horizon /
/// expired-device判定， server GC with reference counting
/// and a one-round grace, and unlock-session-only operation
/// (M14: manual lock pauses, unlock resumes with a round,
/// pending count stays visible while locked).
///
/// Both tiers share this round logic: central adjudicates
/// against the one manifest, sharded against the S4 merged
/// view of per-device shards and writes only the own shard
/// (坚果云定档降级档，2026-12-15 真机探针）.
/// </summary>
public sealed partial class SyncEngine
{
    private readonly ISyncLocalStore _store;
    private readonly IDiaryEncryptionSession _session;
    private readonly IWebDavClient _client;
    private readonly CentralManifestTransport _transport;
    private readonly ShardedManifestTransport _shardedTransport;
    private readonly SyncEngineOptions _options;
    private readonly IWebDavRequestGate? _gate;
    private readonly SemaphoreSlim _roundLock = new(1, 1);
    private bool _gateRestored;
    private readonly HashSet<string> _ensuredCollections = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _ensureCollectionLock = new(1, 1);
    private readonly SemaphoreSlim _rememberBlobLock = new(1, 1);

    // B4 request economy (plan S6② steady state ≈ 3+k+a):
    // collections once ensured and the library marker once
    // verified against the local binding are cached for this
    // engine instance instead of re-spending MKCOL×3 + GET
    // library.json every round (measured 8 requests per
    // one-entry writing round, 48 per 30-minute session —
    // over the §七.8 budget of 40). Any failed round drops
    // both caches, so server-side changes (wiped marker,
    // deleted collections) are re-discovered on the next
    // attempt; a fresh process/configure always re-verifies.
    private SyncLibraryMarker? _verifiedMarker;

    /// <summary>
    /// Shard identities as read by the last successful sharded
    /// round, for the automatic-retirement housekeeping that
    /// runs after it (zero extra requests: the round already
    /// downloaded every shard). Consumed once by
    /// <see cref="RunAutoRetirementHousekeepingAsync"/>.
    /// </summary>
    private sealed record ShardRoundSnapshot(
        string LibraryId,
        string OwnDeviceId,
        bool JoiningRound,
        IReadOnlyList<AutoCleanupIdentity> Identities);

    private ShardRoundSnapshot? _lastShardRound;

    private long _pendingUploadedBytes;
    private int _spendsSinceWindowPersist;

    private void InvalidateServerAssumptions()
    {
        _ensuredCollections.Clear();
        _verifiedMarker = null;
        _shardedTransport.ClearCache();
    }

    public SyncEngine(
        ISyncLocalStore store,
        IDiaryEncryptionSession session,
        IWebDavClient client,
        SyncEngineOptions options,
        IWebDavRequestGate? gate = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        ArgumentNullException.ThrowIfNull(client);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _gate = gate;
        var baseClient = options.EngineOwnsGating && gate is not null
            ? new GatedWebDavClient(client, gate)
            : client;
        _client = new RoundCountingWebDavClient(baseClient);
        _transport = new CentralManifestTransport(_client);
        _shardedTransport = new ShardedManifestTransport(_client, EnsureCollectionAsync);
        if (_gate is not null)
        {
            // Persist the rolling window on every spend (韩峻定：
            // restart must not reset the self-limit) and surface
            // the waiting state to the status page.
            _gate.SpendPersisted = timestamps =>
            {
                // B4: persisting on every spend costs a database
                // open + write transaction per request (measured
                // dominant in bulk first transfer). Persist every
                // 25 spends and at round end / 429; a crash loses
                // at most 24 spends of self-limit accounting,
                // still far inside the server cap headroom.
                // Spends now arrive concurrently (parallel pull);
                // count atomically so the persist cadence holds.
                if (Interlocked.Increment(ref _spendsSinceWindowPersist) >= 25
                    && Interlocked.Exchange(ref _spendsSinceWindowPersist, 0) >= 25)
                {
                    _ = PersistRateWindowAsync(timestamps);
                }
            };
            _gate.WaitingChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
        }

        _session.StateChanged += (_, _) => StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised on lock transitions and budget-wait flips (status page).</summary>
    public event EventHandler? StateChanged;

    private DateTimeOffset Now => _options.TimeProvider.GetUtcNow();

    // ---- initialization / binding (engine side; B3 wizard UI) ----

    /// <summary>
    /// LibraryId of a new-library initialization this device
    /// started but has not finished resetting transfer state
    /// for. Persisted BEFORE library.json is written: if the
    /// process dies (or the network drops) after the marker
    /// lands but before the reset, the next initialize / merge
    /// recognises the marker as our own interrupted
    /// initialization — not an existing library to join with
    /// the old baselines, which would stop on
    /// vanished-object integrity — and finishes the reset.
    /// Cleared once the reset lands; from there the binding
    /// plus ordinary sync rounds resume any partial upload
    /// (create-only PUTs and checkpoint baselines make
    /// re-uploading already-published objects idempotent).
    /// A pending id that does not match the server marker is
    /// inert: reconnecting the original library, changing
    /// credentials, or joining an existing library never
    /// resets baselines.
    /// </summary>
    private const string InitializePendingLibraryKey = "initializePendingLibraryId";

    /// <summary>
    /// Drops every piece of transfer state that points at a
    /// previous library so the next round republishes diary
    /// objects, attachment ciphertext, accounting and the
    /// vault into a confirmed-empty new library: SyncState
    /// baselines, tombstones, known-attachment cache,
    /// watermarks, GC bookkeeping, accounting publish
    /// confirmation and vault publish state (store-side, one
    /// transaction). Business data, attachment keys, diary /
    /// accounting / vault device identities and key material
    /// are preserved. Only ever called after the server was
    /// confirmed empty (or holds our own interrupted
    /// initialization marker) and the user explicitly chose
    /// initialize — never on join / merge / reconnect.
    /// </summary>
    private async Task ResetTransferStateForNewLibraryAsync(
        CancellationToken cancellationToken)
    {
        await _store.ClearSyncBaselinesAsync(cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(InitializePendingLibraryKey, null, cancellationToken)
            .ConfigureAwait(false);
        InvalidateServerAssumptions();
    }

    /// <summary>
    /// Initializes a fresh sync library: create-only
    /// library.json, then write-back verification of
    /// libraryId/file hash (B1 review deviation 4: when
    /// If-None-Match is not enforced the read-back is the only
    /// protection against a raced initialization), transfer
    /// state rebuilt for the new library (a previously synced
    /// device pointing at a new empty directory must
    /// republish everything instead of stopping on its old
    /// baselines), binding persisted, first sync round
    /// uploads the library. Calling again after an interrupted
    /// initialization of this same library finishes it.
    /// </summary>
    public async Task<SyncResult> InitializeLibraryAsync(
        string mode = SyncMode.Central,
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused,
                PendingCount: await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false));
        }

        var gate = await CheckEncryptionGateAsync(cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return gate;
        }

        var existing = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            var pendingLibraryId = await _store.GetMetaAsync(
                InitializePendingLibraryKey, cancellationToken).ConfigureAwait(false);
            if (string.Equals(pendingLibraryId, existing.LibraryId, StringComparison.Ordinal)
                && string.Equals(existing.KeyFingerprint, _session.SyncKeyFingerprint,
                    StringComparison.Ordinal))
            {
                // Our own interrupted initialization: the marker
                // landed, the transfer-state reset did not (or
                // its completion was not recorded). Finish it
                // and publish; partial uploads already on the
                // server are idempotent to redo.
                await ResetTransferStateForNewLibraryAsync(cancellationToken)
                    .ConfigureAwait(false);
                await BindAsync(existing, serverBindingFingerprint, cancellationToken)
                    .ConfigureAwait(false);
                return await SyncAsync(SyncTrigger.Manual, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }

            return new SyncResult(SyncOutcome.AlreadyInitialized,
                Detail: "library.json already exists; join decision required.");
        }

        var marker = new SyncLibraryMarker
        {
            LibraryId = Guid.NewGuid().ToString("D").ToLowerInvariant(),
            KeyFingerprint = _session.SyncKeyFingerprint,
            Mode = mode,
        };
        // Record the intent before the marker write so any
        // interruption from here on is resumable (see
        // InitializePendingLibraryKey). The reset itself waits
        // until the empty directory is confirmed ours: losing
        // the race below must leave the old baselines intact
        // for joining the winner's library.
        await _store.SetMetaAsync(
            InitializePendingLibraryKey, marker.LibraryId, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            await _transport.WriteLibraryMarkerAsync(marker, cancellationToken)
                .ConfigureAwait(false);
            AddUploadedBytes(
                SyncManifestCodec.SerializeLibraryMarker(marker).Length);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
        {
            // Lost the initialization race (S5): re-read and let
            // the caller enter the join decision. Our pending
            // id names a library that never existed; drop it.
            await _store.SetMetaAsync(InitializePendingLibraryKey, null, cancellationToken)
                .ConfigureAwait(false);
            return new SyncResult(SyncOutcome.AlreadyInitialized,
                Detail: "Another device initialized the library first.");
        }

        // Write-back verification (always; load-bearing when
        // If-None-Match is unenforced): what is on the server
        // must be exactly the marker we wrote.
        var readBack = await _client.GetAsync(SyncLayout.LibraryMarkerPath, cancellationToken)
            .ConfigureAwait(false);
        var expectedBytes = SyncManifestCodec.SerializeLibraryMarker(marker);
        if (!string.Equals(
                SyncKeyDerivation.Sha256Hex(readBack.Content),
                SyncKeyDerivation.Sha256Hex(expectedBytes),
                StringComparison.Ordinal))
        {
            return new SyncResult(SyncOutcome.IntegrityStopped,
                Detail: "library.json read-back does not match what was written.");
        }

        // Confirmed: this was an empty directory and the user
        // explicitly initialized it. Rebuild transfer state so
        // diary, attachments, accounting and vault republish
        // from local business data instead of trusting
        // baselines / known-attachment caches / publish
        // confirmations that describe the old library.
        await ResetTransferStateForNewLibraryAsync(cancellationToken)
            .ConfigureAwait(false);
        await BindAsync(marker, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        return await SyncAsync(SyncTrigger.Manual, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Same-key merge binding (freeze 3 case 3): reads the
    /// marker, verifies the key fingerprint matches this
    /// diary, and persists the binding. Different-key and
    /// empty-book joins are B3 wizard flows.
    /// </summary>
    public async Task<SyncResult> AdoptLibraryBindingAsync(
        string? serverBindingFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused);
        }

        var marker = await _transport.ReadLibraryMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            return new SyncResult(SyncOutcome.NotInitialized);
        }

        if (!SyncManifest.SupportsSchema(marker.SchemaVersion))
            return new SyncResult(SyncOutcome.UpgradeRequired);

        if (!string.Equals(marker.KeyFingerprint, _session.SyncKeyFingerprint,
                StringComparison.Ordinal))
        {
            return new SyncResult(SyncOutcome.KeyMismatch,
                Detail: "Server library belongs to a different diary key.");
        }

        // Resuming our own interrupted new-library
        // initialization through the merge entry (the wizard
        // routes a same-key marker there): finish the
        // transfer-state reset before binding, or the first
        // round stops on the old library's baselines. Any
        // other marker — reconnecting the original library,
        // changed credentials, joining an existing library —
        // keeps every baseline and integrity check intact.
        var pendingLibraryId = await _store.GetMetaAsync(
            InitializePendingLibraryKey, cancellationToken).ConfigureAwait(false);
        if (string.Equals(pendingLibraryId, marker.LibraryId, StringComparison.Ordinal))
        {
            await ResetTransferStateForNewLibraryAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        await BindAsync(marker, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        return new SyncResult(SyncOutcome.Completed);
    }

    private async Task BindAsync(
        SyncLibraryMarker marker, string? serverBindingFingerprint,
        CancellationToken cancellationToken)
    {
        _verifiedMarker = null; // Rebinding starts a new verification scope.
        await _store.SetMetaAsync(SyncMetaKeys.LibraryId, marker.LibraryId, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.Mode, marker.Mode, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.KeyFingerprint, marker.KeyFingerprint,
            cancellationToken).ConfigureAwait(false);
        if (serverBindingFingerprint is not null)
        {
            await _store.SetMetaAsync(SyncMetaKeys.ServerBindingFingerprint,
                serverBindingFingerprint, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Persists probe capability bits for the B3 wizard/settings disclosure.</summary>
    public async Task SaveProbeResultAsync(
        WebDavProbeResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        // Tri-state bits: unmeasured (null) clears the key so
        // status reads "unknown", never a fabricated false.
        await _store.SetMetaAsync(SyncMetaKeys.ProbeIfMatchEnforced,
            MetaBool(result.IfMatchEnforced), cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.ProbeIfNoneMatchEnforced,
            MetaBool(result.IfNoneMatchEnforced), cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.ProbeStrongETags,
            MetaBool(result.StrongETags), cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.ProbePropFindWorks,
            MetaBool(result.PropFindDepth1Works), cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.ServerBindingFingerprint,
            result.ServerBindingFingerprint, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Expired-device confirmation (M10); B3 UI collects keep/discard.</summary>
    public async Task ResolveExpiredAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keep,
        IReadOnlyList<(string ObjectType, string ObjectId)> discard,
        CancellationToken cancellationToken = default)
    {
        await _store.ResolveExpiredObjectsAsync(keep, discard, cancellationToken)
            .ConfigureAwait(false);
        var pendingHorizon = await _store.GetMetaAsync(
            "pendingExpiredHorizon", cancellationToken).ConfigureAwait(false);
        if (pendingHorizon is not null)
        {
            await _store.SetMetaAsync(SyncMetaKeys.TombstoneHorizon, pendingHorizon,
                cancellationToken).ConfigureAwait(false);
            await _store.SetMetaAsync("pendingExpiredHorizon", null, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // ---- status ----

    public async Task<SyncStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var month = Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var uploaded = await _store.GetMetaAsync(
            SyncMetaKeys.UploadedBytesMonth(month), cancellationToken).ConfigureAwait(false);
        return new SyncStatus(
            PendingCount: await _store.PendingCountAsync(cancellationToken).ConfigureAwait(false),
            LastSyncAt: ParseMetaTime(await _store.GetMetaAsync(
                SyncMetaKeys.LastSyncAtUtc, cancellationToken).ConfigureAwait(false)),
            BackoffUntil: ParseMetaTime(await _store.GetMetaAsync(
                SyncMetaKeys.BackoffUntilUtc, cancellationToken).ConfigureAwait(false)),
            WaitingForBudget: _gate?.IsWaitingForBudget ?? false,
            RequestsInWindow: _gate?.RequestsInWindow ?? 0,
            RequestBudget: _gate?.Budget ?? WebDavRequestGate.FreeTierBudget,
            BudgetRecoveryAt: _gate?.NextBudgetRecoveryAt,
            UploadedBytesThisMonth: long.TryParse(uploaded, out var bytes) ? bytes : 0,
            MissingAttachments: await _store.GetMissingAttachmentsAsync(cancellationToken)
                .ConfigureAwait(false),
            Capabilities: new SyncCapabilityInfo(
                ParseMetaBool(await _store.GetMetaAsync(SyncMetaKeys.ProbeIfMatchEnforced,
                    cancellationToken).ConfigureAwait(false)),
                ParseMetaBool(await _store.GetMetaAsync(SyncMetaKeys.ProbeIfNoneMatchEnforced,
                    cancellationToken).ConfigureAwait(false)),
                ParseMetaBool(await _store.GetMetaAsync(SyncMetaKeys.ProbeStrongETags,
                    cancellationToken).ConfigureAwait(false)),
                ParseMetaBool(await _store.GetMetaAsync(SyncMetaKeys.ProbePropFindWorks,
                    cancellationToken).ConfigureAwait(false))),
            PasswordChangedElsewhere: ParseMetaBool(await _store.GetMetaAsync(
                SyncMetaKeys.PasswordChangedElsewhere, cancellationToken).ConfigureAwait(false)) == true,
            KeyMaterialConflict: ParseMetaBool(await _store.GetMetaAsync(
                SyncMetaKeys.KeyMaterialConflict, cancellationToken).ConfigureAwait(false)) == true,
            DeviceId: await _store.GetMetaAsync(SyncMetaKeys.DeviceId, cancellationToken)
                .ConfigureAwait(false),
            LibraryId: await _store.GetMetaAsync(SyncMetaKeys.LibraryId, cancellationToken)
                .ConfigureAwait(false),
            Mode: await _store.GetMetaAsync(SyncMetaKeys.Mode, cancellationToken)
                .ConfigureAwait(false),
            ClockSkew: long.TryParse(await _store.GetMetaAsync(
                    SyncMetaKeys.ClockSkewMinutes, cancellationToken)
                .ConfigureAwait(false), out var skewMinutes)
                ? TimeSpan.FromMinutes(skewMinutes)
                : null);
    }

    // ---- main round ----

    public async Task<SyncResult> SyncAsync(
        SyncTrigger trigger,
        IProgress<SyncBaselineProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SyncRoundWithRetriesAsync(trigger, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _roundLock.Release();
        }
    }

    private async Task<SyncResult> SyncRoundWithRetriesAsync(
        SyncTrigger trigger, IProgress<SyncBaselineProgress>? progress,
        CancellationToken cancellationToken)
    {
        var counter = new SyncRoundRequestCounter("diary", trigger.ToString(), Now);
        using var counterScope = RoundCountingWebDavClient.Attach(counter);
        var pendingBefore = await _store.PendingCountAsync(cancellationToken)
            .ConfigureAwait(false);

        SyncResult Finish(SyncResult result, string? skipReason = null) =>
            result with
            {
                Metrics = counter.Snapshot(
                    Now,
                    pendingBefore,
                    result.PendingCount,
                    result.Pushed,
                    result.Pulled,
                    result.GcDeleted,
                    skipReason),
            };

        await RestoreRateWindowAsync(cancellationToken).ConfigureAwait(false);

        // Unlock-session only (M14): locked = paused, pending
        // count visible, zero network requests.
        if (!_session.IsUnlocked)
        {
            return Finish(new SyncResult(SyncOutcome.LockedPaused,
                PendingCount: pendingBefore), skipReason: "locked");
        }

        var gate = await CheckEncryptionGateAsync(cancellationToken).ConfigureAwait(false);
        if (gate is not null)
        {
            return Finish(gate with { PendingCount = pendingBefore },
                skipReason: "encryption-gate");
        }

        var backoffUntil = ParseMetaTime(await _store.GetMetaAsync(
            SyncMetaKeys.BackoffUntilUtc, cancellationToken).ConfigureAwait(false));
        var lastEdit = ParseMetaTime(await _store.GetMetaAsync(
            SyncMetaKeys.LastEditAtUtc, cancellationToken).ConfigureAwait(false));
        var lastPush = ParseMetaTime(await _store.GetMetaAsync(
            "lastPushAtUtc", cancellationToken).ConfigureAwait(false));
        var (allowed, nextEligible) = SyncDebouncePolicy.Evaluate(
            trigger, Now, lastEdit, lastPush, backoffUntil);
        if (!allowed)
        {
            var outcome = backoffUntil is { } b && Now < b
                ? SyncOutcome.Backoff
                : SyncOutcome.Deferred;
            return Finish(new SyncResult(outcome,
                PendingCount: pendingBefore,
                NextEligibleAt: nextEligible),
                skipReason: outcome == SyncOutcome.Backoff ? "backoff" : "debounce");
        }

        var conditionalAttempts = 0;
        var transientAttempts = 0;
        while (true)
        {
            try
            {
                SyncResult result;
                try
                {
                    result = await SyncRoundOnceAsync(trigger, progress, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // Failed round: cached collections/marker may
                    // no longer match the server; re-discover.
                    InvalidateServerAssumptions();
                    throw;
                }
                if (result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
                {
                    await _store.SetMetaAsync(SyncMetaKeys.BackoffAttempt, "0",
                        cancellationToken).ConfigureAwait(false);
                    await _store.SetMetaAsync(SyncMetaKeys.BackoffUntilUtc, null,
                        cancellationToken).ConfigureAwait(false);
                }

                await FlushUploadedBytesAsync(cancellationToken)
                    .ConfigureAwait(false);
                await FlushRateWindowAsync().ConfigureAwait(false);
                return Finish(result);
            }
            catch (WebDavSyncException ex) when (
                ex.Kind == WebDavErrorKind.PreconditionFailed
                && conditionalAttempts < _options.MaxConditionalRetries)
            {
                // Another device committed first: re-read,
                // re-merge, retry (bounded).
                counter.RecordRetry();
                conditionalAttempts++;
            }
            catch (WebDavSyncException ex) when (
                ex.Kind is WebDavErrorKind.TooManyRequests or WebDavErrorKind.Forbidden)
            {
                // Rate limit (M12): persist backoff, stop the
                // whole round — no per-file retry storm.
                var attemptRaw = await _store.GetMetaAsync(
                    SyncMetaKeys.BackoffAttempt, cancellationToken).ConfigureAwait(false);
                var attempt = int.TryParse(attemptRaw, out var parsed) ? parsed : 0;
                var delay = SyncBackoffPolicy.Compute(attempt, ex.RetryAfter,
                    Random.Shared.NextDouble());
                var until = Now + delay;
                await _store.SetMetaAsync(SyncMetaKeys.BackoffAttempt,
                    (attempt + 1).ToString(CultureInfo.InvariantCulture), cancellationToken)
                    .ConfigureAwait(false);
                await _store.SetMetaAsync(SyncMetaKeys.BackoffUntilUtc,
                    until.ToString("O"), cancellationToken).ConfigureAwait(false);
                if (_gate is not null)
                {
                    await PersistRateWindowAsync(_gate.SnapshotTimestamps())
                        .ConfigureAwait(false);
                }

                return Finish(new SyncResult(SyncOutcome.RateLimited,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    NextEligibleAt: until,
                    Detail: $"被服务端限流，{Math.Ceiling(delay.TotalMinutes)} 分钟后自动继续。"));
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.Unauthorized)
            {
                // 401 never retries; the wizard re-checks the
                // app password (B3).
                return Finish(new SyncResult(SyncOutcome.Unauthorized,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false)));
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.CertificateError)
            {
                // Explicit unsupported path for self-signed
                // servers (B1 review deviation 1).
                return Finish(new SyncResult(SyncOutcome.CertificateUnsupported,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    Detail: "证书验证失败：自签证书服务器暂不支持（Android 默认不信任用户 CA）。"));
            }
            catch (WebDavSyncException ex) when (
                ex.Kind is WebDavErrorKind.ServerError or WebDavErrorKind.NetworkError
                    or WebDavErrorKind.Locked
                && transientAttempts < _options.MaxTransientRetries)
            {
                counter.RecordRetry();
                transientAttempts++;
                var delay = TimeSpan.FromSeconds(Math.Pow(2, transientAttempts));
                if (_options.DelayAsync is { } delayAsync)
                {
                    await delayAsync(delay, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(delay, _options.TimeProvider, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (SyncIntegrityException ex)
            {
                return Finish(new SyncResult(SyncOutcome.IntegrityStopped,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    Detail: ex.Message));
            }
            catch (WebDavSyncException ex)
            {
                return Finish(new SyncResult(SyncOutcome.Failed,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    Detail: ex.Message));
            }
        }
    }

    private async Task<SyncResult?> CheckEncryptionGateAsync(CancellationToken cancellationToken)
    {
        // 开启门禁 (M4): HasEncryption and zero plaintext rows;
        // per-entry assertion happens again at prepare/push.
        if (!_session.HasEncryption)
        {
            return new SyncResult(SyncOutcome.EncryptionGateBlocked,
                Detail: "尚未设置日记口令，不能开启同步。");
        }

        var plaintext = await _store.CountPlaintextRowsAsync(cancellationToken)
            .ConfigureAwait(false);
        return plaintext > 0
            ? new SyncResult(SyncOutcome.EncryptionGateBlocked,
                Detail: $"仍有 {plaintext} 篇未加密，批量加密完成前不能同步。")
            : null;
    }

    private async Task<SyncResult> SyncRoundOnceAsync(
        SyncTrigger trigger,
        IProgress<SyncBaselineProgress>? progress, CancellationToken cancellationToken)
    {
        var deviceId = await _store.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);

        // Local preparation first: baseline + reconciliation
        // scan are zero-network (M11).
        var prepared = await _store.PrepareAsync(_session, deviceId, progress, cancellationToken)
            .ConfigureAwait(false);
        var localObjects = prepared.Objects.ToDictionary(
            o => (o.ObjectType, o.ObjectId));
        var localTombstones = await _store.LoadTombstonesAsync(cancellationToken)
            .ConfigureAwait(false);

        var marker = _verifiedMarker
            ?? await _transport.ReadLibraryMarkerAsync(cancellationToken)
                .ConfigureAwait(false);
        var boundLibraryId = await _store.GetMetaAsync(SyncMetaKeys.LibraryId, cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            return new SyncResult(
                boundLibraryId is null ? SyncOutcome.NotInitialized : SyncOutcome.LibraryInconsistent,
                PendingCount: await _store.PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false),
                Detail: boundLibraryId is null
                    ? "同步目录尚未初始化。"
                    : "已绑定的同步目录标记消失，已停同步。");
        }

        if (!string.Equals(marker.KeyFingerprint, _session.SyncKeyFingerprint,
                StringComparison.Ordinal))
        {
            return new SyncResult(SyncOutcome.KeyMismatch,
                Detail: "同步目录属于另一把日记钥匙，拒绝合并。");
        }

        if (!SyncManifest.SupportsSchema(marker.SchemaVersion))
        {
            return new SyncResult(SyncOutcome.UpgradeRequired,
                Detail: "同步库 schema 高于本端支持版本，请升级应用。");
        }

        if (boundLibraryId is null)
        {
            return new SyncResult(SyncOutcome.NotJoined,
                Detail: "同步目录已存在，需要先完成加入判定。");
        }

        if (!string.Equals(boundLibraryId, marker.LibraryId, StringComparison.Ordinal))
        {
            return new SyncResult(SyncOutcome.LibraryInconsistent,
                Detail: "同步目录与本地绑定不一致，已停同步。");
        }

        _verifiedMarker = marker;

        // Adjudication view + write predecessor, per tier.
        // Central: both are the one manifest. Sharded: the
        // view is the S4 merge of every shard, the predecessor
        // is this device's own shard (single-writer, §四).
        var sharded = marker.Mode == SyncMode.Sharded;
        // Housekeeping snapshot for this round, published to
        // _lastShardRound only when the round completes
        // successfully — automatic retirement adopts from the
        // converged state, so a failed/deferred round must not
        // leave a snapshot housekeeping could act on.
        ShardRoundSnapshot? shardSnapshot = null;
        RemoteManifest? remote;
        SyncManifest? manifest;
        IReadOnlyList<SyncObjectDescriptor> shardLosers = [];
        var shardMaxSeq = 0L;
        HashSet<string> roundShardIds = new(StringComparer.Ordinal);
        // Retired-shard union read this round (sharded only):
        // carried forward in the own shard's ext on the next
        // write so the record outlives the retiring device.
        IReadOnlyList<RetiredShardEntry> retiredShards = [];
        // Revived-after-retirement: own shard was adopted and
        // deleted by another device; the write predecessor is
        // the retired file's recorded revision/hash, absent on
        // the server by design.
        RemoteManifest? retiredOwnPredecessor = null;
        var ownShardVerifiedThisRound = false;
        var binding = new SyncServerBinding(
            await _store.GetMetaAsync(SyncMetaKeys.ServerBindingFingerprint, cancellationToken)
                .ConfigureAwait(false) ?? "",
            marker.LibraryId, marker.KeyFingerprint, marker.Mode);
        if (sharded)
        {
            var shardSet = await _shardedTransport.ReadAllAsync(deviceId, cancellationToken)
                .ConfigureAwait(false);
            // Validate every shard BEFORE the known-shard gate:
            // the retired-shard list that lets the gate prune a
            // missing shard is only trusted from HMAC-verified
            // shards. Watermarks are saved after the gate so a
            // deferred round persists nothing, as before.
            foreach (var shard in shardSet.Shards)
            {
                if (!SyncManifestValidator.IsConsistentWithLibrary(
                        shard.Manifest, marker, binding))
                {
                    return new SyncResult(SyncOutcome.LibraryInconsistent,
                        Detail: "分片与 library.json 不一致，已停同步。");
                }

                var shardWatermark = await LoadShardWatermarkAsync(
                    marker.LibraryId, shard.Manifest.ShardDeviceId!, cancellationToken)
                    .ConfigureAwait(false);
                var validation = ValidateManifest(
                    shard.Manifest, shard.FileBytes, shardWatermark);
                if (validation == ManifestAcceptance.AcceptedReadOnlyUnknownSchema)
                {
                    return new SyncResult(SyncOutcome.UpgradeRequired,
                        Detail: "服务端分片 schema 高于本端支持版本，请升级应用。");
                }

                if (validation is not ManifestAcceptance.Accepted)
                {
                    throw new SyncIntegrityException(
                        $"Shard integrity check failed: {validation}.");
                }
            }

            retiredShards = RetiredShards.Union(
                shardSet.Shards.Select(s => s.Manifest));
            var missingShards = await CheckKnownShardsAsync(
                marker.LibraryId, shardSet, retiredShards, cancellationToken)
                .ConfigureAwait(false);
            if (missingShards.Count > 0)
            {
                // Stale enumeration: adjudicating, writing or
                // GC-ing over a partial shard set can overwrite
                // the own shard, misjudge an expired device, or
                // delete version files a missing shard still
                // references. Abort retryably, nothing written.
                // A missing shard on the retired list is not
                // missing — it was adopted and deleted on
                // purpose, and the gate prunes it instead.
                return new SyncResult(SyncOutcome.Deferred,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    Detail: "服务端分片列表不完整（已知分片缺失），本轮已推迟重试。");
            }

            roundShardIds = shardSet.Shards
                .Select(s => s.Manifest.ShardDeviceId!).ToHashSet(StringComparer.Ordinal);
            foreach (var shard in shardSet.Shards)
            {
                await SaveShardWatermarkAsync(
                    marker.LibraryId, shard.Manifest.ShardDeviceId!,
                    new ManifestWatermark(
                        shard.Manifest.ManifestRevision, shard.FileSha256Hex),
                    cancellationToken).ConfigureAwait(false);
            }

            remote = shardSet.OwnShard;
            ownShardVerifiedThisRound = shardSet.OwnShardVerified && remote is not null;
            if (remote is null
                && retiredShards.FirstOrDefault(e => e.DeviceId == deviceId)
                    is { } ownRetirement)
            {
                // This device's shard was retired while it was
                // away. Continue the revision chain from the
                // retired file instead of restarting at 1,
                // which every peer's watermark would reject as
                // a rollback. (The gate above already refused
                // to prune when the local watermark is newer
                // than the retirement record.)
                retiredOwnPredecessor = new RemoteManifest(
                    new SyncManifest
                    {
                        LibraryId = marker.LibraryId,
                        Mode = SyncMode.Sharded,
                        ShardDeviceId = deviceId,
                        KeyFingerprint = marker.KeyFingerprint,
                        ManifestRevision = ownRetirement.Revision,
                    },
                    [], null, ownRetirement.FileSha256Hex);
            }
            manifest = shardSet.Merged;
            shardLosers = shardSet.LoserCandidates;
            shardMaxSeq = shardSet.MaxPublishSeq;
            // Automatic-retirement housekeeping snapshot: every
            // shard's identity, file hash, newest authored time
            // and activity stamp, from the read this round
            // already paid for. A round with no own shard yet is
            // a joining round — housekeeping observes but never
            // acts on it.
            shardSnapshot = new ShardRoundSnapshot(
                marker.LibraryId, deviceId,
                JoiningRound: remote is null && retiredOwnPredecessor is null,
                Identities: shardSet.Shards.Select(shard =>
                {
                    var owner = shard.Manifest.ShardDeviceId!;
                    var maxHlc = shard.Manifest.Descriptors
                        .Where(d => string.Equals(
                            d.DeviceId, owner, StringComparison.Ordinal))
                        .Select(d => d.EditHlc)
                        .Concat(shard.Manifest.Tombstones
                            .Where(t => string.Equals(
                                t.DeviceId, owner, StringComparison.Ordinal))
                            .Select(t => t.DeletedHlc))
                        .DefaultIfEmpty(0).Max();
                    var (hasCapability, lastSeen) =
                        ShardActivity.Parse(shard.Manifest);
                    return new AutoCleanupIdentity(
                        owner, shard.FileSha256Hex,
                        maxHlc > 0
                            ? DateTimeOffset.FromUnixTimeMilliseconds(
                                HybridLogicalClock.WallMillis(maxHlc))
                            : null,
                        hasCapability, lastSeen);
                }).ToList());
        }
        else
        {
            remote = await _transport.ReadAsync(cancellationToken).ConfigureAwait(false);
            manifest = remote?.Manifest;
            if (manifest is not null)
            {
                if (!SyncManifestValidator.IsConsistentWithLibrary(manifest, marker, binding))
                {
                    return new SyncResult(SyncOutcome.LibraryInconsistent,
                        Detail: "manifest 与 library.json 不一致，已停同步。");
                }

                var watermark = await LoadWatermarkAsync(cancellationToken)
                    .ConfigureAwait(false);
                var validation = ValidateManifest(manifest, remote!.FileBytes, watermark);
                if (validation == ManifestAcceptance.AcceptedReadOnlyUnknownSchema)
                {
                    return new SyncResult(SyncOutcome.UpgradeRequired,
                        Detail: "服务端 manifest schema 高于本端支持版本，请升级应用。");
                }

                if (validation is not ManifestAcceptance.Accepted)
                {
                    throw new SyncIntegrityException(
                        $"Manifest integrity check failed: {validation}.");
                }

                await SaveWatermarkAsync(
                    new ManifestWatermark(manifest.ManifestRevision, remote.FileSha256Hex),
                    cancellationToken).ConfigureAwait(false);
            }
        }

        var remoteDescriptors = (manifest?.Descriptors ?? [])
            .ToDictionary(d => (d.ObjectType, d.ObjectId));
        var remoteTombstones = (manifest?.Tombstones ?? [])
            .ToDictionary(t => (t.ObjectType, t.ObjectId));
        var allTombstones = new Dictionary<(string, string), SyncTombstoneRecord>();
        foreach (var tombstone in remoteTombstones.Values.Concat(localTombstones))
        {
            var key = (tombstone.ObjectType, tombstone.ObjectId);
            if (!allTombstones.TryGetValue(key, out var existing)
                || tombstone.DeletedHlc > existing.DeletedHlc)
            {
                allTombstones[key] = tombstone;
            }
        }

        // Expired-device判定 (M10): horizon advanced past what
        // this device has seen, and locally-synced objects are
        // absent from the manifest with no tombstone to check —
        // suspected already permanently deleted elsewhere.
        var localHorizon = long.TryParse(await _store.GetMetaAsync(
            SyncMetaKeys.TombstoneHorizon, cancellationToken).ConfigureAwait(false),
            out var parsedHorizon) ? parsedHorizon : 0;
        var remoteHorizon = manifest?.TombstoneHorizon ?? 0;
        if (remoteHorizon > localHorizon)
        {
            var suspected = localObjects.Values
                .Where(o => o.LastSyncedHash is not null
                            && !remoteDescriptors.ContainsKey((o.ObjectType, o.ObjectId))
                            && !allTombstones.ContainsKey((o.ObjectType, o.ObjectId)))
                .Select(o => (o.ObjectType, o.ObjectId)).ToList();
            // Publish-order extension: a dirty version edited
            // before the horizon advanced, where the remote
            // version has since moved, must not be stamped
            // with a fresh large seq and silently overwrite
            // the current version — ancestor lineage or not,
            // both tiers alike. It joins the expired-device
            // confirmation instead; keeping it re-uploads it
            // explicitly.
            suspected.AddRange(localObjects.Values
                .Where(o => o.Dirty
                            && o.LastSyncedHash is not null
                            && o.EditHlc <= remoteHorizon
                            && !allTombstones.ContainsKey((o.ObjectType, o.ObjectId))
                            && remoteDescriptors.TryGetValue(
                                (o.ObjectType, o.ObjectId), out var remoteWinner)
                            && !string.Equals(
                                remoteWinner.SemanticHash, o.LastSyncedHash,
                                StringComparison.Ordinal)
                            && !string.Equals(
                                remoteWinner.SemanticHash, o.SemanticHash,
                                StringComparison.Ordinal))
                .Select(o => (o.ObjectType, o.ObjectId)));
            if (suspected.Count > 0)
            {
                await _store.SetMetaAsync("pendingExpiredHorizon",
                    remoteHorizon.ToString(CultureInfo.InvariantCulture), cancellationToken)
                    .ConfigureAwait(false);
                return new SyncResult(SyncOutcome.ExpiredDevice,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false),
                    SuspectedDeleted: suspected,
                    Detail: "本机离线过久，部分对象疑似已被其他设备彻底删除，需确认后继续。");
            }
        }

        // ---- adjudication ----
        var finalDescriptors = new Dictionary<(string, string), SyncObjectDescriptor>(
            remoteDescriptors);
        var pushes = new List<LocalSyncObject>();
        var pulls = new List<SyncObjectDescriptor>();
        var alignBaselines = new List<SyncObjectDescriptor>();
        var tombstonesToApply = new List<SyncTombstoneRecord>();
        // Publish-order policy: no conflict records are ever
        // generated. Legacy records found in the manifest are
        // converted to resolvedConflicts suppression keys and
        // carried forward until every shard/manifest is clean
        // of them, so an old copy can never resurrect one.
        var existingConflicts = (manifest?.Conflicts ?? []).ToList();
        var resolvedConflicts = (manifest?.ResolvedConflicts ?? [])
            .Concat(existingConflicts.Select(c => c.Key))
            .Distinct()
            .ToList();
        // Losing version hashes GC may collect once the
        // commit lands and references are rechecked. Only
        // hashes known this round — never a directory sweep.
        var gcLoserHashes = new Dictionary<(string, string), HashSet<string>>();
        void QueueGcHash(string type, string id, string hash)
        {
            if (!gcLoserHashes.TryGetValue((type, id), out var hashes))
            {
                gcLoserHashes[(type, id)] = hashes = new HashSet<string>(StringComparer.Ordinal);
            }

            hashes.Add(hash);
        }

        foreach (var conflict in existingConflicts)
        {
            QueueGcHash(conflict.ObjectType, conflict.ObjectId, conflict.LoserHash);
        }

        foreach (var loser in shardLosers)
        {
            QueueGcHash(loser.ObjectType, loser.ObjectId, loser.SemanticHash);
        }

        // Superseded-version GC (2026-12-21 perf pass): normal
        // edits leave every previous version file on the server
        // forever (184 files for a handful of entries on the
        // user's 坚果云). Last-sync-wins never restores them, so
        // they are collectable through the same reference-
        // checked GC as conflict losers. Transitions below queue
        // each newly superseded hash; this one-time sweep queues
        // the ancestor chains current descriptors already declare
        // so the historical backlog drains too. The flag is set
        // only after a GC pass actually ran, and pending hashes
        // persist until every shard stops referencing them.
        var ancestorSweepDone = await _store.GetMetaAsync(
            "ancestorGcSweepV1", cancellationToken).ConfigureAwait(false) == "1";
        if (!ancestorSweepDone)
        {
            foreach (var descriptor in remoteDescriptors.Values
                         .Concat(shardLosers))
            {
                foreach (var ancestor in SyncMergeCore.AncestorHashes(descriptor))
                {
                    if (!string.Equals(ancestor, descriptor.SemanticHash,
                            StringComparison.Ordinal))
                    {
                        QueueGcHash(
                            descriptor.ObjectType, descriptor.ObjectId, ancestor);
                    }
                }
            }
        }

        // Publish-seq stamping state: observed maximum across
        // every candidate this round can see, plus locally
        // persisted stamps (retry reuses, never re-stamps).
        var publishStamps = await LoadPublishStampsAsync(cancellationToken)
            .ConfigureAwait(false);
        var observedMaxSeq = Math.Max(shardMaxSeq,
            remoteDescriptors.Values.Select(d => d.PublishSeq).DefaultIfEmpty(0).Max());
        observedMaxSeq = Math.Max(observedMaxSeq,
            publishStamps.Values.Select(v => v.Seq).DefaultIfEmpty(0).Max());

        async Task<LocalSyncObject> StampAsync(LocalSyncObject local)
        {
            var stampKey = local.ObjectType + "|" + local.ObjectId;
            if (publishStamps.TryGetValue(stampKey, out var stamp)
                && string.Equals(stamp.Hash, local.SemanticHash, StringComparison.Ordinal))
            {
                return local with { PublishSeq = stamp.Seq };
            }

            // Already published by this device under this hash
            // (own shard / central manifest): reuse its seq.
            if (remoteDescriptors.TryGetValue(
                    (local.ObjectType, local.ObjectId), out var published)
                && string.Equals(published.SemanticHash, local.SemanticHash,
                    StringComparison.Ordinal)
                && string.Equals(published.DeviceId, deviceId, StringComparison.Ordinal))
            {
                return local with { PublishSeq = published.PublishSeq };
            }

            var seq = ++observedMaxSeq;
            publishStamps[stampKey] = (local.SemanticHash, seq);
            await SavePublishStampsAsync(publishStamps, cancellationToken)
                .ConfigureAwait(false);
            return local with { PublishSeq = seq };
        }

        // Reconciliation for deletions around the journal: a
        // synced object whose local row is gone (and no
        // tombstone yet) is a local permanent deletion, not a
        // pull candidate — resurrecting it would undo the
        // user's delete.
        var stateSnapshots = await _store.LoadSyncStatesAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var snapshot in stateSnapshots)
        {
            var key = (snapshot.ObjectType, snapshot.ObjectId);
            if (snapshot.LastSyncedHash is not null
                && !localObjects.ContainsKey(key)
                && !allTombstones.ContainsKey(key)
                && snapshot.ObjectType is SyncObjectType.Entry
                    or SyncObjectType.Category or SyncObjectType.Directory
                    or SyncObjectType.Template)
            {
                allTombstones[key] = new SyncTombstoneRecord
                {
                    ObjectType = snapshot.ObjectType,
                    ObjectId = snapshot.ObjectId,
                    LastHash = snapshot.LastSyncedHash,
                    DeletedHlc = Math.Max(
                        HybridLogicalClock.FromWallClock(Now),
                        remoteDescriptors.TryGetValue(key, out var rd) ? rd.EditHlc : 0),
                    DeviceId = deviceId,
                };
            }
        }

        // File presence is not part of the semantic hash. Re-fetch an
        // unchanged entry when an earlier sync left a referenced file absent.
        var repairEntries = prepared.MissingAttachments
            .Where(a => a.ContentHash is not null)
            .Select(a => a.EntryId.ToString("D")).ToHashSet(StringComparer.Ordinal);
        var allKeys = localObjects.Keys
            .Union(remoteDescriptors.Keys)
            .Union(allTombstones.Keys).ToList();
        foreach (var key in allKeys)
        {
            localObjects.TryGetValue(key, out var local);
            remoteDescriptors.TryGetValue(key, out var remoteDescriptor);

            if (allTombstones.TryGetValue(key, out var tombstone))
            {
                // Terminal (S3/M9): outranks publish order. A
                // concurrent local edit is overwritten by the
                // deletion — no conflict record, no retained
                // loser file (publish-order policy).
                finalDescriptors.Remove(key);
                if (local is not null)
                {
                    tombstonesToApply.Add(tombstone);
                }

                continue;
            }

            if (local is null && remoteDescriptor is not null)
            {
                pulls.Add(remoteDescriptor);
                continue;
            }

            if (local is not null && remoteDescriptor is null)
            {
                if (local.LastSyncedHash is null)
                {
                    pushes.Add(local);
                }
                else
                {
                    // Synced before, absent remotely, no
                    // tombstone, horizon did not advance: the
                    // manifest lost a descriptor it once had.
                    // Never silently delete or re-upload.
                    throw new SyncIntegrityException(
                        $"Object {key.Item1}/{key.Item2} vanished from the manifest without a tombstone.");
                }

                continue;
            }

            if (local is null || remoteDescriptor is null)
            {
                continue;
            }

            var classification = SyncMergeCore.Classify(
                local.SemanticHash, local.LastSyncedHash, remoteDescriptor.SemanticHash);
            switch (classification)
            {
                case MergeClassification.NoChange:
                    if (local.ObjectType == SyncObjectType.Entry && repairEntries.Contains(local.ObjectId))
                    {
                        pulls.Add(remoteDescriptor);
                    }
                    else if (local.Dirty)
                    {
                        // Dirty but hash-identical to baseline:
                        // semantic suppression, align only.
                        alignBaselines.Add(remoteDescriptor);
                    }

                    break;
                case MergeClassification.FastForwardPush:
                    pushes.Add(local);
                    // The remote version is now an ancestor of
                    // the pushed one: its file is collectable
                    // once no shard references it.
                    QueueGcHash(key.Item1, key.Item2, remoteDescriptor.SemanticHash);
                    break;
                case MergeClassification.FastForwardPull:
                    pulls.Add(remoteDescriptor);
                    QueueGcHash(key.Item1, key.Item2, local.SemanticHash);
                    break;
                case MergeClassification.ConvergedBothChanged:
                    alignBaselines.Add(remoteDescriptor);
                    break;
                case MergeClassification.Conflict:
                {
                    if (SyncMergeCore.IsAncestorOf(local.SemanticHash, remoteDescriptor))
                    {
                        // Local version is an ancestor of the
                        // remote winner: a late republication
                        // must not roll back its descendant.
                        pulls.Add(remoteDescriptor);
                        QueueGcHash(key.Item1, key.Item2, local.SemanticHash);
                        break;
                    }

                    // Last-sync wins: stamping the local
                    // version now (first publish) gives it the
                    // largest seq, so it overwrites the remote
                    // version. A previously stamped/published
                    // local version reuses its seq and may lose
                    // to a later-published remote version.
                    var stamped = await StampAsync(local).ConfigureAwait(false);
                    localObjects[key] = stamped;
                    var localDescriptor = stamped.ToDescriptor();
                    var winner = SyncMergeCore.Winner(localDescriptor, remoteDescriptor);
                    if (ReferenceEquals(winner, localDescriptor))
                    {
                        pushes.Add(stamped);
                        QueueGcHash(key.Item1, key.Item2, remoteDescriptor.SemanticHash);
                    }
                    else
                    {
                        pulls.Add(remoteDescriptor);
                        finalDescriptors[key] = remoteDescriptor;
                        QueueGcHash(key.Item1, key.Item2, local.SemanticHash);
                    }

                    break;
                }
            }
        }

        // Tombstone expiry → horizon (M10, only moves forward).
        var horizon = Math.Max(localHorizon, remoteHorizon);
        var expiredTombstones = allTombstones.Values
            .Where(t => HybridLogicalClock.WallMillis(t.DeletedHlc)
                        < Now.AddDays(-90).ToUnixTimeMilliseconds())
            .ToList();
        foreach (var expired in expiredTombstones)
        {
            horizon = Math.Max(horizon, expired.DeletedHlc);
            allTombstones.Remove((expired.ObjectType, expired.ObjectId));
        }

        // Key material decision (freeze 3 / S5 carry-forward).
        var (keyMaterial, keyMaterialChanged, pendingGeneration) =
            await DecideKeyMaterialAsync(manifest, deviceId, cancellationToken)
                .ConfigureAwait(false);

        // ---- pulls (verify, then raw-apply) ----
        // Downloads run concurrently in a bounded window (the
        // request gate still caps in-flight HTTP at 4), applies
        // stay serial in PullOrder: small objects first so
        // entries find their category/book, templates before
        // the default pointer. A serial pull made first sync on
        // a new device wait one round trip per entry
        // (2026-12-21 user report).
        // P2-C: adjudication above is authoritative; the
        // snapshot cache only supplies bytes for versions the
        // merge already decided to pull (exact hash match,
        // same verification as a direct GET).
        Dictionary<(string, string), (string SemanticHash, byte[] Payload)> snapshotCache;
        using (RoundCountingWebDavClient.Scope(SyncRequestCategory.Snapshot))
        {
            snapshotCache = await TryLoadSnapshotCacheAsync(
                pulls, marker, deviceId, cancellationToken).ConfigureAwait(false);
        }
        var pulledBytes =
            new Dictionary<(string, string), (string SemanticHash, byte[] Payload)>();
        var pulled = await PullObjectsAsync(
            pulls.OrderBy(PullOrder).ToList(), snapshotCache, pulledBytes,
            cancellationToken)
            .ConfigureAwait(false);

        var tombstonesApplied = 0;
        // Tombstone applies wait until after the push phase so
        // the manifest commit lands first.

        // ---- pushes, checkpointed ----
        var remoteBlobHashes = await RemoteReferencedBlobHashesAsync(
            remoteDescriptors.Values, cancellationToken).ConfigureAwait(false);
        // Stamp every publishing version before upload; the
        // stamp is persisted first, so a crashed/retried round
        // reuses the same seq (never re-stamps larger).
        var pushDescriptors = new List<(LocalSyncObject Object, SyncObjectDescriptor Descriptor)>();
        foreach (var push in pushes)
        {
            var stamped = await StampAsync(push).ConfigureAwait(false);
            localObjects[(stamped.ObjectType, stamped.ObjectId)] = stamped;
            pushDescriptors.Add((stamped, stamped.ToDescriptor()));
        }

        // Suppression keys only need to live while some
        // manifest/shard still carries a legacy conflict copy;
        // the merged view unions every shard, so an empty
        // existing set proves no copy remains anywhere.
        var resolvedToWrite = existingConflicts.Count == 0
            ? new List<SyncResolvedConflictKey>()
            : resolvedConflicts;
        var predecessorResolved = (remote?.Manifest.ResolvedConflicts ?? [])
            .ToHashSet();
        // Own shard still pointing at a superseded/losing
        // version: force a rewrite so the loser descriptor
        // leaves the candidate set (and its file becomes
        // GC-eligible) even when this round pushes nothing.
        var ownShardStale = sharded && remote is not null
            && remote.Manifest.Descriptors.Any(d =>
                !finalDescriptors.TryGetValue((d.ObjectType, d.ObjectId), out var final)
                || !string.Equals(final.SemanticHash, d.SemanticHash,
                    StringComparison.Ordinal));
        // Retired-shard list propagation: the union read from
        // every shard is carried into the own shard's ext, so
        // the record survives any single device (including the
        // retiring one) disappearing. One rewrite per device
        // after a retirement, then stable.
        var extensionToWrite = sharded
            ? RetiredShards.WithEntries(
                manifest?.Extension ?? new Dictionary<string, JsonElement>(),
                retiredShards)
            : manifest?.Extension ?? new Dictionary<string, JsonElement>();
        var retiredListStale = sharded
            && !RetiredShards.Matches(
                remote?.Manifest.Extension
                    ?? new Dictionary<string, JsonElement>(),
                retiredShards);
        // Activity stamp (capability + lastSeen) for automatic
        // retirement: refreshed at most weekly, piggybacking a
        // write this round already makes; only an overdue stamp
        // forces a rewrite of its own, so idle rounds inside
        // the week spend nothing on heartbeats.
        var activityStale = false;
        if (sharded)
        {
            extensionToWrite = ShardActivity.WithActivityIfStale(
                extensionToWrite, Now, out activityStale);
        }

        var manifestChangedReasons = new List<string>();
        if (keyMaterialChanged) manifestChangedReasons.Add("keyMaterial");
        if (retiredListStale) manifestChangedReasons.Add("retiredList");
        if (activityStale) manifestChangedReasons.Add("activity");
        if ((remote?.Manifest.Conflicts.Count ?? 0) > 0) manifestChangedReasons.Add("legacyConflicts");
        if (!predecessorResolved.SetEquals(resolvedToWrite)) manifestChangedReasons.Add("resolved");
        if (ownShardStale) manifestChangedReasons.Add("ownShardStale");
        if (remote is not null && remote.Manifest.SchemaVersion < SyncManifest.MaxSupportedSchemaVersion)
            manifestChangedReasons.Add("schema");
        if (horizon != remoteHorizon) manifestChangedReasons.Add("horizon");
        if (expiredTombstones.Count > 0) manifestChangedReasons.Add("expiredTombstones");
        if (finalDescriptors.Count != remoteDescriptors.Count) manifestChangedReasons.Add("descriptorCount");
        if (allTombstones.Keys.Any(k => !remoteTombstones.ContainsKey(k))) manifestChangedReasons.Add("tombstones");
        if (manifest is null) manifestChangedReasons.Add("empty");
        if (sharded && remote is null) manifestChangedReasons.Add("newShard");
        var manifestChanged = manifestChangedReasons.Count > 0;
        if (RoundCountingWebDavClient.Current is { } roundCounter)
        {
            var reasonList = pushDescriptors.Count > 0
                ? new[] { "push" }.Concat(manifestChangedReasons)
                : manifestChangedReasons;
            var reasonText = string.Join(",", reasonList);
            if (!string.IsNullOrEmpty(reasonText))
            {
                roundCounter.ManifestWriteReason = reasonText;
            }
        }

        var predecessor = retiredOwnPredecessor ?? remote;
        var pushedCount = 0;
        var pushedDescriptors = new List<SyncObjectDescriptor>();
        var chunkStart = Now;
        var index = 0;
        while (index < pushDescriptors.Count)
        {
            if (!_session.IsUnlocked)
            {
                // Manual lock mid-round: stop before the commit
                // point; uploaded files are inert orphans.
                return new SyncResult(SyncOutcome.LockedPaused,
                    Pushed: pushedCount, Pulled: pulled,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false));
            }

            var chunk = new List<(LocalSyncObject Object, SyncObjectDescriptor Descriptor)>();
            // Parallel.ForEachAsync serializes MoveNext and drains its workers
            // before returning. Stop admitting objects at the checkpoint, then
            // commit the admitted prefix in its original order.
            IEnumerable<LocalSyncObject> NextUploads()
            {
                while (index < pushDescriptors.Count
                    && chunk.Count < _options.CheckpointObjectCount
                    && (chunk.Count == 0 || Now - chunkStart < _options.CheckpointInterval))
                {
                    var item = pushDescriptors[index++];
                    chunk.Add(item);
                    yield return item.Object;
                }
            }

            await Parallel.ForEachAsync(NextUploads(), new ParallelOptions
            {
                MaxDegreeOfParallelism = PushUploadWindow,
                CancellationToken = cancellationToken,
            }, async (obj, token) =>
                await UploadObjectFilesAsync(obj, remoteBlobHashes, token)
                    .ConfigureAwait(false)).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            if (!_session.IsUnlocked)
            {
                return new SyncResult(SyncOutcome.LockedPaused,
                    Pushed: pushedCount, Pulled: pulled,
                    PendingCount: await _store.PendingCountAsync(cancellationToken)
                        .ConfigureAwait(false));
            }

            foreach (var (obj, descriptor) in chunk)
            {
                finalDescriptors[(obj.ObjectType, obj.ObjectId)] = descriptor;
                pushedDescriptors.Add(descriptor);
                pushedCount++;
            }

            if (manifestChanged || chunk.Count > 0)
            {
                predecessor = await WriteManifestAsync(
                    marker, predecessor, deviceId, finalDescriptors.Values.ToList(),
                    allTombstones.Values.ToList(), [],
                    resolvedToWrite, extensionToWrite,
                    horizon, keyMaterial, cancellationToken,
                    ancestorSources: remoteDescriptors.Values.Concat(shardLosers).ToList(),
                    baselines: localObjects.ToDictionary(
                        pair => pair.Key, pair => pair.Value.LastSyncedHash),
                    predecessorMayBeAbsent: retiredOwnPredecessor is not null
                        && ReferenceEquals(predecessor, retiredOwnPredecessor),
                    predecessorVerifiedThisRound: ownShardVerifiedThisRound
                        && ReferenceEquals(predecessor, remote))
                    .ConfigureAwait(false);
                ownShardVerifiedThisRound = sharded;
                manifestChanged = false;
                await _store.MarkSyncedAsync(pushedDescriptors, cancellationToken)
                    .ConfigureAwait(false);
                pushedDescriptors.Clear();
                await FlushUploadedBytesAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (pendingGeneration is { } generation)
                {
                    await _store.SetMetaAsync(SyncMetaKeys.WrappedKeyGeneration,
                        generation.ToString(CultureInfo.InvariantCulture), cancellationToken)
                        .ConfigureAwait(false);
                    await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null,
                        cancellationToken).ConfigureAwait(false);
                    pendingGeneration = null;
                }
            }

            chunkStart = Now;
        }

        if (manifestChanged)
        {
            predecessor = await WriteManifestAsync(
                marker, predecessor, deviceId, finalDescriptors.Values.ToList(),
                allTombstones.Values.ToList(), [],
                resolvedToWrite, extensionToWrite,
                horizon, keyMaterial, cancellationToken,
                ancestorSources: remoteDescriptors.Values.Concat(shardLosers).ToList(),
                baselines: localObjects.ToDictionary(
                    pair => pair.Key, pair => pair.Value.LastSyncedHash),
                predecessorMayBeAbsent: retiredOwnPredecessor is not null
                    && ReferenceEquals(predecessor, retiredOwnPredecessor),
                predecessorVerifiedThisRound: ownShardVerifiedThisRound
                    && ReferenceEquals(predecessor, remote))
                .ConfigureAwait(false);
            if (pendingGeneration is { } generation)
            {
                await _store.SetMetaAsync(SyncMetaKeys.WrappedKeyGeneration,
                    generation.ToString(CultureInfo.InvariantCulture), cancellationToken)
                    .ConfigureAwait(false);
                await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Tombstone applies after loser files are uploaded and
        // the manifest commit landed.
        foreach (var tombstone in tombstonesToApply)
        {
            await _store.ApplyTombstoneAsync(tombstone, cancellationToken)
                .ConfigureAwait(false);
            tombstonesApplied++;
        }

        // Mirror remote tombstones locally; prune expired.
        // Legacy local conflict rows are cleared wholesale —
        // publish order never surfaces them again.
        await _store.RecordTombstonesAsync(
            allTombstones.Values.ToList(), cancellationToken).ConfigureAwait(false);
        await _store.PruneTombstonesAsync(expiredTombstones, cancellationToken)
            .ConfigureAwait(false);
        var localConflictKeys = (await _store.LoadConflictsAsync(cancellationToken)
            .ConfigureAwait(false)).Select(c => c.Key).ToList();
        if (localConflictKeys.Count > 0)
        {
            await _store.RemoveConflictsAsync(localConflictKeys, cancellationToken)
                .ConfigureAwait(false);
        }
        if (alignBaselines.Count > 0)
        {
            await _store.MarkSyncedAsync(alignBaselines, cancellationToken)
                .ConfigureAwait(false);
        }

        await _store.SetMetaAsync(SyncMetaKeys.TombstoneHorizon,
            horizon.ToString(CultureInfo.InvariantCulture), cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.LastSyncAtUtc, Now.ToString("O"),
            cancellationToken).ConfigureAwait(false);
        if (pushedCount > 0 || predecessor != remote)
        {
            await _store.SetMetaAsync("lastPushAtUtc", Now.ToString("O"), cancellationToken)
                .ConfigureAwait(false);
        }

        // ---- server GC (grace: tombstone already in the
        // pulled manifest at round start; loser files only
        // after the winning commit landed and references are
        // rechecked over the complete shard set) ----
        var gcDeleted = 0;
        var gcTombstoneObjects = remoteTombstones.Values
            .Where(t => allTombstones.ContainsKey((t.ObjectType, t.ObjectId))
                        || expiredTombstones.Any(e =>
                            e.ObjectType == t.ObjectType
                            && e.ObjectId == t.ObjectId))
            .Select(t => (t.ObjectType, t.ObjectId)).ToList();
        var pendingGc = await LoadPendingGcAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var (key, hashes) in gcLoserHashes)
        {
            if (!pendingGc.TryGetValue(key, out var pendingHashes))
            {
                pendingGc[key] = pendingHashes =
                    new HashSet<string>(StringComparer.Ordinal);
            }

            pendingHashes.UnionWith(hashes);
        }

        var gcBlobCandidates = await _store.GetGcBlobCandidatesAsync(cancellationToken)
            .ConfigureAwait(false);
        if ((gcTombstoneObjects.Count > 0 || pendingGc.Count > 0
             || gcBlobCandidates.Count > 0)
            && predecessor is not null)
        {
            await SavePendingGcAsync(pendingGc, cancellationToken)
                .ConfigureAwait(false);
            // Reference recheck throttle (2026-12-22 budget
            // pass): pending hashes pinned by an orphan shard
            // otherwise force a full shard-set re-read on EVERY
            // round, including idle foreground rounds. A round
            // that pushed/pulled/applied tombstones may have
            // dropped references, so it rechecks now; a round
            // that moved nothing rechecks at most once per
            // interval — manual rounds included, since a user
            // tapping sync repeatedly must not turn the recheck
            // (plus a fresh GC request batch) into per-tap spend
            // when nothing changed. The pending set is already
            // persisted above, so skipping loses nothing.
            var lastGcRecheck = ParseMetaTime(await _store.GetMetaAsync(
                "gcReferenceRecheckAtUtc", cancellationToken)
                .ConfigureAwait(false));
            var roundMovedData = pushedCount > 0 || pulled > 0
                || tombstonesApplied > 0 || predecessor != remote;
            // Defer superseded-version GC out of edit/close
            // hot paths (2026-12-24 perf pass): pending hashes
            // are already persisted above, so an EditorExit /
            // DebouncedEdit / AppClose round never re-reads
            // every shard just to delete an old version file.
            // Manual, AppOpen, Foreground, and UnlockResume
            // rounds drain GC on the normal interval (or
            // immediately when tombstones were applied, when
            // Manual moved data, or when GcReferenceRecheckInterval
            // is zero in tests).
            var allowGcForTrigger = trigger is SyncTrigger.Manual
                or SyncTrigger.AppOpen or SyncTrigger.Foreground
                or SyncTrigger.UnlockResume;
            var gcDue = allowGcForTrigger
                && (lastGcRecheck is null
                    || Now - lastGcRecheck.Value >= _options.GcReferenceRecheckInterval
                    || tombstonesApplied > 0
                    || (trigger == SyncTrigger.Manual && roundMovedData));
            if (gcDue)
            {
                using (RoundCountingWebDavClient.Scope(SyncRequestCategory.Gc))
                {
                    (gcDeleted, pendingGc) = await GarbageCollectAsync(
                        gcTombstoneObjects, pendingGc, predecessor, marker, deviceId,
                        roundShardIds, cancellationToken).ConfigureAwait(false);
                }
                await SavePendingGcAsync(pendingGc, cancellationToken)
                    .ConfigureAwait(false);
                await _store.SetMetaAsync("gcReferenceRecheckAtUtc",
                    Now.ToString("O"), cancellationToken).ConfigureAwait(false);
                if (!ancestorSweepDone)
                {
                    await _store.SetMetaAsync("ancestorGcSweepV1", "1", cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        // P2-C generation: after the authoritative round has
        // fully landed (commit, tombstones, GC). Best-effort
        // cache maintenance; never changes the outcome.
        // Skip on AppClose so shutting down never uploads a
        // full snapshot pack.
        if (trigger != SyncTrigger.AppClose)
        {
            using (RoundCountingWebDavClient.Scope(SyncRequestCategory.Snapshot))
            {
                await MaybeGenerateSnapshotAsync(
                    finalDescriptors, localObjects, pulledBytes, marker, deviceId,
                    pushedCount + pulled + tombstonesApplied, pulled, pushedCount, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        _lastShardRound = shardSnapshot;
        var pending = await _store.PendingCountAsync(cancellationToken).ConfigureAwait(false);
        var outcome = pushedCount == 0 && pulled == 0 && tombstonesApplied == 0
                      && predecessor == remote
            ? SyncOutcome.NoChange
            : SyncOutcome.Completed;
        return new SyncResult(outcome,
            Pushed: pushedCount, Pulled: pulled,
            TombstonesApplied: tombstonesApplied, GcDeleted: gcDeleted,
            PendingCount: pending);
    }

    private static int PullOrder(SyncObjectDescriptor descriptor) => descriptor.ObjectType switch
    {
        SyncObjectType.Book => 0,
        SyncObjectType.Category => 1,
        SyncObjectType.Directory => 1,
        SyncObjectType.Template => 2,
        SyncObjectType.Entry => 3,
        _ => 4, // settings, incl. default-template pointer last
    };

    private ManifestAcceptance ValidateManifest(
        SyncManifest manifest, byte[] fileBytes, ManifestWatermark? watermark)
    {
        // HMAC verification needs the sync key; the session
        // exposes manifest HMAC computation, so verify by
        // recomputing over the canonical form.
        if (manifest.ManifestRevision < 1
            || (manifest.ManifestRevision > 1 && string.IsNullOrEmpty(manifest.PrevManifestHash))
            || (manifest.ManifestRevision == 1 && manifest.PrevManifestHash is not null)
            || string.IsNullOrEmpty(manifest.LibraryId)
            || manifest.Mode is not (SyncMode.Central or SyncMode.Sharded))
        {
            return ManifestAcceptance.RejectedMalformed;
        }

        var expected = _session.ComputeSyncManifestHmac(
            SyncManifestCodec.CanonicalBytesForHmac(manifest));
        if (string.IsNullOrEmpty(manifest.Hmac)
            || !string.Equals(expected, manifest.Hmac, StringComparison.Ordinal))
        {
            return ManifestAcceptance.RejectedHmacMismatch;
        }

        if (!SyncManifest.SupportsSchema(manifest.SchemaVersion))
        {
            return ManifestAcceptance.AcceptedReadOnlyUnknownSchema;
        }

        if (watermark is not null)
        {
            if (manifest.ManifestRevision < watermark.Revision)
            {
                return ManifestAcceptance.RejectedRollback;
            }

            if (manifest.ManifestRevision == watermark.Revision
                && !string.Equals(SyncKeyDerivation.Sha256Hex(fileBytes),
                    watermark.FileSha256Hex, StringComparison.Ordinal))
            {
                return ManifestAcceptance.RejectedRollback;
            }

            if (manifest.ManifestRevision == watermark.Revision + 1
                && !string.Equals(manifest.PrevManifestHash, watermark.FileSha256Hex,
                    StringComparison.Ordinal))
            {
                return ManifestAcceptance.RejectedChainMismatch;
            }
        }

        return ManifestAcceptance.Accepted;
    }

    private async Task<RemoteManifest> WriteManifestAsync(
        SyncLibraryMarker marker, RemoteManifest? predecessor, string deviceId,
        List<SyncObjectDescriptor> descriptors, List<SyncTombstoneRecord> tombstones,
        List<SyncConflictRecord> conflicts, List<SyncResolvedConflictKey> resolved,
        Dictionary<string, JsonElement> extension, long horizon,
        SyncKeyMaterial? keyMaterial, CancellationToken cancellationToken,
        IReadOnlyList<SyncObjectDescriptor>? ancestorSources = null,
        IReadOnlyDictionary<(string, string), string?>? baselines = null,
        bool predecessorMayBeAbsent = false,
        bool predecessorVerifiedThisRound = false)
    {
        var sharded = marker.Mode == SyncMode.Sharded;
        // Ancestor chain stamps in BOTH tiers (central winners
        // otherwise carry only a one-hop parentHash and a
        // two-hop ancestor could roll them back), but only on
        // descriptors this device authored — carried-forward
        // winners from other devices stay verbatim.
        descriptors = descriptors
            .Where(d => !sharded
                        || string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal))
            .Select(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)
                ? StampAncestorChain(d, predecessor, ancestorSources, baselines)
                : d)
            .ToList();
        var next = new SyncManifest
        {
            SchemaVersion = SyncManifest.MaxSupportedSchemaVersion,
            LibraryId = marker.LibraryId,
            Mode = marker.Mode,
            // Sharded (S4): the shard carries only this
            // device's authored descriptors/tombstones —
            // republishing another device's pointers would
            // resurrect them after their author supersedes or
            // deletes them. Conflicts/resolved/keyMaterial/
            // horizon are library-level carry-forward copies
            // that merge by union/max/total order on read, so
            // writing the merged set is safe and keeps them
            // alive if the detecting device never returns.
            ShardDeviceId = sharded ? deviceId : null,
            Retired = sharded && (predecessor?.Manifest.Retired ?? false),
            KeyFingerprint = marker.KeyFingerprint,
            ManifestRevision = (predecessor?.Manifest.ManifestRevision ?? 0) + 1,
            PrevManifestHash = predecessor?.FileSha256Hex,
            TombstoneHorizon = horizon,
            KeyMaterial = keyMaterial,
            Descriptors = descriptors,
            Tombstones = sharded
                ? tombstones.Where(t => string.Equals(
                    t.DeviceId, deviceId, StringComparison.Ordinal)).ToList()
                : tombstones,
            Conflicts = conflicts,
            ResolvedConflicts = resolved,
            Extension = extension,
        };
        next = next with
        {
            Hmac = _session.ComputeSyncManifestHmac(
                SyncManifestCodec.CanonicalBytesForHmac(next)),
        };
        var written = sharded
            ? await _shardedTransport.WriteOwnShardAsync(
                next, predecessor, deviceId, cancellationToken,
                predecessorMayBeAbsent, predecessorVerifiedThisRound).ConfigureAwait(false)
            : await _transport.WriteAsync(next, predecessor, cancellationToken)
                .ConfigureAwait(false);
        AddUploadedBytes(written.FileBytes.Length);
        if (sharded)
        {
            await SaveShardWatermarkAsync(
                marker.LibraryId, deviceId,
                new ManifestWatermark(
                    written.Manifest.ManifestRevision, written.FileSha256Hex),
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await SaveWatermarkAsync(
                new ManifestWatermark(written.Manifest.ManifestRevision, written.FileSha256Hex),
                cancellationToken).ConfigureAwait(false);
        }

        return written;
    }

    /// <summary>
    /// Stamps the ancestor hash chain into a shard descriptor's
    /// extension bag (S4 supplement): baseline, parent hash and
    /// the previous own-shard descriptor, plus every chain
    /// those versions declared. Without it, an ancestor whose
    /// intermediate versions have left the candidate set reads
    /// as a concurrent conflict loser to other devices.
    /// Bounded to the 128 most recent ancestors.
    /// </summary>
    private static SyncObjectDescriptor StampAncestorChain(
        SyncObjectDescriptor descriptor,
        RemoteManifest? predecessor,
        IReadOnlyList<SyncObjectDescriptor>? ancestorSources,
        IReadOnlyDictionary<(string, string), string?>? baselines)
    {
        var key = (descriptor.ObjectType, descriptor.ObjectId);
        var byHash = new Dictionary<string, SyncObjectDescriptor>(StringComparer.Ordinal);
        foreach (var source in ancestorSources ?? [])
        {
            if (source.ObjectType == descriptor.ObjectType
                && source.ObjectId == descriptor.ObjectId)
            {
                byHash[source.SemanticHash] = source;
            }
        }

        var previousOwn = predecessor?.Manifest.Descriptors.FirstOrDefault(d =>
            d.ObjectType == descriptor.ObjectType && d.ObjectId == descriptor.ObjectId);
        if (previousOwn is not null)
        {
            byHash[previousOwn.SemanticHash] = previousOwn;
        }

        var chain = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { descriptor.SemanticHash };
        void Add(string? hash)
        {
            if (hash is not null && seen.Add(hash))
            {
                chain.Add(hash);
            }
        }

        void AddWithChain(string? hash)
        {
            Add(hash);
            if (hash is not null && byHash.TryGetValue(hash, out var source))
            {
                Add(source.ParentHash);
                foreach (var ancestor in SyncMergeCore.AncestorHashes(source))
                {
                    Add(ancestor);
                }
            }
        }

        AddWithChain(baselines?.GetValueOrDefault(key));
        AddWithChain(descriptor.ParentHash);
        if (previousOwn is not null
            && !string.Equals(previousOwn.SemanticHash, descriptor.SemanticHash,
                StringComparison.Ordinal))
        {
            AddWithChain(previousOwn.SemanticHash);
        }

        foreach (var ancestor in SyncMergeCore.AncestorHashes(descriptor))
        {
            Add(ancestor);
        }

        if (chain.Count == 0)
        {
            return descriptor;
        }

        var extension = descriptor.ExtensionData is null
            ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            : new Dictionary<string, JsonElement>(
                descriptor.ExtensionData, StringComparer.Ordinal);
        extension[SyncMergeCore.AncestorChainExtensionKey] =
            JsonSerializer.SerializeToElement(
                chain.Take(128).ToList(), SyncJsonContext.Default.ListString);
        return descriptor with { ExtensionData = extension };
    }

    private async Task<(SyncKeyMaterial? Material, bool Changed, long? PendingGeneration)>
        DecideKeyMaterialAsync(
            SyncManifest? manifest, string deviceId, CancellationToken cancellationToken)
    {
        var remoteMaterial = manifest?.KeyMaterial;
        var localGeneration = long.TryParse(await _store.GetMetaAsync(
            SyncMetaKeys.WrappedKeyGeneration, cancellationToken).ConfigureAwait(false),
            out var parsed) ? parsed : 0;
        var dirty = await _store.GetMetaAsync(SyncMetaKeys.KeyMaterialDirty, cancellationToken)
            .ConfigureAwait(false) == "1";
        var baseGeneration = long.TryParse(await _store.GetMetaAsync(
            SyncMetaKeys.KeyMaterialBaseGeneration, cancellationToken).ConfigureAwait(false),
            out var parsedBase) ? parsedBase : localGeneration;

        if (remoteMaterial is null)
        {
            var generation = Math.Max(localGeneration, 1);
            var material = await _store.GetLocalKeyMaterialAsync(
                deviceId, generation, cancellationToken).ConfigureAwait(false);
            return (material, material is not null, generation);
        }

        if (dirty && remoteMaterial.WrappedKeyGeneration <= baseGeneration)
        {
            // This device changed the password: increment and
            // upload the new material (freeze 3).
            var generation = remoteMaterial.WrappedKeyGeneration + 1;
            var material = await _store.GetLocalKeyMaterialAsync(
                deviceId, generation, cancellationToken).ConfigureAwait(false);
            return (material, true, generation);
        }

        if (dirty && remoteMaterial.WrappedKeyGeneration > baseGeneration)
        {
            // Concurrent password changes: same-generation
            // total order decides which material is carried;
            // the loser is flagged, never auto-adjudicated
            // into use (freeze 3).
            var localMaterial = await _store.GetLocalKeyMaterialAsync(
                deviceId, remoteMaterial.WrappedKeyGeneration, cancellationToken)
                .ConfigureAwait(false);
            if (localMaterial is not null
                && SyncMergeCore.CompareKeyMaterial(localMaterial, remoteMaterial) > 0)
            {
                return (localMaterial, true, remoteMaterial.WrappedKeyGeneration);
            }

            await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialConflict, "1",
                cancellationToken).ConfigureAwait(false);
            await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null,
                cancellationToken).ConfigureAwait(false);
            return (remoteMaterial, false, null);
        }

        if (remoteMaterial.WrappedKeyGeneration > localGeneration)
        {
            // Same wrapping material at a higher generation
            // (backup restore / same-key merge): this device
            // already holds the current password material, so
            // align the generation silently instead of prompting
            // for a password it already has.
            var localMaterial = await _store.GetLocalKeyMaterialAsync(
                deviceId, remoteMaterial.WrappedKeyGeneration, cancellationToken)
                .ConfigureAwait(false);
            if (localMaterial is not null
                && string.Equals(localMaterial.WrappedDiaryKey,
                    remoteMaterial.WrappedDiaryKey, StringComparison.Ordinal)
                && string.Equals(localMaterial.VerificationBlob,
                    remoteMaterial.VerificationBlob, StringComparison.Ordinal)
                && string.Equals(localMaterial.KdfParameters,
                    remoteMaterial.KdfParameters, StringComparison.Ordinal))
            {
                await _store.SetMetaAsync(SyncMetaKeys.WrappedKeyGeneration,
                    remoteMaterial.WrappedKeyGeneration.ToString(
                        CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
                await _store.SetMetaAsync(
                    SyncMetaKeys.PasswordChangedElsewhere, null, cancellationToken)
                    .ConfigureAwait(false);
                return (remoteMaterial, false, null);
            }

            // Password changed elsewhere: carry the newer
            // material forward verbatim (S5), never push the
            // old one back; local meta keeps working (same
            // Diary Key) until the user verifies the new
            // password in B3.
            await _store.SetMetaAsync(SyncMetaKeys.RemoteKeyGenerationSeen,
                remoteMaterial.WrappedKeyGeneration.ToString(CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            await _store.SetMetaAsync(SyncMetaKeys.PasswordChangedElsewhere, "1",
                cancellationToken).ConfigureAwait(false);
            return (remoteMaterial, false, null);
        }

        if (remoteMaterial.WrappedKeyGeneration == localGeneration && localGeneration > 0)
        {
            var localMaterial = await _store.GetLocalKeyMaterialAsync(
                deviceId, localGeneration, cancellationToken).ConfigureAwait(false);
            if (localMaterial is not null
                && !string.Equals(
                    SyncMergeCore.MaterialHash(localMaterial),
                    SyncMergeCore.MaterialHash(remoteMaterial),
                    StringComparison.Ordinal)
                && !string.Equals(localMaterial.ChangedByDeviceId, deviceId,
                    StringComparison.Ordinal))
            {
                // Same generation, different material, not ours:
                // carry the total-order winner, flag conflict.
                var winner = SyncMergeCore.CompareKeyMaterial(localMaterial, remoteMaterial) > 0
                    ? localMaterial
                    : remoteMaterial;
                await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialConflict, "1",
                    cancellationToken).ConfigureAwait(false);
                return (winner, !ReferenceEquals(winner, remoteMaterial), null);
            }
        }

        return (remoteMaterial, false, null);
    }

    // ---- transfer helpers ----

    private async Task EnsureCollectionAsync(string path, CancellationToken cancellationToken)
    {
        // Serialised: parallel uploads share parent collections,
        // and a second uploader must not PUT into a directory
        // whose MKCOL is still in flight.
        await _ensureCollectionLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_ensuredCollections.Add(path))
            {
                try
                {
                    await _client.CreateCollectionAsync(path, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch
                {
                    _ensuredCollections.Remove(path);
                    throw;
                }
            }
        }
        finally
        {
            _ensureCollectionLock.Release();
        }
    }

    private async Task UploadObjectFilesAsync(
        LocalSyncObject obj, HashSet<string> remoteBlobHashes,
        CancellationToken cancellationToken)
    {
        // Order (freeze 2): attachment ciphertext objects →
        // version file → manifest commit point. Create-only PUTs
        // are idempotent; a 412 means the object (random id,
        // stable per attachment) already exists. Stage 2: the
        // bytes are the SGATT ciphertext verbatim under a random
        // object id — never plaintext, never hash-named.
        foreach (var attachmentObject in obj.AttachmentObjects)
        {
            var objectId = attachmentObject.ObjectId;
            lock (remoteBlobHashes)
            {
                // Claim before uploading: parallel windows must
                // not double-PUT a shared object. If this upload
                // fails the whole round aborts before the
                // manifest commit, so a skipped waiter can never
                // publish a reference to a missing object.
                if (!remoteBlobHashes.Add(objectId))
                {
                    continue; // already known on the server
                }
            }

            var blob = await _store.ReadAttachmentBlobAsync(objectId, cancellationToken)
                .ConfigureAwait(false);
            if (blob is null)
            {
                throw new SyncIntegrityException(
                    "本地附件密文在上传前丢失或损坏，已停止同步（不会以明文上传）。");
            }

            await EnsureCollectionAsync(SyncLayout.AttachmentsDirectory, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                using (RoundCountingWebDavClient.Scope(SyncRequestCategory.Attachment))
                {
                    await _client.PutAsync(SyncLayout.AttachmentPath(objectId), blob,
                        WebDavWriteCondition.CreateOnly, "application/octet-stream",
                        cancellationToken).ConfigureAwait(false);
                }
                AddUploadedBytes(blob.Length);
            }
            catch (WebDavSyncException ex) when (
                ex.Kind == WebDavErrorKind.PreconditionFailed)
            {
                // Already present (same stable object id).
            }

            await RememberBlobAsync(objectId, cancellationToken).ConfigureAwait(false);

            // The encrypted replacement is on the server; queue
            // the pre-stage-2 plaintext object (named by content
            // hash) for deletion. GC runs only after the manifest
            // commit in this round, and the candidate persists
            // across a crash so a later round retries. Deletion
            // clears the server's current copy; recycle-bin /
            // history residue is disclosed, never promised away.
            if (attachmentObject.LegacyContentHash is { } legacyHash)
            {
                await _store.QueueGcBlobCandidatesAsync(
                    ["legacy:" + legacyHash], cancellationToken).ConfigureAwait(false);
            }
        }

        if (obj.VersionFileBytes is { } bytes
            && obj.ObjectType is SyncObjectType.Entry or SyncObjectType.Template)
        {
            // Per-entry assertion (M4): payload encryption must
            // be aes-256-gcm; alg:"none" is refused on push.
            AssertPayloadEncrypted(obj.ObjectType, bytes);
            var id = Guid.Parse(obj.ObjectId);
            var directory = obj.ObjectType == SyncObjectType.Entry
                ? $"{SyncLayout.EntriesDirectory}/{id:D}"
                : $"{SyncLayout.TemplatesDirectory}/{id:D}";
            var parentDirectory = obj.ObjectType == SyncObjectType.Entry
                ? SyncLayout.EntriesDirectory
                : SyncLayout.TemplatesDirectory;
            var path = obj.ObjectType == SyncObjectType.Entry
                ? SyncLayout.EntryVersionPath(id, obj.SemanticHash)
                : SyncLayout.TemplateVersionPath(id, obj.SemanticHash);
            // Editing an already-synced object: its remote
            // directory almost certainly exists, so try PUT
            // directly and only run MKCOLs on 404 (saves up to
            // 3 MKCOL requests on the first edit after restart).
            var ensuredFirst = obj.LastSyncedHash is null;
            if (ensuredFirst)
            {
                await EnsureCollectionAsync(SyncLayout.Root, cancellationToken)
                    .ConfigureAwait(false);
                await EnsureCollectionAsync(parentDirectory, cancellationToken)
                    .ConfigureAwait(false);
                await EnsureCollectionAsync(directory, cancellationToken)
                    .ConfigureAwait(false);
            }

            try
            {
                using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ObjectUpload))
                {
                    await _client.PutAsync(path, bytes, WebDavWriteCondition.CreateOnly,
                        "application/json", cancellationToken).ConfigureAwait(false);
                }
                AddUploadedBytes(bytes.Length);
            }
            catch (WebDavSyncException ex) when (
                ex.Kind == WebDavErrorKind.NotFound && !ensuredFirst)
            {
                await EnsureCollectionAsync(SyncLayout.Root, cancellationToken)
                    .ConfigureAwait(false);
                await EnsureCollectionAsync(parentDirectory, cancellationToken)
                    .ConfigureAwait(false);
                await EnsureCollectionAsync(directory, cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ObjectUpload))
                    {
                        await _client.PutAsync(path, bytes, WebDavWriteCondition.CreateOnly,
                            "application/json", cancellationToken).ConfigureAwait(false);
                    }
                    AddUploadedBytes(bytes.Length);
                }
                catch (WebDavSyncException retryEx) when (
                    retryEx.Kind == WebDavErrorKind.PreconditionFailed)
                {
                    // Same version already uploaded (idempotent).
                }
            }
            catch (WebDavSyncException ex) when (
                ex.Kind == WebDavErrorKind.PreconditionFailed)
            {
                // Same version already uploaded (idempotent).
            }
        }
    }

    private static void AssertPayloadEncrypted(string objectType, byte[] bytes)
    {
        var info = objectType == SyncObjectType.Entry
            ? JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.SyncEntryPayload)
                ?.Encryption
            : JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.SyncTemplatePayload)
                ?.Encryption;
        if (!SyncPayloadCrypto.IsAcceptable(info))
        {
            throw new SyncIntegrityException(
                "Refusing to push a non-encrypted payload (alg:\"none\" is refused).");
        }

        if (objectType == SyncObjectType.Entry)
        {
            var payload = JsonSerializer.Deserialize(
                bytes, SyncJsonContext.Default.SyncEntryPayload);
            if (payload is null || payload.Attachments is null
                || payload.Attachments.Any(a => a is null
                    || string.IsNullOrWhiteSpace(a.Obj)
                    || string.IsNullOrWhiteSpace(a.Enc)))
            {
                throw new SyncIntegrityException(
                    "Refusing to push an entry whose attachment metadata is not encrypted.");
            }
        }
    }

    /// <summary>Download window for pulls; the request gate caps HTTP below this.</summary>
    private const int PullDownloadWindow = 4;

    /// <summary>Upload window for pushes; the request gate caps HTTP below this.</summary>
    private const int PushUploadWindow = 4;

    private sealed record DownloadedPull(
        SyncObjectDescriptor Descriptor,
        byte[]? VersionBytes,
        Dictionary<string, byte[]> Blobs,
        List<string> DownloadedBlobHashes)
    {
        public long Size => (VersionBytes?.LongLength ?? 0) + Blobs.Values.Sum(b => b.LongLength);
    }

    // No reliable sizes before GET. Bound speculative retention separately
    // from the four active downloads. Already started responses can exceed
    // the byte threshold, but never wait for space to deliver the head.
    private const long PullBufferBytes = 8 * 1024 * 1024;

    private async Task<int> PullObjectsAsync(
        List<SyncObjectDescriptor> ordered,
        IReadOnlyDictionary<(string, string), (string SemanticHash, byte[] Payload)> snapshotCache,
        Dictionary<(string, string), (string SemanticHash, byte[] Payload)> pulledBytes,
        CancellationToken cancellationToken)
    {
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var active = new Dictionary<int, Task<DownloadedPull>>();
        var ready = new Dictionary<int, DownloadedPull>();
        var next = 0;
        var pulled = 0;
        var waiting = new List<Task<DownloadedPull>>(PullDownloadWindow);
        long buffered = 0;
        try
        {
            while (pulled < ordered.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                waiting.Clear();
                var blocked = false;
                foreach (var (index, task) in active.ToArray())
                {
                    if (!task.IsCompleted)
                    {
                        waiting.Add(task);
                        continue;
                    }
                    var result = await task.ConfigureAwait(false);
                    // Large out-of-order responses keep their original slot.
                    // The next apply is always allowed to bypass this cap.
                    if (index != pulled && result.Size > PullBufferBytes - buffered)
                    {
                        blocked = true;
                        continue;
                    }
                    active.Remove(index);
                    ready.Add(index, result);
                    buffered += result.Size;
                }

                while (!blocked && next < ordered.Count && active.Count < PullDownloadWindow
                    && next - pulled < 2 * PullDownloadWindow && buffered < PullBufferBytes)
                {
                    var task = DownloadPullAsync(ordered[next], snapshotCache, window.Token);
                    active.Add(next, task);
                    waiting.Add(task);
                    next++;
                }

                if (!ready.Remove(pulled, out var item))
                {
                    // Exclude parked completions to avoid spinning. The head
                    // is either ready above or already admitted in waiting.
                    await Task.WhenAny(waiting).ConfigureAwait(false);
                    continue;
                }

                foreach (var hash in item.DownloadedBlobHashes)
                {
                    await RememberBlobAsync(hash, cancellationToken).ConfigureAwait(false);
                }

                if (item.VersionBytes is { } pulledVersionBytes)
                {
                    pulledBytes[(item.Descriptor.ObjectType, item.Descriptor.ObjectId)] =
                        (item.Descriptor.SemanticHash, pulledVersionBytes);
                }

                await _store.ApplyRemoteObjectAsync(
                    item.Descriptor, item.VersionBytes, item.Blobs, _session, cancellationToken)
                    .ConfigureAwait(false);
                buffered -= item.Size;
                pulled++;
            }
            return pulled;
        }
        catch
        {
            window.Cancel();
            try { await Task.WhenAll(active.Values).ConfigureAwait(false); }
            catch { /* Preserve the original transfer, bookkeeping or apply failure. */ }
            throw;
        }
    }

    private async Task<DownloadedPull> DownloadPullAsync(
        SyncObjectDescriptor descriptor,
        IReadOnlyDictionary<(string, string), (string SemanticHash, byte[] Payload)> snapshotCache,
        CancellationToken cancellationToken)
    {
        byte[]? versionBytes = null;
        var blobs = new System.Collections.Concurrent.ConcurrentDictionary<string, byte[]>(
            StringComparer.Ordinal);
        var downloadedBlobHashes =
            new System.Collections.Concurrent.ConcurrentBag<string>();
        if (descriptor.ObjectType is SyncObjectType.Entry or SyncObjectType.Template)
        {
            var id = Guid.Parse(descriptor.ObjectId);
            var path = descriptor.ObjectType == SyncObjectType.Entry
                ? SyncLayout.EntryVersionPath(id, descriptor.SemanticHash)
                : SyncLayout.TemplateVersionPath(id, descriptor.SemanticHash);
            List<(string ObjectId, SyncAttachmentMetadata Metadata)>? attachmentObjects = null;
            if (snapshotCache.TryGetValue(
                    (descriptor.ObjectType, descriptor.ObjectId), out var cached)
                && string.Equals(cached.SemanticHash, descriptor.SemanticHash,
                    StringComparison.Ordinal))
            {
                try
                {
                    attachmentObjects = VerifyDownloadedPayload(descriptor, cached.Payload);
                    versionBytes = cached.Payload;
                }
                catch (SyncIntegrityException)
                {
                    // Corrupt cache entry: fall through to the
                    // authoritative version file, whose own
                    // verification below still decides.
                    attachmentObjects = null;
                    versionBytes = null;
                }
            }

            if (attachmentObjects is null)
            {
                WebDavGetResult downloaded;
                using (RoundCountingWebDavClient.Scope(SyncRequestCategory.ObjectDownload))
                {
                    downloaded = await _client.GetAsync(path, cancellationToken)
                        .ConfigureAwait(false);
                }
                versionBytes = downloaded.Content;
                attachmentObjects = VerifyDownloadedPayload(descriptor, versionBytes);
            }
            await Parallel.ForEachAsync(
                attachmentObjects,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = PullDownloadWindow,
                    CancellationToken = cancellationToken,
                },
                async (attachmentObject, token) =>
                {
                    var objectId = attachmentObject.ObjectId;
                    // A verified local ciphertext copy needs no
                    // network transfer; each entry still lands the
                    // bytes at its own stored path on apply.
                    var localBlob = await _store.ReadAttachmentBlobAsync(objectId, token)
                        .ConfigureAwait(false);
                    if (localBlob is not null)
                    {
                        try
                        {
                            await SyncAttachmentMetadataCodec.VerifyCiphertextAsync(
                                _session, id, attachmentObject.Metadata, localBlob, token)
                                .ConfigureAwait(false);
                            blobs[objectId] = localBlob;
                            return;
                        }
                        catch (Attachments.AttachmentDecryptionException)
                        {
                            // Local copy damaged / metadata diverged:
                            // fall through to the server object,
                            // whose own verification still decides.
                        }
                    }

                    try
                    {
                        WebDavGetResult blob;
                        using (RoundCountingWebDavClient.Scope(SyncRequestCategory.Attachment))
                        {
                            blob = await _client.GetAsync(
                                SyncLayout.AttachmentPath(objectId), token)
                                .ConfigureAwait(false);
                        }
                        // Ciphertext is verified against the
                        // encrypted metadata (DEK unwrap, decrypt,
                        // plaintext hash) before anything applies;
                        // a plaintext object here is refused.
                        try
                        {
                            await SyncAttachmentMetadataCodec.VerifyCiphertextAsync(
                                _session, id, attachmentObject.Metadata, blob.Content, token)
                                .ConfigureAwait(false);
                        }
                        catch (Attachments.AttachmentDecryptionException ex)
                        {
                            throw new SyncIntegrityException(
                                "附件密文校验失败（已损坏或被篡改），已停止同步。", ex);
                        }

                        blobs[objectId] = blob.Content;
                        downloadedBlobHashes.Add(objectId);
                    }
                    catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                    {
                        // VerifyDownloadedPayload already excluded source-marked missing files.
                        throw new SyncIntegrityException("WebDAV 上缺少笔记引用的附件，请恢复附件后重试。");
                    }
                }).ConfigureAwait(false);
        }
        else
        {
            VerifySmallPayload(descriptor);
        }

        return new DownloadedPull(
            descriptor, versionBytes,
            new Dictionary<string, byte[]>(blobs, StringComparer.Ordinal),
            downloadedBlobHashes.ToList());
    }

    /// <summary>
    /// Verifies a downloaded version file against its
    /// descriptor semantic hash (decrypt body and attachment
    /// metadata, recompute canonical hash) and returns the
    /// referenced attachment objects to download. Tampering
    /// stops sync before anything applies.
    /// </summary>
    private List<(string ObjectId, SyncAttachmentMetadata Metadata)> VerifyDownloadedPayload(
        SyncObjectDescriptor descriptor, byte[] bytes)
    {
        try
        {
            return ParseAndVerifyPayload(descriptor, bytes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException
                                   or OverflowException
                                   or Attachments.AttachmentDecryptionException)
        {
            // Cached bytes can be retried against the source. Malformed source bytes
            // stop the round without exposing any payload in the diagnostic.
            throw new SyncIntegrityException(
                "Invalid diary version payload or attachment metadata; stopping sync.", ex);
        }
    }

    private List<(string ObjectId, SyncAttachmentMetadata Metadata)> ParseAndVerifyPayload(SyncObjectDescriptor descriptor, byte[] bytes)
    {
        if (descriptor.ObjectType == SyncObjectType.Entry)
        {
            var payload = JsonSerializer.Deserialize(
                    bytes, SyncJsonContext.Default.SyncEntryPayload)
                ?? throw new SyncIntegrityException("Entry payload is empty.");
            if (!SyncPayloadCrypto.IsAcceptable(payload.Encryption))
            {
                throw new SyncIntegrityException(
                    "Refusing a non-encrypted entry payload (alg:\"none\").");
            }

            if (payload.Attachments is null || payload.Attachments.Any(a => a is null)
                || payload.Tags is null || payload.Tags.Any(t => t is null)
                || payload.ContentEnvelope is null || payload.Title is null)
                throw new SyncIntegrityException("Invalid entry payload fields.");

            var entryId = Guid.Parse(payload.Id);
            string plaintext;
            try
            {
                plaintext = _session.DecryptContent(entryId, payload.ContentEnvelope);
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                       or FormatException)
            {
                throw new SyncIntegrityException(
                    "Entry payload failed decryption; stopping sync.");
            }

            // Decrypt every attachment metadata envelope first:
            // a missing/tampered envelope stops sync explicitly,
            // and the canonical hash is computed over the
            // decrypted metadata (never the wire reference).
            var decoded = payload.Attachments
                .Select(reference => (
                    Reference: reference,
                    Metadata: SyncAttachmentMetadataCodec.Decode(
                        _session, entryId, reference)))
                .ToList();

            var hash = _session.ComputeSyncSemanticHash(
                SyncKeyDerivation.EntryLabel,
                SyncCanonicalPayloads.Entry(
                    entryId, Guid.Parse(payload.BookId), payload.Title,
                    Enum.Parse<EntryEditorMode>(payload.EditorMode),
                    DateOnly.Parse(payload.DiaryDate, CultureInfo.InvariantCulture),
                    SyncCanonicalPayloads.ParseTimestamp(payload.CreatedAt),
                    payload.CategoryId is null ? null : Guid.Parse(payload.CategoryId),
                    payload.Mood, payload.Weather, payload.IsPinned, payload.IsFavorite,
                    payload.DeletedAt is null
                        ? null
                        : SyncCanonicalPayloads.ParseTimestamp(payload.DeletedAt),
                    payload.Tags, decoded.Select(d => d.Metadata), plaintext,
                    Guid.TryParse(payload.DirectoryId, out var payloadDirectory)
                        ? payloadDirectory
                        : null,
                    payload.Source));
            if (!string.Equals(hash, descriptor.SemanticHash, StringComparison.Ordinal))
            {
                throw new SyncIntegrityException(
                    "Entry payload semantic hash mismatch; stopping sync.");
            }

            return decoded
                .Where(d => !d.Reference.Missing)
                .Select(d => (d.Reference.Obj!, d.Metadata))
                .DistinctBy(d => d.Item1, StringComparer.Ordinal).ToList();
        }

        var template = JsonSerializer.Deserialize(
                bytes, SyncJsonContext.Default.SyncTemplatePayload)
            ?? throw new SyncIntegrityException("Template payload is empty.");
        if (!SyncPayloadCrypto.IsAcceptable(template.Encryption))
        {
            throw new SyncIntegrityException(
                "Refusing a non-encrypted template payload (alg:\"none\").");
        }

        if (template.Name is null || template.ContentEnvelope is null)
            throw new SyncIntegrityException("Invalid template payload fields.");
        var templateId = Guid.Parse(template.Id);
        string body;
        try
        {
            body = _session.DecryptContent(templateId, template.ContentEnvelope);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                   or FormatException)
        {
            throw new SyncIntegrityException(
                "Template payload failed decryption; stopping sync.");
        }

        var templateHash = _session.ComputeSyncSemanticHash(
            SyncKeyDerivation.TemplateLabel,
            SyncCanonicalPayloads.Template(
                templateId, template.Name, body, template.SortOrder,
                SyncCanonicalPayloads.ParseTimestamp(template.CreatedAt)));
        if (!string.Equals(templateHash, descriptor.SemanticHash, StringComparison.Ordinal))
        {
            throw new SyncIntegrityException(
                "Template payload semantic hash mismatch; stopping sync.");
        }

        return [];
    }

    private void VerifySmallPayload(SyncObjectDescriptor descriptor)
    {
        string hash;
        switch (descriptor.ObjectType)
        {
            case SyncObjectType.Category:
            {
                var payload = descriptor.Payload?.Deserialize(
                    SyncJsonContext.Default.SyncCategoryPayload)
                    ?? throw new SyncIntegrityException("Category payload missing.");
                hash = _session.ComputeSyncSemanticHash(
                    SyncKeyDerivation.CategoryLabel,
                    SyncCanonicalPayloads.Category(
                        Guid.Parse(payload.Id), Guid.Parse(payload.BookId), payload.Name,
                        payload.SortOrder,
                        SyncCanonicalPayloads.ParseTimestamp(payload.CreatedAt)));
                break;
            }
            case SyncObjectType.Directory:
            {
                var payload = descriptor.Payload?.Deserialize(
                    SyncJsonContext.Default.SyncDirectoryPayload)
                    ?? throw new SyncIntegrityException("Directory payload missing.");
                hash = _session.ComputeSyncSemanticHash(
                    SyncKeyDerivation.DirectoryLabel,
                    SyncCanonicalPayloads.Directory(
                        Guid.Parse(payload.Id), payload.Name, payload.Kind,
                        payload.SortOrder, payload.IsDefault, payload.Purpose,
                        payload.Icon, payload.Color,
                        SyncCanonicalPayloads.ParseTimestamp(payload.CreatedAt),
                        payload.DeletedAt is null
                            ? null
                            : SyncCanonicalPayloads.ParseTimestamp(payload.DeletedAt)));
                break;
            }
            case SyncObjectType.Book:
            {
                var payload = descriptor.Payload?.Deserialize(
                    SyncJsonContext.Default.SyncBookPayload)
                    ?? throw new SyncIntegrityException("Book payload missing.");
                hash = _session.ComputeSyncSemanticHash(
                    SyncKeyDerivation.BookLabel,
                    SyncCanonicalPayloads.Book(
                        Guid.Parse(payload.Id), payload.Name,
                        SyncCanonicalPayloads.ParseTimestamp(payload.CreatedAt)));
                break;
            }
            case SyncObjectType.Setting
                when descriptor.ObjectId == SyncSettingWhitelist.DefaultTemplateObjectId:
            {
                var payload = descriptor.Payload?.Deserialize(
                    SyncJsonContext.Default.SyncDefaultTemplatePayload);
                hash = _session.ComputeSyncSemanticHash(
                    SyncKeyDerivation.SettingLabel,
                    SyncCanonicalPayloads.DefaultTemplate(payload));
                break;
            }
            case SyncObjectType.Setting:
            {
                var payload = descriptor.Payload?.Deserialize(
                    SyncJsonContext.Default.SyncSettingPayload);
                hash = _session.ComputeSyncSemanticHash(
                    SyncKeyDerivation.SettingLabel,
                    SyncCanonicalPayloads.Setting(
                        descriptor.ObjectId, payload?.ValueType ?? "n", payload?.Value));
                break;
            }
            default:
                throw new SyncIntegrityException(
                    $"Unknown sync object type '{descriptor.ObjectType}'.");
        }

        if (!string.Equals(hash, descriptor.SemanticHash, StringComparison.Ordinal))
        {
            throw new SyncIntegrityException(
                "Small-object payload semantic hash mismatch; stopping sync.");
        }
    }

    private async Task<HashSet<string>> RemoteReferencedBlobHashesAsync(
        IEnumerable<SyncObjectDescriptor> descriptors, CancellationToken cancellationToken)
    {
        // Attachment existence is judged without per-file HEAD
        // (M12): blobs this device has uploaded or downloaded
        // before are remembered in SyncMeta, and create-only
        // PUT 412s cover anything else idempotently (another
        // device may have uploaded the same content first).
        // Local reference alone does NOT prove server presence.
        _ = descriptors;
        var raw = await _store.GetMetaAsync("knownAttachmentObjects", cancellationToken)
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(raw)
            ? new HashSet<string>(StringComparer.Ordinal)
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
    }

    private async Task RememberBlobAsync(string hash, CancellationToken cancellationToken)
    {
        // Read-modify-write on SyncMeta: serialise so parallel
        // uploads cannot drop each other's hashes.
        await _rememberBlobLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var known = await RemoteReferencedBlobHashesAsync([], cancellationToken)
                .ConfigureAwait(false);
            if (known.Add(hash))
            {
                await _store.SetMetaAsync("knownAttachmentObjects",
                    string.Join(",", known), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _rememberBlobLock.Release();
        }
    }

    // ---- GC ----

    /// <summary>GC spent its whole actual-request budget; candidates stay queued.</summary>
    private sealed class GcBudgetExhaustedException : Exception;

    /// <summary>
    /// Counting client for one GC pass: every request GC makes
    /// — reference-recheck reads, directory PROPFINDs, file and
    /// directory DELETEs, and requests that fail (404 included)
    /// — spends one unit of the per-round budget BEFORE it is
    /// issued, so the pass can never exceed the cap however the
    /// server answers. Shard re-reads run concurrently, hence
    /// the atomic counter; a request that would exceed the
    /// budget is refused locally and never reaches the server.
    /// </summary>
    private sealed class GcRequestBudgetClient(IWebDavClient inner, int budget)
        : IWebDavClient
    {
        private int _spent;

        public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

        public bool HasRemaining => Volatile.Read(ref _spent) < budget;

        private void Consume()
        {
            if (Interlocked.Increment(ref _spent) > budget)
            {
                throw new GcBudgetExhaustedException();
            }
        }

        public async Task<WebDavGetResult> GetBoundedAsync(
            string path, int maxBytes, CancellationToken cancellationToken = default)
        {
            Consume();
            return await inner.GetBoundedAsync(path, maxBytes, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task<WebDavGetResult> GetAsync(
            string path, CancellationToken cancellationToken = default)
        {
            Consume();
            return await inner.GetAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public async Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
            string? contentType = null, CancellationToken cancellationToken = default)
        {
            Consume();
            return await inner.PutAsync(path, content, condition, contentType, cancellationToken)
                .ConfigureAwait(false);
        }

        public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
        {
            Consume();
            await inner.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public async Task CreateCollectionAsync(
            string path, CancellationToken cancellationToken = default)
        {
            Consume();
            await inner.CreateCollectionAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken cancellationToken = default)
        {
            Consume();
            return await inner.ListAsync(path, cancellationToken).ConfigureAwait(false);
        }

        public async Task<WebDavHeadResult> HeadAsync(
            string path, CancellationToken cancellationToken = default)
        {
            Consume();
            return await inner.HeadAsync(path, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(int Deleted, Dictionary<(string, string), HashSet<string>> Remaining)>
        GarbageCollectAsync(
        List<(string ObjectType, string ObjectId)> tombstoneObjects,
        Dictionary<(string, string), HashSet<string>> pendingLoserHashes,
        RemoteManifest committed,
        SyncLibraryMarker marker, string deviceId,
        HashSet<string> roundShardIds,
        CancellationToken cancellationToken)
    {
        // Re-read and re-verify the manifest before deleting
        // anything (M9: 清理前重读复核）, then reference-count:
        // a version file is live only while a descriptor in
        // the (complete) shard set / central manifest points
        // at it. Legacy conflict records are NOT references
        // under publish order — their loser files are exactly
        // what this GC collects. Sharded: re-read every shard;
        // a version file some shard still points at is live
        // however the merge adjudicated it, and GC must never
        // delete under a shard it has not seen.
        var deleted = 0;
        // Per-round actual-request budget: backlog drains over
        // later rounds instead of eating the join round's
        // request budget. Every GC request counts (see
        // GcRequestBudgetClient); candidates the budget cannot
        // reach stay in the persisted pending set / blob
        // candidate list / tombstone set for a later round.
        var requestBudget = Math.Max(0, _options.GcDeleteBudgetPerRound);
        if (requestBudget == 0)
        {
            return (0, pendingLoserHashes);
        }

        var gcClient = new GcRequestBudgetClient(_client, requestBudget);
        try
        {
            SyncManifest manifest;
            var referencedHashes = new HashSet<string>(StringComparer.Ordinal);
            if (marker.Mode == SyncMode.Sharded)
            {
                var shardSet = await new ShardedManifestTransport(gcClient).ReadAllAsync(
                    deviceId, cancellationToken).ConfigureAwait(false);
                if (shardSet.Merged is null)
                {
                    return (0, pendingLoserHashes);
                }

                // GC reference counting is only sound over the
                // complete shard set: a stale re-enumeration
                // omitting a shard the round started with could
                // delete version files that shard still
                // references. Abandon this round's GC instead.
                var rereadIds = shardSet.Shards
                    .Select(s => s.Manifest.ShardDeviceId!)
                    .ToHashSet(StringComparer.Ordinal);
                if (!roundShardIds.IsSubsetOf(rereadIds))
                {
                    return (0, pendingLoserHashes);
                }

                foreach (var shard in shardSet.Shards)
                {
                    var shardWatermark = await LoadShardWatermarkAsync(
                        marker.LibraryId, shard.Manifest.ShardDeviceId!,
                        cancellationToken).ConfigureAwait(false);
                    if (ValidateManifest(shard.Manifest, shard.FileBytes, shardWatermark)
                        is not ManifestAcceptance.Accepted)
                    {
                        return (0, pendingLoserHashes);
                    }

                    foreach (var descriptor in shard.Manifest.Descriptors)
                    {
                        referencedHashes.Add(descriptor.SemanticHash);
                    }
                }

                manifest = shardSet.Merged;
            }
            else
            {
                var reread = await new CentralManifestTransport(gcClient)
                    .ReadAsync(cancellationToken).ConfigureAwait(false);
                if (reread is null)
                {
                    return (0, pendingLoserHashes);
                }

                var watermark = await LoadWatermarkAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (ValidateManifest(reread.Manifest, reread.FileBytes, watermark)
                    is not ManifestAcceptance.Accepted)
                {
                    return (0, pendingLoserHashes);
                }

                manifest = reread.Manifest;
                foreach (var descriptor in manifest.Descriptors)
                {
                    referencedHashes.Add(descriptor.SemanticHash);
                }
            }

            _ = manifest;
            // Tombstoned objects: terminal, directory sweep is
            // safe (a concurrent upload for a dead id is a
            // loser by definition). The directory PROPFIND, each
            // file DELETE and the directory DELETE itself all
            // spend budget; whatever the budget cannot reach is
            // re-derived from the tombstone next round.
            foreach (var (objectType, objectId) in tombstoneObjects)
            {
                if (!gcClient.HasRemaining)
                {
                    break; // even the directory listing costs a request
                }

                if (objectType is not (SyncObjectType.Entry or SyncObjectType.Template)
                    || !Guid.TryParse(objectId, out var id))
                {
                    continue;
                }

                var directory = objectType == SyncObjectType.Entry
                    ? $"{SyncLayout.EntriesDirectory}/{id:D}"
                    : $"{SyncLayout.TemplatesDirectory}/{id:D}";
                IReadOnlyList<WebDavResourceEntry> children;
                try
                {
                    children = await gcClient.ListAsync(directory, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    continue; // listing spent budget; directory already gone
                }

                var remaining = 0;
                foreach (var child in children)
                {
                    var hash = child.Name.EndsWith(".json", StringComparison.Ordinal)
                        ? child.Name[..^5]
                        : child.Name;
                    if (referencedHashes.Contains(hash) || !gcClient.HasRemaining)
                    {
                        remaining++;
                        continue;
                    }

                    try
                    {
                        await gcClient.DeleteAsync(
                            $"{directory}/{child.Name}", cancellationToken)
                            .ConfigureAwait(false);
                        deleted++;
                    }
                    catch (WebDavSyncException ex) when (
                        ex.Kind == WebDavErrorKind.NotFound)
                    {
                        // Already gone; the request still counted.
                    }
                }

                if (remaining == 0 && gcClient.HasRemaining)
                {
                    // The empty per-entry directory itself goes
                    // too — deleted entries otherwise leave one
                    // folder each on the server forever. Without
                    // budget it stays for the next round, whose
                    // listing finds it empty and deletes it.
                    try
                    {
                        await gcClient.DeleteAsync(directory, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (WebDavSyncException ex) when (
                        ex.Kind == WebDavErrorKind.NotFound)
                    {
                        // Already gone.
                    }
                }
            }

            // Live objects: delete ONLY loser hashes known at
            // round start (persisted pending set), rechecked
            // against the reread reference set. A concurrent
            // device's uploaded-but-uncommitted version file
            // is never in this set and cannot be swept. A hash
            // leaves the pending set only after its DELETE was
            // actually issued (success or 404); budget-refused
            // hashes stay queued.
            foreach (var (key, hashes) in pendingLoserHashes.ToList())
            {
                if (key.Item1 is not (SyncObjectType.Entry or SyncObjectType.Template)
                    || !Guid.TryParse(key.Item2, out var loserId))
                {
                    pendingLoserHashes.Remove(key);
                    continue;
                }

                foreach (var hash in hashes.ToList())
                {
                    if (referencedHashes.Contains(hash) || !gcClient.HasRemaining)
                    {
                        continue; // still referenced / budget spent; retry later
                    }

                    var path = key.Item1 == SyncObjectType.Entry
                        ? SyncLayout.EntryVersionPath(loserId, hash)
                        : SyncLayout.TemplateVersionPath(loserId, hash);
                    try
                    {
                        await gcClient.DeleteAsync(path, cancellationToken)
                            .ConfigureAwait(false);
                        deleted++;
                    }
                    catch (WebDavSyncException ex) when (
                        ex.Kind == WebDavErrorKind.NotFound)
                    {
                        // Already gone; the request still counted
                        // against the budget, so a backlog of
                        // missing files drains at the capped rate
                        // instead of all at once.
                    }

                    hashes.Remove(hash);
                }

                if (hashes.Count == 0)
                {
                    pendingLoserHashes.Remove(key);
                }
            }

            // Attachment objects: candidates queued at delete /
            // replace time, plus legacy plaintext objects queued
            // once their encrypted replacement was uploaded.
            // Object-id candidates are reference-counted against
            // live local rows; legacy candidates (bare 64-hex
            // content hash from a pre-stage-2 queue, or the
            // explicit legacy: prefix) name plaintext objects the
            // new format never references, so they always go.
            // Loser payloads no longer retain blobs (publish
            // order overwrites, nothing to recover).
            var candidates = await _store.GetGcBlobCandidatesAsync(cancellationToken)
                .ConfigureAwait(false);
            if (candidates.Count > 0)
            {
                // Grace for object candidates: an object queued by
                // a local delete becomes deletable only after it
                // has survived a full sync round (the tombstone /
                // updated entry must reach the manifest and peers
                // must have had a round to see it before the bytes
                // go). Legacy plaintext candidates are exempt: the
                // encrypted replacement is already committed, and
                // leaving plaintext on the server is the harm.
                var previousRoundCandidates = new HashSet<string>(
                    (await _store.GetMetaAsync(
                        "gcBlobCandidatesPrevRound", cancellationToken)
                        .ConfigureAwait(false) ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.Ordinal);
                var referenced = new HashSet<string>(
                    await _store.GetReferencedAttachmentObjectIdsAsync(cancellationToken)
                        .ConfigureAwait(false), StringComparer.Ordinal);
                var processed = new List<string>();
                try
                {
                    foreach (var candidate in candidates)
                    {
                        var legacyHash = candidate.StartsWith("legacy:", StringComparison.Ordinal)
                            ? candidate["legacy:".Length..]
                            : candidate.Length == 64 && candidate.All(Uri.IsHexDigit)
                                ? candidate
                                : null;
                        var objectId = legacyHash is null ? candidate : null;
                        if (objectId is not null
                            && (objectId.Length != 32 || !objectId.All(Uri.IsHexDigit)))
                        {
                            processed.Add(candidate); // unrecognised bookkeeping; drop it
                            continue;
                        }

                        if (objectId is not null
                            && !previousRoundCandidates.Contains(candidate))
                        {
                            continue; // grace round; stays a candidate
                        }

                        if (objectId is not null && referenced.Contains(objectId))
                        {
                            processed.Add(candidate);
                            continue;
                        }

                        if (!gcClient.HasRemaining)
                        {
                            break; // stays a candidate for a later round
                        }

                        try
                        {
                            await gcClient.DeleteAsync(
                                SyncLayout.AttachmentPath(legacyHash ?? objectId!),
                                cancellationToken).ConfigureAwait(false);
                            deleted++;
                        }
                        catch (WebDavSyncException ex) when (
                            ex.Kind == WebDavErrorKind.NotFound)
                        {
                            // Already gone; the request still counted.
                        }

                        // Cleared only after the DELETE was issued:
                        // a budget-refused or failed candidate must
                        // survive to the next round.
                        processed.Add(candidate);
                    }
                }
                finally
                {
                    // Persist progress even when a DELETE fails
                    // mid-list, or already-deleted candidates
                    // would be re-deleted (404) next round.
                    await _store.ClearGcBlobCandidatesAsync(
                        processed, CancellationToken.None).ConfigureAwait(false);
                    await _store.SetMetaAsync(
                        "gcBlobCandidatesPrevRound",
                        string.Join(",", candidates),
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        catch (GcBudgetExhaustedException)
        {
            // The reference recheck alone spent the budget
            // (many shards, small cap): nothing was deleted and
            // every candidate stays queued for a later round.
        }
        catch (AggregateException ex) when (
            ex.Flatten().InnerExceptions.All(
                inner => inner is GcBudgetExhaustedException))
        {
            // Concurrent shard re-reads refused by the budget.
        }
        catch (Exception ex) when (ex is WebDavSyncException or SyncIntegrityException)
        {
            // GC is best-effort; the next round retries. Sync
            // success never depends on cleanup.
        }

        _ = committed;
        return (deleted, pendingLoserHashes);
    }

    // ---- pending loser GC ----

    private async Task<Dictionary<(string, string), HashSet<string>>> LoadPendingGcAsync(
        CancellationToken cancellationToken)
    {
        var pending = new Dictionary<(string, string), HashSet<string>>();
        var raw = await _store.GetMetaAsync(
            SyncMetaKeys.PendingGcHashes, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return pending;
        }

        try
        {
            var map = JsonSerializer.Deserialize(
                raw, SyncJsonContext.Default.DictionaryStringString);
            foreach (var (key, value) in map ?? [])
            {
                var split = key.IndexOf('|');
                if (split <= 0)
                {
                    continue;
                }

                pending[(key[..split], key[(split + 1)..])] = value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .ToHashSet(StringComparer.Ordinal);
            }
        }
        catch (JsonException)
        {
            // Corrupt GC bookkeeping only orphans files; it
            // must never stop sync or delete anything.
        }

        return pending;
    }

    private async Task SavePendingGcAsync(
        Dictionary<(string, string), HashSet<string>> pending,
        CancellationToken cancellationToken)
    {
        if (pending.Count == 0)
        {
            await _store.SetMetaAsync(
                SyncMetaKeys.PendingGcHashes, null, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        var map = pending.ToDictionary(
            pair => pair.Key.Item1 + "|" + pair.Key.Item2,
            pair => string.Join(",", pair.Value.OrderBy(h => h, StringComparer.Ordinal)),
            StringComparer.Ordinal);
        await _store.SetMetaAsync(
            SyncMetaKeys.PendingGcHashes,
            JsonSerializer.Serialize(map, SyncJsonContext.Default.DictionaryStringString),
            cancellationToken).ConfigureAwait(false);
    }

    // ---- publish-seq stamps ----

    private async Task<Dictionary<string, (string Hash, long Seq)>> LoadPublishStampsAsync(
        CancellationToken cancellationToken)
    {
        var stamps = new Dictionary<string, (string, long)>(StringComparer.Ordinal);
        var raw = await _store.GetMetaAsync(
            SyncMetaKeys.PublishSeqStamps, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return stamps;
        }

        try
        {
            var map = JsonSerializer.Deserialize(
                raw, SyncJsonContext.Default.DictionaryStringString);
            foreach (var (key, value) in map ?? [])
            {
                var split = value.LastIndexOf(':');
                if (split > 0 && long.TryParse(
                        value[(split + 1)..], NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out var seq))
                {
                    stamps[key] = (value[..split], seq);
                }
            }
        }
        catch (JsonException ex)
        {
            // Corrupt stamp bookkeeping: silently re-stamping
            // a published loser with a fresh large seq would
            // flip adjudication. Stop instead.
            throw new SyncIntegrityException(
                $"Publish-seq stamp bookkeeping is corrupt: {ex.Message}");
        }

        return stamps;
    }

    private async Task SavePublishStampsAsync(
        Dictionary<string, (string Hash, long Seq)> stamps,
        CancellationToken cancellationToken)
    {
        var map = stamps.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Hash + ":" +
                    pair.Value.Seq.ToString(CultureInfo.InvariantCulture),
            StringComparer.Ordinal);
        await _store.SetMetaAsync(
            SyncMetaKeys.PublishSeqStamps,
            JsonSerializer.Serialize(map, SyncJsonContext.Default.DictionaryStringString),
            cancellationToken).ConfigureAwait(false);
    }

    // ---- meta helpers ----

    private async Task<ManifestWatermark?> LoadWatermarkAsync(
        CancellationToken cancellationToken)
    {
        var raw = await _store.GetMetaAsync(SyncMetaKeys.ManifestWatermark, cancellationToken)
            .ConfigureAwait(false);
        if (raw is null)
        {
            return null;
        }

        var parts = raw.Split(':', 2);
        return parts.Length == 2 && long.TryParse(parts[0], out var revision)
            ? new ManifestWatermark(revision, parts[1])
            : null;
    }

    private async Task SaveWatermarkAsync(
        ManifestWatermark watermark, CancellationToken cancellationToken) =>
        await _store.SetMetaAsync(SyncMetaKeys.ManifestWatermark,
            $"{watermark.Revision}:{watermark.FileSha256Hex}", cancellationToken)
            .ConfigureAwait(false);

    // Per-shard rollback watermarks (S2/S4), scoped by
    // libraryId so a wiped-and-reinitialized library (revisions
    // restart at 1) never trips a stale watermark from the
    // previous library under the same device ids.
    private async Task<ManifestWatermark?> LoadShardWatermarkAsync(
        string libraryId, string shardDeviceId, CancellationToken cancellationToken)
    {
        var raw = await _store.GetMetaAsync(
            SyncMetaKeys.ShardWatermark(libraryId, shardDeviceId), cancellationToken)
            .ConfigureAwait(false);
        if (raw is null)
        {
            return null;
        }

        var parts = raw.Split(':', 2);
        return parts.Length == 2 && long.TryParse(parts[0], out var revision)
            ? new ManifestWatermark(revision, parts[1])
            : null;
    }

    /// <summary>
    /// Known-shard completeness gate (M2 review): the set of
    /// shard ids ever seen in this library only grows, so a
    /// known id missing from the enumeration means a stale
    /// listing — except a shard on the retired list, which was
    /// adopted by another device and deleted on purpose
    /// (2026-12-22 shard retirement). A retired id is pruned
    /// from the known set only when this device has not seen
    /// a newer revision of it than the retirement record: a
    /// device that revived and wrote past its retirement is
    /// a live shard again, and its absence defers as before.
    /// Returns the still-missing ids; when empty, persists
    /// the pruned union. Callers must not adjudicate, write
    /// or GC when the result is non-empty.
    /// </summary>
    private async Task<List<string>> CheckKnownShardsAsync(
        string libraryId, ShardSet shardSet,
        IReadOnlyList<RetiredShardEntry> retiredShards,
        CancellationToken cancellationToken)
    {
        var present = shardSet.Shards
            .Select(s => s.Manifest.ShardDeviceId!)
            .ToHashSet(StringComparer.Ordinal);
        var raw = await _store.GetMetaAsync(
            SyncMetaKeys.KnownShards(libraryId), cancellationToken).ConfigureAwait(false);
        var known = string.IsNullOrEmpty(raw)
            ? new HashSet<string>(StringComparer.Ordinal)
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.Ordinal);
        var retiredById = retiredShards.ToDictionary(
            e => e.DeviceId, StringComparer.Ordinal);
        var missing = new List<string>();
        var pruned = new List<string>();
        foreach (var id in known.Where(id => !present.Contains(id)))
        {
            if (retiredById.TryGetValue(id, out var entry))
            {
                var watermark = await LoadShardWatermarkAsync(
                    libraryId, id, cancellationToken).ConfigureAwait(false);
                if (watermark is null || watermark.Revision <= entry.Revision)
                {
                    pruned.Add(id);
                    continue;
                }
            }

            missing.Add(id);
        }

        if (missing.Count > 0)
        {
            return missing;
        }

        var updated = known.Except(pruned).Union(present)
            .ToHashSet(StringComparer.Ordinal);
        if (!updated.SetEquals(known))
        {
            await _store.SetMetaAsync(
                SyncMetaKeys.KnownShards(libraryId),
                string.Join(",", updated.OrderBy(id => id, StringComparer.Ordinal)),
                cancellationToken).ConfigureAwait(false);
        }

        return missing;
    }

    private async Task SaveShardWatermarkAsync(
        string libraryId, string shardDeviceId, ManifestWatermark watermark,
        CancellationToken cancellationToken) =>
        await _store.SetMetaAsync(
            SyncMetaKeys.ShardWatermark(libraryId, shardDeviceId),
            $"{watermark.Revision}:{watermark.FileSha256Hex}", cancellationToken)
            .ConfigureAwait(false);

    // B4: accumulate in memory, flush at checkpoints and round
    // end — a meta read+write per uploaded file made bulk
    // first transfer spend most of its time in database opens.
    // The monthly figure is an estimate for the status page;
    // a crash loses at most one checkpoint of accounting.
    private void AddUploadedBytes(long bytes) =>
        Interlocked.Add(ref _pendingUploadedBytes, bytes);

    private async Task FlushUploadedBytesAsync(CancellationToken cancellationToken)
    {
        if (_pendingUploadedBytes == 0)
        {
            return;
        }

        var pending = _pendingUploadedBytes;
        _pendingUploadedBytes = 0;
        var month = Now.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var key = SyncMetaKeys.UploadedBytesMonth(month);
        var current = long.TryParse(await _store.GetMetaAsync(key, cancellationToken)
            .ConfigureAwait(false), out var parsed) ? parsed : 0;
        await _store.SetMetaAsync(key,
            (current + pending).ToString(CultureInfo.InvariantCulture), cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task FlushRateWindowAsync()
    {
        if (_gate is not null)
        {
            _spendsSinceWindowPersist = 0;
            await PersistRateWindowAsync(_gate.SnapshotTimestamps())
                .ConfigureAwait(false);
        }
    }

    private async Task RestoreRateWindowAsync(CancellationToken cancellationToken)
    {
        if (_gate is null || _gateRestored)
        {
            return;
        }

        _gateRestored = true;
        var raw = await _store.GetMetaAsync(SyncMetaKeys.RateLimitWindow, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return;
        }

        var timestamps = raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => long.TryParse(part, out var millis)
                ? DateTimeOffset.FromUnixTimeMilliseconds(millis)
                : (DateTimeOffset?)null)
            .Where(t => t is not null).Select(t => t!.Value);
        _gate.RestoreTimestamps(timestamps);
    }

    private async Task PersistRateWindowAsync(IReadOnlyList<DateTimeOffset> timestamps)
    {
        try
        {
            await _store.SetMetaAsync(SyncMetaKeys.RateLimitWindow,
                string.Join(",", timestamps.Select(
                    t => t.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort; the 429 path persists again.
        }
    }

    private static DateTimeOffset? ParseMetaTime(string? raw) =>
        raw is not null
        && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var value)
            ? value
            : null;

    private static string? MetaBool(bool? value) => value switch
    {
        true => "1",
        false => "0",
        null => null,
    };

    private static bool? ParseMetaBool(string? raw) => raw switch
    {
        "1" => true,
        "0" => false,
        _ => null,
    };
}
