using System.Collections.Concurrent;
using System.Text.Json;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Sync;

public enum ContentSyncV4Outcome
{
    Completed,
    PartialCompleted,
    NoChange,
    NeedsBaseRefresh,
    LockedPaused,
    EncryptionRequired,
    UpgradeRequired,
    WaitingForBudget,
    RetryableError,
    IntegrityStopped,
    AbortedByContextChange,
    Cancelled,
}

/// <summary>Real-time progress snapshot emitted by <see cref="ContentSyncEngineV4"/>.</summary>
public sealed record ContentSyncV4Progress(
    string Stage,
    int CompletedItems,
    int? TotalItems,
    int RemainingItems,
    int MissingAttachments,
    long BytesUploaded,
    long BytesDownloaded,
    TimeSpan? RetryAfter = null,
    string? Message = null);

public sealed record ContentSyncV4Metrics
{
    public int DescriptorsDeserialized { get; set; }
    public int FullMergesExecuted { get; set; }
    public int ProcessedIdCount { get; set; }
    public int PulledCount { get; set; }
    public int PushedCount { get; set; }
    public int TombstonesApplied { get; set; }
    public int EmptyBatchesCompleted { get; set; }
    public int SnapshotHits { get; set; }
    public int SnapshotFallbacks { get; set; }
    public int BaseRefreshes { get; set; }
    public int IntentsReconciled { get; set; }
    public bool NeedsDeferredBaseRefresh { get; set; }

    // S4-D detailed instrumentation counters.
    public int FullScanObjectsVisited { get; set; }
    public int DirtyPreparedObjects { get; set; }
    public int DeltaBatchesPublished { get; set; }
    public int PacksUploaded { get; set; }
    public int StandaloneUploaded { get; set; }
    public int SkippedOversizedObjects { get; set; }
    public int SkippedMissingAttachmentObjects { get; set; }
    public int MissingAttachmentFileCount { get; set; }
    public int RemainingDirtyCount { get; set; }
    public int PendingApplyCount { get; set; }
    public long BytesUploaded { get; set; }
    public long BytesDownloaded { get; set; }
    public int SnapshotUncoveredCount { get; set; }
    public int SnapshotPublishesSucceeded { get; set; }
    public int SnapshotPublishesFailed { get; set; }
    public int SnapshotCompactionRounds { get; set; }
    public int AttachmentUploadCount { get; set; }
    public int AttachmentDownloadCount { get; set; }
    public int AttachmentVerifiedRemoteCount { get; set; }
}

public sealed record ContentSyncV4Result(
    ContentSyncV4Outcome Outcome,
    ContentSyncV4Metrics Metrics,
    string? LibraryId = null,
    string? Diagnostic = null)
{
    /// <summary>True only when no authoritative entries, attachments, or pending applies remain unbacked-up.</summary>
    public bool IsFullSuccess =>
        Outcome is ContentSyncV4Outcome.Completed or ContentSyncV4Outcome.NoChange
        && Metrics.SkippedMissingAttachmentObjects == 0
        && Metrics.SkippedOversizedObjects == 0
        && Metrics.RemainingDirtyCount == 0
        && Metrics.PendingApplyCount == 0;
}

public sealed record ContentSyncV4Options
{
    public required string NoBackupDirectory { get; init; }
    public ContentManifestV4Limits ManifestLimits { get; init; } = ContentManifestV4Limits.Default;
    public ContentSnapshotPolicyV4 SnapshotPolicy { get; init; } = ContentSnapshotPolicyV4.Default;
    public bool EnableSnapshots { get; init; } = true;
    public bool AllowAutoBaseRefresh { get; init; } = true;
    public bool ForcePrepareScan { get; init; }
    public int PendingBatchSize { get; init; } = 256;
    public int PrepareBatchSize { get; init; } = 500;
    public int PackAppendThreshold { get; init; } = 4;
    public int ReadConcurrency { get; init; } = 4;
    public int MaxCachedPacks { get; init; } = 2;
    public long BindingGeneration { get; init; } = 1;
    public Func<long>? GetCurrentBindingGeneration { get; init; }

    /// <summary>Optional shared collection cache across rounds in the same binding/session.</summary>
    public WebDavCollectionCache? CollectionCache { get; init; }

    /// <summary>Optional callback receiving real engine progress snapshots.</summary>
    public Action<ContentSyncV4Progress>? ProgressCallback { get; init; }

    /// <summary>Optional fault-injection hook for testing crash/interrupt between real stages.</summary>
    public Action<string>? FaultHook { get; init; }
}

/// <summary>
/// Next-generation V4 content sync engine (D-Hybrid + E-BaseDelta +
/// bucketed cumulative snapshots + read/write separated SQLite watermarks).
/// <para>
/// This engine is NOT enabled by default and does not touch V1–V3 sync,
/// accounting, or vault protocols.
/// </para>
/// </summary>
public sealed class ContentSyncEngineV4
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ContextLocks =
        new(StringComparer.Ordinal);

    private readonly IWebDavClient _webDavClient;
    private readonly WebDavCollectionCache _collectionCache;
    private readonly IManifestDeltaTransport _manifestTransport;
    private readonly IContentPackStore _packStore;
    private readonly ISyncLocalStore _localStore;
    private readonly ISyncV4LocalStore _v4Store;
    private readonly IDiaryEncryptionSession _session;
    private readonly ContentSyncV4Options _options;

    /// <summary>
    /// (path, sha256) artifacts verified byte-for-byte on the
    /// server during this instance's intent reconciliation.
    /// The re-plan that follows is deterministic (stored
    /// ciphertext envelopes, content-addressed paths), so the
    /// same artifacts recur and must not be re-uploaded.
    /// </summary>
    private readonly HashSet<(string Path, string Sha256)> _recoveredVerified = new();

    public ContentSyncEngineV4(
        IWebDavClient webDavClient,
        ISyncLocalStore localStore,
        ISyncV4LocalStore v4Store,
        IDiaryEncryptionSession session,
        ContentSyncV4Options options,
        IManifestDeltaTransport? manifestTransport = null,
        IContentPackStore? packStore = null)
    {
        _webDavClient = webDavClient ?? throw new ArgumentNullException(nameof(webDavClient));
        _localStore = localStore ?? throw new ArgumentNullException(nameof(localStore));
        _v4Store = v4Store ?? throw new ArgumentNullException(nameof(v4Store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _collectionCache = _options.CollectionCache
            ?? new WebDavCollectionCache(_webDavClient.ServerBindingFingerprint);
        _manifestTransport = manifestTransport
            ?? new ManifestDeltaTransportV4(_webDavClient, _options.ManifestLimits, _collectionCache);
        _packStore = packStore
            ?? new ContentPackStoreV4(_webDavClient, _collectionCache);
        if (_packStore is ContentPackStoreV4 concretePackStore)
        {
            concretePackStore.AlreadyVerifiedRemote =
                (path, sha) => _recoveredVerified.Contains((path, sha));
        }
    }

    public async Task<ContentSyncV4Result> InitializeLibraryAsync(
        string? libraryId = null,
        CancellationToken cancellationToken = default)
    {
        var metrics = new ContentSyncV4Metrics();
        if (!_session.IsUnlocked)
        {
            return new ContentSyncV4Result(ContentSyncV4Outcome.LockedPaused, metrics, Diagnostic: "Session locked.");
        }

        await _v4Store.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        var id = libraryId ?? Guid.NewGuid().ToString("D").ToLowerInvariant();
        if (!ContentPackV4Paths.IsCanonicalGuid(id))
        {
            throw new ArgumentException("libraryId must be a lowercase UUID.", nameof(libraryId));
        }

        // The marker must carry the password-wrapped diary key
        // material, or no second device can ever join (the
        // fingerprint only proves identity). Refuse to create a
        // library nobody can join.
        var deviceId = await _localStore.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        var generation = await LocalWrappedKeyGenerationAsync(cancellationToken)
            .ConfigureAwait(false);
        var material = await _localStore.GetLocalKeyMaterialAsync(
            deviceId, generation, cancellationToken).ConfigureAwait(false);
        if (material?.TryToMetaRecord() is null)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.EncryptionRequired, metrics,
                Diagnostic: "Local diary key material is missing; set the diary password first.");
        }

        var marker = new ContentV4LibraryMarker
        {
            LibraryId = id,
            KeyFingerprint = _session.SyncKeyFingerprint,
            KeyMaterial = material,
        };
        await _manifestTransport.WriteLibraryMarkerCreateOnlyAsync(marker, cancellationToken).ConfigureAwait(false);
        await _localStore.SetMetaAsync(SyncMetaKeys.LibraryId, id, cancellationToken).ConfigureAwait(false);
        await _localStore.SetMetaAsync(SyncMetaKeys.KeyFingerprint, _session.SyncKeyFingerprint, cancellationToken).ConfigureAwait(false);
        await _localStore.SetMetaAsync(
            SyncMetaKeys.WrappedKeyGeneration,
            generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        await _localStore.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null, cancellationToken)
            .ConfigureAwait(false);
        return new ContentSyncV4Result(ContentSyncV4Outcome.Completed, metrics, LibraryId: id);
    }

    private async Task<long> LocalWrappedKeyGenerationAsync(
        CancellationToken cancellationToken)
    {
        var raw = await _localStore.GetMetaAsync(
            SyncMetaKeys.WrappedKeyGeneration, cancellationToken).ConfigureAwait(false);
        return long.TryParse(
            raw, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(parsed, 1)
            : 1;
    }

    /// <summary>
    /// Publishes the local password-wrapped key material into
    /// library.json when it is missing there (pre-S5 marker) or
    /// stale (this device changed the diary password). Same
    /// diary key, new wrapping: the fingerprint never changes.
    /// A remote generation ahead of ours means another device
    /// changed the password later — never overwrite it; flag
    /// PasswordChangedElsewhere instead. Read-verify-write-
    /// readback because 坚果云 gives no usable ETag for a
    /// conditional marker PUT.
    /// </summary>
    public async Task<ContentSyncV4Result> RefreshKeyMaterialAsync(
        CancellationToken cancellationToken = default)
    {
        var metrics = new ContentSyncV4Metrics();
        if (!_session.IsUnlocked)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.LockedPaused, metrics,
                Diagnostic: "Session locked.");
        }

        ContentV4LibraryMarker? marker;
        try
        {
            marker = await _manifestTransport.ReadLibraryMarkerAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ManifestDeltaException ex)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.IntegrityStopped, metrics,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }

        if (marker is null
            || marker.SchemaVersion != ContentManifestV4.SchemaVersion
            || !string.Equals(marker.Format, ContentV4LibraryMarker.FormatName, StringComparison.Ordinal))
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.UpgradeRequired, metrics,
                Diagnostic: "V4 library.json not found or unsupported.");
        }

        if (!string.Equals(marker.KeyFingerprint, _session.SyncKeyFingerprint, StringComparison.Ordinal))
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.IntegrityStopped, metrics,
                LibraryId: marker.LibraryId,
                Diagnostic: "Key fingerprint mismatch with remote library.");
        }

        var deviceId = await _localStore.EnsureDeviceIdAsync(
            _options.NoBackupDirectory, cancellationToken).ConfigureAwait(false);
        var localGeneration = await LocalWrappedKeyGenerationAsync(cancellationToken)
            .ConfigureAwait(false);
        var dirty = await _localStore.GetMetaAsync(
            SyncMetaKeys.KeyMaterialDirty, cancellationToken).ConfigureAwait(false) == "1";
        var remote = marker.KeyMaterial;

        if (remote is not null && remote.WrappedKeyGeneration > localGeneration && !dirty)
        {
            // Password changed on another device after our last
            // alignment. Local meta still unwraps the same diary
            // key; surface the align prompt, never clobber.
            await _localStore.SetMetaAsync(
                SyncMetaKeys.RemoteKeyGenerationSeen,
                remote.WrappedKeyGeneration.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            await _localStore.SetMetaAsync(
                SyncMetaKeys.PasswordChangedElsewhere, "1", cancellationToken)
                .ConfigureAwait(false);
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.NoChange, metrics, LibraryId: marker.LibraryId,
                Diagnostic: "Remote key material is newer; password alignment required.");
        }

        var generation = remote is null
            ? localGeneration
            : Math.Max(localGeneration, remote.WrappedKeyGeneration + (dirty ? 1 : 0));
        var material = await _localStore.GetLocalKeyMaterialAsync(
            deviceId, generation, cancellationToken).ConfigureAwait(false);
        if (material?.TryToMetaRecord() is null)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.EncryptionRequired, metrics,
                LibraryId: marker.LibraryId,
                Diagnostic: "Local diary key material is missing.");
        }

        var alreadyCurrent = remote is not null
            && remote.WrappedKeyGeneration == generation
            && string.Equals(remote.WrappedDiaryKey, material.WrappedDiaryKey, StringComparison.Ordinal)
            && string.Equals(remote.VerificationBlob, material.VerificationBlob, StringComparison.Ordinal)
            && string.Equals(remote.KdfParameters, material.KdfParameters, StringComparison.Ordinal);
        if (alreadyCurrent)
        {
            await _localStore.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null, cancellationToken)
                .ConfigureAwait(false);
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.NoChange, metrics, LibraryId: marker.LibraryId);
        }

        if (remote is not null
            && remote.WrappedKeyGeneration > generation)
        {
            // Concurrent password changes and the remote one is
            // ahead: keep it, flag for the align flow.
            await _localStore.SetMetaAsync(SyncMetaKeys.KeyMaterialConflict, "1", cancellationToken)
                .ConfigureAwait(false);
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.IntegrityStopped, metrics,
                LibraryId: marker.LibraryId,
                Diagnostic: "Concurrent password change; remote key material kept.");
        }

        try
        {
            await _manifestTransport.WriteLibraryMarkerAsync(
                marker with { KeyMaterial = material }, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ManifestDeltaException ex)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.IntegrityStopped, metrics,
                LibraryId: marker.LibraryId,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }
        catch (WebDavSyncException ex) when (ex.IsRetryable)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.RetryableError, metrics,
                LibraryId: marker.LibraryId,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }

        await _localStore.SetMetaAsync(
            SyncMetaKeys.WrappedKeyGeneration,
            generation.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        await _localStore.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null, cancellationToken)
            .ConfigureAwait(false);
        await _localStore.SetMetaAsync(SyncMetaKeys.KeyMaterialConflict, null, cancellationToken)
            .ConfigureAwait(false);
        return new ContentSyncV4Result(
            ContentSyncV4Outcome.Completed, metrics, LibraryId: marker.LibraryId);
    }

    public async Task<ContentSyncV4Result> SyncRoundAsync(CancellationToken cancellationToken = default)
    {
        var metrics = new ContentSyncV4Metrics();
        if (!_session.IsUnlocked)
        {
            return new ContentSyncV4Result(ContentSyncV4Outcome.LockedPaused, metrics, Diagnostic: "Encryption session is locked.");
        }

        if (IsBindingStale())
        {
            return new ContentSyncV4Result(ContentSyncV4Outcome.AbortedByContextChange, metrics, Diagnostic: "Binding generation changed before start.");
        }

        try
        {
            var plaintextCount = await _localStore.CountPlaintextRowsAsync(cancellationToken).ConfigureAwait(false);
            if (plaintextCount > 0)
            {
                return new ContentSyncV4Result(
                    ContentSyncV4Outcome.EncryptionRequired, metrics,
                    Diagnostic: $"{plaintextCount} plaintext rows remain.");
            }

            var marker = await _manifestTransport.ReadLibraryMarkerAsync(cancellationToken).ConfigureAwait(false);
            if (marker is null)
            {
                return new ContentSyncV4Result(
                    ContentSyncV4Outcome.UpgradeRequired, metrics,
                    Diagnostic: "V4 library.json not found.");
            }

            if (marker.SchemaVersion != ContentManifestV4.SchemaVersion
                || !string.Equals(marker.Format, ContentV4LibraryMarker.FormatName, StringComparison.Ordinal))
            {
                return new ContentSyncV4Result(
                    ContentSyncV4Outcome.UpgradeRequired, metrics,
                    Diagnostic: $"Unsupported library marker format/version: {marker.Format} v{marker.SchemaVersion}.");
            }

            if (!string.Equals(marker.KeyFingerprint, _session.SyncKeyFingerprint, StringComparison.Ordinal))
            {
                return new ContentSyncV4Result(
                    ContentSyncV4Outcome.IntegrityStopped, metrics,
                    LibraryId: marker.LibraryId,
                    Diagnostic: "Key fingerprint mismatch with remote library.");
            }

            // Password changed on another device: the marker's
            // wrapped-key generation moved ahead of ours. Flag
            // the align prompt on every round that sees it (the
            // refresh path only runs when THIS device changed
            // the password, so without this the other device
            // never learns). Same diary key — sync continues.
            if (marker.KeyMaterial is { } remoteMaterial
                && await _localStore.GetMetaAsync(
                    SyncMetaKeys.KeyMaterialDirty, cancellationToken)
                    .ConfigureAwait(false) != "1"
                && remoteMaterial.WrappedKeyGeneration
                    > await LocalWrappedKeyGenerationAsync(cancellationToken)
                        .ConfigureAwait(false))
            {
                await _localStore.SetMetaAsync(
                    SyncMetaKeys.RemoteKeyGenerationSeen,
                    remoteMaterial.WrappedKeyGeneration.ToString(
                        System.Globalization.CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
                await _localStore.SetMetaAsync(
                    SyncMetaKeys.PasswordChangedElsewhere, "1",
                    cancellationToken).ConfigureAwait(false);
            }

            await _v4Store.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

            var contextKey = SyncV4ContextKey.Compute(
                _webDavClient.ServerBindingFingerprint,
                marker.LibraryId,
                _session.SyncKeyFingerprint);
            var gate = ContextLocks.GetOrAdd(contextKey, static _ => new SemaphoreSlim(1, 1));

            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await RunRoundCoreAsync(contextKey, marker, metrics, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return new ContentSyncV4Result(ContentSyncV4Outcome.Cancelled, metrics, Diagnostic: "Cancelled.");
        }
        catch (ManifestDeltaException ex)
        {
            return new ContentSyncV4Result(
                ex.Kind == ManifestDeltaErrorKind.HardLimitReached
                    ? ContentSyncV4Outcome.NeedsBaseRefresh
                    : ContentSyncV4Outcome.IntegrityStopped,
                metrics,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }
        catch (WebDavSyncException ex) when (ex.Kind is WebDavErrorKind.TooManyRequests or WebDavErrorKind.LocalBudgetExceeded)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.WaitingForBudget, metrics,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }
        catch (WebDavSyncException ex) when (ex.IsRetryable)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.RetryableError, metrics,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }
        catch (WebDavSyncException ex)
        {
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.IntegrityStopped, metrics,
                Diagnostic: $"{ex.Kind}: {ex.Message}");
        }
        catch (DiaryEncryptionLockedException)
        {
            return new ContentSyncV4Result(ContentSyncV4Outcome.LockedPaused, metrics, Diagnostic: "Session locked mid-round.");
        }
        catch (AttachmentDecryptionException ex)
        {
            // Tampered/plaintext attachment object on the server:
            // explicit integrity stop, nothing landed, never a
            // raw exception escaping the round (2026-12-25
            // formal-switch regression test).
            return new ContentSyncV4Result(
                ContentSyncV4Outcome.IntegrityStopped, metrics,
                Diagnostic: ex.Message);
        }
    }

    private async Task<ContentSyncV4Result> RunRoundCoreAsync(
        string contextKey,
        ContentV4LibraryMarker marker,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        if (CheckAborted(cancellationToken) is { } abort)
        {
            return new ContentSyncV4Result(abort, metrics, marker.LibraryId);
        }

        var ownDeviceId = await _localStore.EnsureDeviceIdAsync(_options.NoBackupDirectory, cancellationToken)
            .ConfigureAwait(false);

        // Reset any orphaned downloading rows left over from a previous process crash.
        await _v4Store.RecoverStuckDownloadingAsync(contextKey, cancellationToken).ConfigureAwait(false);

        // 1. Reconcile own pending commit intent first.
        var pendingIntent = await _v4Store.LoadPendingIntentAsync(contextKey, ownDeviceId, cancellationToken)
            .ConfigureAwait(false);
        if (pendingIntent is not null)
        {
            var reconcileOutcome = await ReconcileOwnCommitIntentAsync(
                contextKey, marker.LibraryId, ownDeviceId, pendingIntent, metrics, cancellationToken)
                .ConfigureAwait(false);
            if (reconcileOutcome is not null)
            {
                return new ContentSyncV4Result(reconcileOutcome.Value, metrics, marker.LibraryId, "Intent reconciliation stopped.");
            }
        }

        // 2. Discover remote roots & check known device completeness.
        var remoteDeviceIds = await _manifestTransport.ListRootDeviceIdsAsync(cancellationToken)
            .ConfigureAwait(false);
        var localDevices = await _v4Store.ListRemoteDevicesAsync(contextKey, cancellationToken)
            .ConfigureAwait(false);
        var localByDevice = localDevices.ToDictionary(d => d.DeviceId, StringComparer.Ordinal);
        var remoteIdSet = new HashSet<string>(remoteDeviceIds, StringComparer.Ordinal);

        foreach (var known in localDevices)
        {
            if (known.ObservedRootRev > 0 && !remoteIdSet.Contains(known.DeviceId))
            {
                return new ContentSyncV4Result(
                    ContentSyncV4Outcome.IntegrityStopped, metrics, marker.LibraryId,
                    $"Known device root missing from server listing: {known.DeviceId}.");
            }
        }

        var changedDevices = new List<(string DeviceId, SyncV4RemoteDeviceState? Local, ContentRootReadResultV4 Remote)>();
        ContentRootReadResultV4? ownRemoteRoot = null;
        long maxObservedPublishSeq = 0;

        foreach (var devId in remoteDeviceIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remote = await _manifestTransport.ReadRootAsync(devId, marker.LibraryId, _session, cancellationToken)
                .ConfigureAwait(false);
            if (remote is null)
            {
                continue;
            }

            if (remote.Root.MaxPublishSeq > maxObservedPublishSeq)
            {
                maxObservedPublishSeq = remote.Root.MaxPublishSeq;
            }

            if (string.Equals(devId, ownDeviceId, StringComparison.Ordinal))
            {
                ownRemoteRoot = remote;
            }

            localByDevice.TryGetValue(devId, out var local);
            if (local is not null && local.ObservedRootRev > 0)
            {
                if (remote.Root.RootRevision < local.ObservedRootRev)
                {
                    return new ContentSyncV4Result(
                        ContentSyncV4Outcome.IntegrityStopped, metrics, marker.LibraryId,
                        $"Root rollback detected for device {devId}: remote {remote.Root.RootRevision} < observed {local.ObservedRootRev}.");
                }

                if (remote.Root.RootRevision == local.ObservedRootRev
                    && !string.Equals(remote.Sha256, local.ObservedRootSha256, StringComparison.Ordinal))
                {
                    return new ContentSyncV4Result(
                        ContentSyncV4Outcome.IntegrityStopped, metrics, marker.LibraryId,
                        $"Root fork detected for device {devId} at revision {remote.Root.RootRevision}.");
                }
            }

            if (local is null
                || remote.Root.RootRevision != local.ObservedRootRev
                || !string.Equals(remote.Sha256, local.ObservedRootSha256, StringComparison.Ordinal)
                || remote.Root.LastDeltaSeq > local.ObservedDeltaSeq)
            {
                changedDevices.Add((devId, local, remote));
            }
        }

        // 3. True zero-deserialization idle fast path (F-01).
        var hasPendingApplies = await _v4Store.HasPendingAppliesAsync(contextKey, cancellationToken)
            .ConfigureAwait(false);
        var pendingLocalCount = await _localStore.PendingCountAsync(cancellationToken).ConfigureAwait(false);
        var uncoveredSnapCount = _options.EnableSnapshots
            ? await _v4Store.CountSnapshotUncoveredAsync(contextKey, ownDeviceId, cancellationToken).ConfigureAwait(false)
            : 0;
        metrics.SnapshotUncoveredCount = uncoveredSnapCount;
        var needsSnapshotMaintenance = _options.EnableSnapshots
            && uncoveredSnapCount >= _options.SnapshotPolicy.DeltaThreshold;

        if (changedDevices.Count == 0
            && !hasPendingApplies
            && pendingLocalCount == 0
            && pendingIntent is null
            && !needsSnapshotMaintenance
            && !_options.ForcePrepareScan)
        {
            return new ContentSyncV4Result(ContentSyncV4Outcome.NoChange, metrics, marker.LibraryId);
        }

        // 4. Receive new base/deltas (network waits never hold SQLite write transactions).
        foreach (var (devId, local, remote) in changedDevices)
        {
            if (CheckAborted(cancellationToken) is { } abortRecv)
            {
                return new ContentSyncV4Result(abortRecv, metrics, marker.LibraryId);
            }

            await ReceiveDeviceChangesAsync(
                contextKey, marker.LibraryId, devId, local, remote, metrics, cancellationToken)
                .ConfigureAwait(false);
        }

        // 5. Apply pending queue (resumes cleanly even when remote root is unchanged — F-15/F-16).
        await ApplyPendingQueueAsync(
            contextKey, marker.LibraryId, ownDeviceId, metrics, cancellationToken)
            .ConfigureAwait(false);

        // 6. Prepare & publish dirty local changes in bounded incremental batches (never full-scans on 1 edit!).
        var pushedAny = false;
        var blockedKeys = new HashSet<(string ObjectType, string ObjectId)>();
        var currentOwnRoot = ownRemoteRoot;
        var currentMaxPubSeq = maxObservedPublishSeq;
        var forceScanDone = false;

        while (true)
        {
            var needScan = _options.ForcePrepareScan && !forceScanDone;
            var remainingDirty = await _localStore.PendingCountAsync(cancellationToken).ConfigureAwait(false);
            if (!needScan && remainingDirty == 0)
            {
                break;
            }

            if (CheckAborted(cancellationToken) is { } abortPrep)
            {
                return new ContentSyncV4Result(abortPrep, metrics, marker.LibraryId);
            }

            SyncPrepareResult prepare;
            if (needScan)
            {
                prepare = await _localStore.PrepareAsync(_session, ownDeviceId, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                metrics.FullScanObjectsVisited += prepare.Objects.Count;
                metrics.FullMergesExecuted++;
                forceScanDone = true;
            }
            else
            {
                prepare = await _localStore.PrepareDirtyAsync(
                    _session, ownDeviceId, Math.Max(1, _options.PrepareBatchSize), cancellationToken)
                    .ConfigureAwait(false);
                metrics.DirtyPreparedObjects += prepare.Objects.Count;
            }

            // Exclude any entries flagged with missing attachments by PrepareAsync/PrepareDirtyAsync
            // unless remote verification in PublishLocalBatchAsync succeeds.
            var missingByEntryId = new HashSet<Guid>(prepare.MissingAttachments.Select(m => m.EntryId));

            var dirtyObjects = prepare.Objects
                .Where(o => o.Dirty && !blockedKeys.Contains((o.ObjectType, o.ObjectId)))
                .ToList();
            var localTombstones = await _localStore.LoadTombstonesAsync(cancellationToken).ConfigureAwait(false);
            var dirtyTombstones = (await FindDirtyTombstonesAsync(localTombstones, cancellationToken)
                .ConfigureAwait(false))
                .Where(t => !blockedKeys.Contains((t.ObjectType, t.ObjectId)))
                .ToList();

            if (dirtyObjects.Count == 0 && dirtyTombstones.Count == 0)
            {
                break;
            }

            var (publishOutcome, updatedRoot, updatedMaxPubSeq, newlyBlocked, needsReArbitration) =
                await PublishLocalBatchesAsync(
                    contextKey, marker.LibraryId, ownDeviceId, currentOwnRoot, currentMaxPubSeq,
                    dirtyObjects, dirtyTombstones, missingByEntryId, metrics, cancellationToken)
                    .ConfigureAwait(false);

            currentOwnRoot = updatedRoot;
            currentMaxPubSeq = Math.Max(currentMaxPubSeq, updatedMaxPubSeq);
            foreach (var bk in newlyBlocked)
            {
                blockedKeys.Add(bk);
            }

            if (publishOutcome == ContentSyncV4Outcome.Completed)
            {
                pushedAny = true;
            }
            else if (publishOutcome != ContentSyncV4Outcome.NoChange)
            {
                return new ContentSyncV4Result(publishOutcome, metrics, marker.LibraryId);
            }

            // Re-arbitrate any published keys where other devices also have authored candidates.
            if (needsReArbitration)
            {
                await ApplyPendingQueueAsync(
                    contextKey, marker.LibraryId, ownDeviceId, metrics, cancellationToken)
                    .ConfigureAwait(false);
            }

            // If a full batch made no progress (all remaining dirty items are blocked), stop loop cleanly.
            if (publishOutcome == ContentSyncV4Outcome.NoChange)
            {
                break;
            }

            // Stop looping unless this was a full bulk-drain batch that actually made progress.
            // This prevents infinite loops on stubborn tombstones and preserves F-07 semantics
            // (a mid-commit edit v2 stays Dirty=1 for the next round instead of being swept up).
            var remainingAfter = await _localStore.PendingCountAsync(cancellationToken).ConfigureAwait(false);
            var shouldContinueDrain = !needScan
                                      && remainingDirty > Math.Max(1, _options.PrepareBatchSize)
                                      && remainingAfter < remainingDirty
                                      && remainingAfter > 0;
            if (!shouldContinueDrain)
            {
                break;
            }
        }

        // 7. Cross-round persistent cumulative snapshot maintenance (runs even with no new edits!).
        if (_options.EnableSnapshots)
        {
            await TryMaintainPersistentSnapshotAsync(
                contextKey, marker.LibraryId, ownDeviceId, metrics, cancellationToken)
                .ConfigureAwait(false);
        }

        var finalRemainingDirty = await _localStore.PendingCountAsync(cancellationToken).ConfigureAwait(false);
        var finalHasPendingApplies = await _v4Store.HasPendingAppliesAsync(contextKey, cancellationToken).ConfigureAwait(false);
        metrics.RemainingDirtyCount = finalRemainingDirty;
        metrics.PendingApplyCount = finalHasPendingApplies
            ? (await _v4Store.LoadPendingAppliesAsync(contextKey, 1000, cancellationToken).ConfigureAwait(false)).Count
            : 0;

        var hasIncompleteWork = metrics.SkippedMissingAttachmentObjects > 0
                                || metrics.SkippedOversizedObjects > 0
                                || finalHasPendingApplies
                                || (finalRemainingDirty > 0 && blockedKeys.Count > 0);

        var didWork = pushedAny || metrics.PulledCount > 0 || metrics.TombstonesApplied > 0
                      || metrics.EmptyBatchesCompleted > 0 || metrics.IntentsReconciled > 0
                      || metrics.BaseRefreshes > 0 || metrics.ProcessedIdCount > 0
                      || metrics.SnapshotPublishesSucceeded > 0;

        ContentSyncV4Outcome finalOutcome;
        string? diagnostic = null;
        if (hasIncompleteWork)
        {
            finalOutcome = ContentSyncV4Outcome.PartialCompleted;
            var parts = new List<string>();
            if (metrics.SkippedMissingAttachmentObjects > 0)
            {
                parts.Add($"missing_attachments={metrics.MissingAttachmentFileCount} entries={metrics.SkippedMissingAttachmentObjects}");
            }

            if (metrics.SkippedOversizedObjects > 0)
            {
                parts.Add($"oversized={metrics.SkippedOversizedObjects}");
            }

            if (metrics.PendingApplyCount > 0)
            {
                parts.Add($"pending_applies={metrics.PendingApplyCount}");
            }

            if (finalRemainingDirty > 0)
            {
                parts.Add($"remaining_dirty={finalRemainingDirty}");
            }

            diagnostic = string.Join("; ", parts);
        }
        else
        {
            finalOutcome = didWork
                ? ContentSyncV4Outcome.Completed
                : ContentSyncV4Outcome.NoChange;
        }

        ReportProgress(
            finalOutcome == ContentSyncV4Outcome.PartialCompleted ? "partial" : "done",
            completed: metrics.PushedCount + metrics.PulledCount + metrics.TombstonesApplied,
            total: null,
            remaining: finalRemainingDirty + metrics.PendingApplyCount,
            missingAttachments: metrics.MissingAttachmentFileCount,
            bytesUp: metrics.BytesUploaded,
            bytesDown: metrics.BytesDownloaded,
            message: diagnostic);

        return new ContentSyncV4Result(finalOutcome, metrics, marker.LibraryId, diagnostic);
    }

    private void ReportProgress(
        string stage,
        int completed,
        int? total,
        int remaining,
        int missingAttachments,
        long bytesUp,
        long bytesDown,
        TimeSpan? retryAfter = null,
        string? message = null)
    {
        try
        {
            _options.ProgressCallback?.Invoke(new ContentSyncV4Progress(
                stage, completed, total, remaining, missingAttachments, bytesUp, bytesDown, retryAfter, message));
        }
        catch
        {
            // UI/observer callback errors must never corrupt sync state.
        }
    }

    // ---- Step 1: Commit intent reconciliation (§10.1) ----

    private async Task<ContentSyncV4Outcome?> ReconcileOwnCommitIntentAsync(
        string contextKey,
        string libraryId,
        string ownDeviceId,
        SyncV4CommitIntentRow intent,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        var remote = await _manifestTransport.ReadRootAsync(ownDeviceId, libraryId, _session, cancellationToken)
            .ConfigureAwait(false);

        // Pre-manifest crash recovery (Preparing / BodiesUploaded):
        // No delta/root was ever fabricated or published yet, and Dirty was never cleared.
        // Verify remote predecessor integrity, clean up old staging files, mark intent closed,
        // and let the current round naturally re-plan — already-uploaded immutable objects
        // are safely reused/verified instead of corrupting or losing state.
        if (string.Equals(intent.Status, SyncV4IntentStatus.Preparing, StringComparison.Ordinal)
            || string.Equals(intent.Status, SyncV4IntentStatus.BodiesUploaded, StringComparison.Ordinal))
        {
            if (intent.PrevRootRev > 0 && remote is null)
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            if (remote is not null && remote.Root.RootRevision < intent.PrevRootRev)
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            if (intent.PrevRootRev > 0 && remote is not null
                && !string.Equals(remote.Sha256, intent.PrevRootSha256, StringComparison.Ordinal))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            // Verify every artifact the crashed batch recorded in
            // PhaseJson. Byte-identical remote objects are
            // remembered so the deterministic re-plan below
            // reuses them instead of re-encrypting/re-uploading;
            // a different object at a content-addressed path is
            // an integrity stop, never an overwrite. Missing
            // objects simply re-upload in the re-plan.
            var artifactCheck = await VerifyPhaseArtifactsAsync(
                intent.PhaseJson, metrics, cancellationToken).ConfigureAwait(false);
            if (artifactCheck is { } stopOutcome)
            {
                return stopOutcome;
            }

            CleanupPhaseStagingFiles(intent.PhaseJson);
            await _v4Store.UpdateCommitIntentStatusAsync(
                contextKey, intent.IntentId, SyncV4IntentStatus.Acked, cancellationToken).ConfigureAwait(false);
            await _v4Store.ClearAcknowledgedIntentsAsync(contextKey, ownDeviceId, cancellationToken).ConfigureAwait(false);
            metrics.IntentsReconciled++;
            return null;
        }

        if (remote is not null && string.Equals(remote.Sha256, intent.RootSha256, StringComparison.Ordinal))
        {
            // Target root already committed (lost response case — F-06): confirm directly without re-upload.
            await ConfirmIntentLocallyAsync(contextKey, ownDeviceId, intent, cancellationToken)
                .ConfigureAwait(false);
            metrics.IntentsReconciled++;
            return null;
        }

        if (remote is not null && remote.Root.RootRevision == intent.TargetRootRev
            && !string.Equals(remote.Sha256, intent.RootSha256, StringComparison.Ordinal))
        {
            // Same revision, different bytes: device-id clone / fork!
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        if (remote is not null && remote.Root.RootRevision > intent.TargetRootRev)
        {
            // Check if the newer root provably includes this intent's delta or base.
            var includesDelta = !string.IsNullOrEmpty(intent.DeltaSha256)
                && remote.Root.Deltas.Any(d => string.Equals(d.Sha256, intent.DeltaSha256, StringComparison.Ordinal));
            var includesBase = !string.IsNullOrEmpty(intent.BaseSha256)
                && remote.Root.BaseRef is { } br
                && string.Equals(br.Sha256, intent.BaseSha256, StringComparison.Ordinal);

            if (includesDelta || includesBase)
            {
                await ConfirmIntentLocallyAsync(contextKey, ownDeviceId, intent, cancellationToken)
                    .ConfigureAwait(false);
                metrics.IntentsReconciled++;
                return null;
            }

            // Cannot prove inclusion -> stop to prevent silent overwrite.
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        if (intent.PrevRootRev > 0 && remote is null)
        {
            // Previous root vanished unexpectedly.
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        if (remote is not null && remote.Root.RootRevision < intent.PrevRootRev)
        {
            // Rollback detected.
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        if (intent.PrevRootRev > 0 && remote is not null
            && !string.Equals(remote.Sha256, intent.PrevRootSha256, StringComparison.Ordinal))
        {
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        // Predecessor matches (or first-create confirmed absent): replay EXACT staged bytes (F-05).
        if (!File.Exists(intent.StagedRootPath))
        {
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        var rootBytes = await File.ReadAllBytesAsync(intent.StagedRootPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(SyncKeyDerivation.Sha256Hex(rootBytes), intent.RootSha256, StringComparison.Ordinal))
        {
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        if (!string.IsNullOrEmpty(intent.StagedBasePath) && !string.IsNullOrEmpty(intent.BaseSha256))
        {
            if (!File.Exists(intent.StagedBasePath))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            var baseBytes = await File.ReadAllBytesAsync(intent.StagedBasePath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(SyncKeyDerivation.Sha256Hex(baseBytes), intent.BaseSha256, StringComparison.Ordinal))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            var rootObj = ContentManifestV4.ParseAndVerifyRoot(
                rootBytes, libraryId, _session.SyncKeyFingerprint, ownDeviceId, _session, _options.ManifestLimits);
            if (rootObj.BaseRef is null || !string.Equals(rootObj.BaseRef.Sha256, intent.BaseSha256, StringComparison.Ordinal))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            await _manifestTransport.UploadImmutableBaseAndVerifyAsync(
                ownDeviceId, rootObj.BaseRef, baseBytes, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrEmpty(intent.StagedDeltaPath) && !string.IsNullOrEmpty(intent.DeltaSha256))
        {
            if (!File.Exists(intent.StagedDeltaPath))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            var deltaBytes = await File.ReadAllBytesAsync(intent.StagedDeltaPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(SyncKeyDerivation.Sha256Hex(deltaBytes), intent.DeltaSha256, StringComparison.Ordinal))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            var rootObj = ContentManifestV4.ParseAndVerifyRoot(
                rootBytes, libraryId, _session.SyncKeyFingerprint, ownDeviceId, _session, _options.ManifestLimits);
            var dref = rootObj.Deltas.FirstOrDefault(d => string.Equals(d.Sha256, intent.DeltaSha256, StringComparison.Ordinal));
            if (dref is null)
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            await _manifestTransport.UploadImmutableDeltaAndVerifyAsync(
                ownDeviceId, dref, deltaBytes, cancellationToken).ConfigureAwait(false);
            await _v4Store.UpdateCommitIntentStatusAsync(
                contextKey, intent.IntentId, SyncV4IntentStatus.DeltaUploaded, cancellationToken).ConfigureAwait(false);
        }

        // Final predecessor check before root PUT.
        var recheck = await _manifestTransport.ReadRootAsync(ownDeviceId, libraryId, _session, cancellationToken)
            .ConfigureAwait(false);
        if (intent.PrevRootRev == 0 ? recheck is not null
            : recheck is null || !string.Equals(recheck.Sha256, intent.PrevRootSha256, StringComparison.Ordinal))
        {
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        await _manifestTransport.UploadRootAndVerifyAsync(ownDeviceId, rootBytes, intent.RootSha256, cancellationToken)
            .ConfigureAwait(false);
        await _v4Store.UpdateCommitIntentStatusAsync(
            contextKey, intent.IntentId, SyncV4IntentStatus.RootPublished, cancellationToken).ConfigureAwait(false);

        await ConfirmIntentLocallyAsync(contextKey, ownDeviceId, intent, cancellationToken)
            .ConfigureAwait(false);
        metrics.IntentsReconciled++;
        return null;
    }

    private async Task ConfirmIntentLocallyAsync(
        string contextKey,
        string ownDeviceId,
        SyncV4CommitIntentRow intent,
        CancellationToken cancellationToken)
    {
        var versions = intent.ParseCommittedVersions();
        var descriptorsToMark = versions
            .Where(v => !v.IsTombstone)
            .Select(v => v.ToDescriptor())
            .ToList();

        if (descriptorsToMark.Count > 0)
        {
            await _localStore.MarkSyncedAsync(descriptorsToMark, cancellationToken).ConfigureAwait(false);
        }

        // Mark tombstone SyncState rows as clean if still dirty.
        var tombstones = versions.Where(v => v.IsTombstone).ToList();
        if (tombstones.Count > 0)
        {
            var tombKeys = tombstones.Select(t => (t.ObjectType, t.ObjectId)).ToList();
            var states = await _localStore.LoadSyncStatesForKeysAsync(tombKeys, cancellationToken).ConfigureAwait(false);
            var cleanList = new List<SyncObjectDescriptor>();
            foreach (var t in tombstones)
            {
                var st = states.FirstOrDefault(s =>
                    string.Equals(s.ObjectType, t.ObjectType, StringComparison.Ordinal)
                    && string.Equals(s.ObjectId, t.ObjectId, StringComparison.Ordinal));
                if (st is not null && st.Dirty && string.Equals(st.ChangeKind, "tombstone", StringComparison.Ordinal))
                {
                    cleanList.Add(new SyncObjectDescriptor
                    {
                        ObjectType = t.ObjectType,
                        ObjectId = t.ObjectId,
                        SemanticHash = st.SemanticHash ?? t.SemanticHash,
                        EditHlc = t.EditHlc,
                        DeviceId = t.DeviceId,
                    });
                }
            }

            if (cleanList.Count > 0)
            {
                await _localStore.MarkSyncedAsync(cleanList, cancellationToken).ConfigureAwait(false);
            }
        }

        // Update own observed watermark to the confirmed root.
        await _v4Store.UpdateObservedRootAsync(
            contextKey, ownDeviceId, intent.TargetRootRev, intent.RootSha256, retired: false, cancellationToken)
            .ConfigureAwait(false);

        await _v4Store.UpdateCommitIntentStatusAsync(
            contextKey, intent.IntentId, SyncV4IntentStatus.Acked, cancellationToken).ConfigureAwait(false);

        // Safe cleanup of staging files after confirmation.
        CleanupPhaseStagingFiles(intent.PhaseJson);
        TryDeleteFile(intent.StagedDeltaPath);
        TryDeleteFile(intent.StagedBasePath);
        TryDeleteFile(intent.StagedRootPath);
        await _v4Store.ClearAcknowledgedIntentsAsync(contextKey, ownDeviceId, cancellationToken).ConfigureAwait(false);
    }

    private sealed record PhaseArtifact(string Kind, string Path, long Length, string Sha256);

    private static string SerializePhaseMetadata(
        string phase,
        string contextKey,
        string deviceId,
        IReadOnlyList<string> stagedFiles,
        IReadOnlyList<PhaseArtifact> artifacts)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("phase", phase);
            writer.WriteString("contextKey", contextKey);
            writer.WriteString("deviceId", deviceId);
            writer.WriteNumber("artifactCount", artifacts.Count);
            writer.WritePropertyName("artifacts");
            writer.WriteStartArray();
            foreach (var artifact in artifacts)
            {
                writer.WriteStartObject();
                writer.WriteString("kind", artifact.Kind);
                writer.WriteString("path", artifact.Path);
                writer.WriteNumber("len", artifact.Length);
                writer.WriteString("sha256", artifact.Sha256);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WritePropertyName("stagedFiles");
            writer.WriteStartArray();
            foreach (var sf in stagedFiles)
            {
                writer.WriteStringValue(sf);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void CleanupPhaseStagingFiles(string? phaseJson)
    {
        if (string.IsNullOrWhiteSpace(phaseJson))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(phaseJson);
            if (doc.RootElement.TryGetProperty("stagedFiles", out var files)
                && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in files.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        TryDeleteFile(el.GetString());
                    }
                }
            }
        }
        catch
        {
            // Best-effort cleanup of staging metadata.
        }
    }

    /// <summary>
    /// GET-verifies the artifacts a crashed Preparing /
    /// BodiesUploaded intent recorded. Returns an integrity
    /// stop when a content-addressed path holds different
    /// bytes; otherwise records verified (path, sha) pairs for
    /// reuse and returns null. Old intents without an artifact
    /// list verify nothing and re-plan as before.
    /// </summary>
    private async Task<ContentSyncV4Outcome?> VerifyPhaseArtifactsAsync(
        string? phaseJson,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(phaseJson))
        {
            return null;
        }

        List<PhaseArtifact> artifacts;
        try
        {
            using var doc = JsonDocument.Parse(phaseJson);
            if (!doc.RootElement.TryGetProperty("artifacts", out var array)
                || array.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            artifacts = [];
            foreach (var el in array.EnumerateArray())
            {
                var path = el.GetProperty("path").GetString();
                var sha = el.GetProperty("sha256").GetString();
                var len = el.GetProperty("len").GetInt64();
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sha)
                    || len <= 0
                    || !path.StartsWith("shiguang-sync/", StringComparison.Ordinal)
                    || path.Contains("..", StringComparison.Ordinal))
                {
                    return ContentSyncV4Outcome.IntegrityStopped;
                }

                if (len > 256L * 1024 * 1024)
                {
                    // Very large attachment: skip the recovery
                    // GET (bounded memory); the re-plan re-uploads
                    // through the normal create-only + read-back
                    // path instead of trusting an unverified copy.
                    continue;
                }

                artifacts.Add(new PhaseArtifact(
                    el.TryGetProperty("kind", out var kind)
                        ? kind.GetString() ?? ""
                        : "",
                    path, len, sha));
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
                                       or KeyNotFoundException or FormatException)
        {
            return ContentSyncV4Outcome.IntegrityStopped;
        }

        foreach (var artifact in artifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WebDavGetResult remote;
            try
            {
                remote = await _webDavClient.GetBoundedAsync(
                    artifact.Path, (int)artifact.Length, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
            {
                continue;
            }
            catch (WebDavSizeLimitException)
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            if (remote.Content.Length != artifact.Length
                || !string.Equals(
                    SyncKeyDerivation.Sha256Hex(remote.Content),
                    artifact.Sha256, StringComparison.Ordinal))
            {
                return ContentSyncV4Outcome.IntegrityStopped;
            }

            _recoveredVerified.Add((artifact.Path, artifact.Sha256));
            metrics.IntentsReconciled++;
        }

        return null;
    }

    private static async Task WriteFileAtomicAsync(
        string targetPath, byte[] bytes, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = targetPath + $".tmp-{Guid.NewGuid():N}";
        await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
        File.Move(tmp, targetPath, overwrite: true);
    }

    // ---- Step 4: Receive remote base & deltas ----

    private async Task ReceiveDeviceChangesAsync(
        string contextKey,
        string libraryId,
        string devId,
        SyncV4RemoteDeviceState? local,
        ContentRootReadResultV4 remote,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        var currentBaseGen = local?.AppliedBaseGen ?? 0;
        var observedSeq = local?.ObservedDeltaSeq ?? 0;

        if (remote.Root.BaseRef is { } baseRef && baseRef.Generation != currentBaseGen)
        {
            var baseManifest = await _manifestTransport.ReadBaseAsync(
                devId, baseRef, libraryId, _session, cancellationToken).ConfigureAwait(false);
            metrics.DescriptorsDeserialized += baseManifest.Descriptors.Count + baseManifest.Tombstones.Count;

            _options.FaultHook?.Invoke("after_base_download_before_replace");

            var candidates = new List<SyncV4CandidateRow>(baseManifest.Descriptors.Count + baseManifest.Tombstones.Count);
            foreach (var d in baseManifest.Descriptors)
            {
                candidates.Add(SyncV4CandidateRow.FromDescriptor(contextKey, devId, baseRef.Generation, baseRef.BaseSeq, d));
            }

            foreach (var t in baseManifest.Tombstones)
            {
                candidates.Add(SyncV4CandidateRow.FromTombstone(contextKey, devId, baseRef.Generation, baseRef.BaseSeq, t));
            }

            if (CheckAborted(cancellationToken) is { })
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var hasTrailingDeltas = remote.Root.Deltas.Any(d => d.Seq > baseRef.BaseSeq);
            var obsRev = hasTrailingDeltas ? (local?.ObservedRootRev ?? 0) : remote.Root.RootRevision;
            var obsSha = hasTrailingDeltas ? (local?.ObservedRootSha256 ?? "") : remote.Sha256;

            await _v4Store.ReplaceBaseCandidatesAndEnqueueAsync(
                contextKey, devId, baseRef.Generation, baseRef.BaseSeq,
                obsRev, obsSha, remote.Root.Retired, candidates, cancellationToken)
                .ConfigureAwait(false);

            currentBaseGen = baseRef.Generation;
            observedSeq = Math.Max(observedSeq, baseRef.BaseSeq);
        }

        // Validate contiguous delta sequence before reading.
        if (remote.Root.LastDeltaSeq > observedSeq)
        {
            var expectedNext = observedSeq + 1;
            var firstNeeded = remote.Root.Deltas.FirstOrDefault(d => d.Seq > observedSeq);
            if (firstNeeded is null || firstNeeded.Seq != expectedNext)
            {
                throw new ManifestDeltaException(
                    ManifestDeltaErrorKind.DeltaGap,
                    $"Delta gap for device {devId}: expected seq {expectedNext}, found {firstNeeded?.Seq.ToString() ?? "none"}.");
            }

            var neededDeltas = remote.Root.Deltas.Where(d => d.Seq > observedSeq).OrderBy(d => d.Seq).ToList();
            for (var i = 0; i < neededDeltas.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dref = neededDeltas[i];
                var delta = await _manifestTransport.ReadDeltaAsync(
                    devId, dref, libraryId, _session, cancellationToken).ConfigureAwait(false);
                metrics.DescriptorsDeserialized += delta.Upserts.Count + delta.Tombstones.Count;

                var candidates = new List<SyncV4CandidateRow>(delta.Upserts.Count + delta.Tombstones.Count);
                foreach (var d in delta.Upserts)
                {
                    candidates.Add(SyncV4CandidateRow.FromDescriptor(contextKey, devId, currentBaseGen, dref.Seq, d));
                }

                foreach (var t in delta.Tombstones)
                {
                    candidates.Add(SyncV4CandidateRow.FromTombstone(contextKey, devId, currentBaseGen, dref.Seq, t));
                }

                if (CheckAborted(cancellationToken) is { })
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                var isLast = i == neededDeltas.Count - 1;
                var obsRev = isLast ? remote.Root.RootRevision : (local?.ObservedRootRev ?? 0);
                var obsSha = isLast ? remote.Sha256 : (local?.ObservedRootSha256 ?? "");

                await _v4Store.ApplyDeltaBatchAndEnqueueAsync(
                    contextKey, devId, currentBaseGen, dref.Seq,
                    obsRev, obsSha, remote.Root.Retired, candidates, cancellationToken)
                    .ConfigureAwait(false);

                _options.FaultHook?.Invoke($"after_delta_received:{dref.Seq}");
            }
        }
        else if (local is null
                 || remote.Root.RootRevision != local.ObservedRootRev
                 || !string.Equals(remote.Sha256, local.ObservedRootSha256, StringComparison.Ordinal))
        {
            await _v4Store.UpdateObservedRootAsync(
                contextKey, devId, remote.Root.RootRevision, remote.Sha256, remote.Root.Retired, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    // ---- Step 5: Apply pending queue ----

    private async Task ApplyPendingQueueAsync(
        string contextKey,
        string libraryId,
        string ownDeviceId,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        var pending = await _v4Store.LoadPendingAppliesAsync(
            contextKey, _options.PendingBatchSize, cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return;
        }

        // Complete empty-batch sentinels immediately so contiguous watermarks advance.
        var realPending = new List<SyncV4PendingApplyRow>(pending.Count);
        foreach (var row in pending)
        {
            if (string.Equals(row.ObjectType, SyncV4PendingStatus.EmptyBatchObjectType, StringComparison.Ordinal)
                && string.Equals(row.ObjectId, SyncV4PendingStatus.EmptyBatchObjectId, StringComparison.Ordinal))
            {
                await _v4Store.CompletePendingAndAdvanceWatermarkAsync(row, cancellationToken).ConfigureAwait(false);
                metrics.EmptyBatchesCompleted++;
                continue;
            }

            realPending.Add(row);
        }

        if (realPending.Count == 0)
        {
            return;
        }

        await _v4Store.MarkPendingDownloadingAsync(realPending, cancellationToken).ConfigureAwait(false);

        var distinctKeys = realPending
            .Select(p => (p.ObjectType, p.ObjectId))
            .Distinct()
            .ToList();
        metrics.ProcessedIdCount += distinctKeys.Count;

        var candidates = await _v4Store.LoadCandidatesForKeysAsync(contextKey, distinctKeys, cancellationToken)
            .ConfigureAwait(false);
        var candidatesByKey = candidates
            .GroupBy(c => (c.ObjectType, c.ObjectId))
            .ToDictionary(g => g.Key, g => g.ToList());

        var localTombstones = await _localStore.LoadTombstonesForKeysAsync(distinctKeys, cancellationToken).ConfigureAwait(false);
        var localStates = (await _localStore.LoadSyncStatesForKeysAsync(distinctKeys, cancellationToken).ConfigureAwait(false))
            .ToDictionary(s => (s.ObjectType, s.ObjectId));

        var pendingByKey = realPending
            .GroupBy(p => (p.ObjectType, p.ObjectId))
            .ToDictionary(g => g.Key, g => g.ToList());

        var bodyToPull = new List<(SyncObjectDescriptor Descriptor, ContentPackV4Loc Location, List<SyncV4PendingApplyRow> Rows)>();

        foreach (var key in distinctKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rows = pendingByKey[key];
            candidatesByKey.TryGetValue(key, out var keyCandidates);
            keyCandidates ??= [];

            // 1. Terminal tombstone check (always wins over any descriptor seq).
            var tombCand = keyCandidates.FirstOrDefault(c => c.IsTombstone);
            var localTomb = localTombstones.FirstOrDefault(t =>
                string.Equals(t.ObjectType, key.ObjectType, StringComparison.Ordinal)
                && string.Equals(t.ObjectId, key.ObjectId, StringComparison.Ordinal));
            if (tombCand is not null || localTomb is not null)
            {
                if (tombCand is not null && localTomb is null)
                {
                    await _localStore.ApplyTombstoneAsync(tombCand.ToTombstoneRecord(), cancellationToken)
                        .ConfigureAwait(false);
                    metrics.TombstonesApplied++;
                }

                await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // 2. Reduce descriptors using existing SyncMergeCore rules.
            var descList = keyCandidates.Select(c => c.ToSyncDescriptor()).ToList();
            localStates.TryGetValue(key, out var localState);
            if (descList.Count == 0)
            {
                // Vanished candidate with no remaining authors: vanished != deleted.
                await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var reduced = SyncMergeCore.ReduceCandidates(descList, localState?.LastSyncedHash);
            var winner = reduced.Remote;
            if (winner is null)
            {
                await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Skip if local already holds this version or is a local dirty winner.
            if (localState is not null)
            {
                var cls = SyncMergeCore.Classify(
                    localState.SemanticHash, localState.LastSyncedHash, winner.SemanticHash);
                if (cls is MergeClassification.NoChange or MergeClassification.ConvergedBothChanged)
                {
                    if (cls == MergeClassification.ConvergedBothChanged && localState.Dirty)
                    {
                        await _localStore.MarkSyncedAsync([winner], cancellationToken).ConfigureAwait(false);
                    }

                    await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (cls == MergeClassification.FastForwardPush)
                {
                    await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (cls == MergeClassification.Conflict && localState.SemanticHash is not null)
                {
                    var localDesc = new SyncObjectDescriptor
                    {
                        ObjectType = key.ObjectType,
                        ObjectId = key.ObjectId,
                        SemanticHash = localState.SemanticHash,
                        DeviceId = ownDeviceId,
                    };
                    if (SyncMergeCore.IsAncestorOf(winner.SemanticHash, localDesc))
                    {
                        await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
            }

            // 3. Inline object vs body object.
            if (ContentPackV4Paths.IsInlineObjectType(winner.ObjectType))
            {
                if (CheckAborted(cancellationToken) is { })
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                await _localStore.ApplyRemoteObjectAsync(
                    winner, versionFileBytes: null, new Dictionary<string, byte[]>(), _session, cancellationToken)
                    .ConfigureAwait(false);
                metrics.PulledCount++;
                await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
                _options.FaultHook?.Invoke($"after_apply:{winner.ObjectId}");
            }
            else
            {
                var winCand = keyCandidates.FirstOrDefault(c =>
                    !c.IsTombstone
                    && string.Equals(c.SemanticHash, winner.SemanticHash, StringComparison.Ordinal)
                    && c.LocJson is not null);
                var loc = winCand?.ParseLocation();
                if (loc is null || !loc.IsWellFormed())
                {
                    foreach (var r in rows)
                    {
                        await _v4Store.RecordPendingFailureAsync(r, "InvalidLocation", cancellationToken)
                            .ConfigureAwait(false);
                    }

                    continue;
                }

                bodyToPull.Add((winner, loc, rows));
            }
        }

        if (bodyToPull.Count == 0)
        {
            return;
        }

        // Optional disposable snapshot probe when pulls >= threshold.
        var snapshotHits = new Dictionary<ContentSnapshotWinnerKey, byte[]>();
        if (_options.EnableSnapshots && bodyToPull.Count >= _options.SnapshotPolicy.ProbeMinPulls)
        {
            try
            {
                var snapStateStore = _v4Store.CreateSnapshotStateStore(
                    contextKey, _webDavClient.ServerBindingFingerprint, _session.SyncKeyFingerprint);
                var snapStore = new ContentSnapshotV4Store(
                    _webDavClient, _session, libraryId, ownDeviceId, snapStateStore, _options.SnapshotPolicy);
                var keys = bodyToPull
                    .Select(b => new ContentSnapshotWinnerKey(b.Descriptor.ObjectType, b.Descriptor.ObjectId, b.Descriptor.SemanticHash))
                    .ToList();
                var snapResult = await snapStore.TryLoadObjectsAsync(keys, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                snapshotHits = snapResult.Hits;
                metrics.SnapshotHits += snapResult.Hits.Count;
                metrics.SnapshotFallbacks += snapResult.FallbackItems;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WebDavSyncException ex) when (ex.Kind is WebDavErrorKind.Unauthorized or WebDavErrorKind.Forbidden or WebDavErrorKind.TooManyRequests)
            {
                throw;
            }
            catch
            {
                // Snapshot is disposable acceleration only; fall back to authoritative loc.
                metrics.SnapshotFallbacks += bodyToPull.Count;
            }
        }

        // Apply snapshot hits first (serialized SQLite writes).
        var fallbackQueue = new List<(SyncObjectDescriptor Descriptor, ContentPackV4Loc Location, List<SyncV4PendingApplyRow> Rows)>();
        var requestMap = new Dictionary<(string Type, string Id), (SyncObjectDescriptor Descriptor, List<SyncV4PendingApplyRow> Rows)>();

        foreach (var item in bodyToPull)
        {
            var wkey = new ContentSnapshotWinnerKey(item.Descriptor.ObjectType, item.Descriptor.ObjectId, item.Descriptor.SemanticHash);
            if (snapshotHits.TryGetValue(wkey, out var snapBytes))
            {
                await ApplyPulledBodyWithReArbitrationAsync(
                    item.Descriptor, snapBytes, item.Rows, metrics, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                fallbackQueue.Add(item);
                requestMap[(item.Descriptor.ObjectType, item.Descriptor.ObjectId)] = (item.Descriptor, item.Rows);
            }
        }

        if (fallbackQueue.Count == 0)
        {
            return;
        }

        // Stream remaining authoritative body objects with pack dedup and serialized SQLite apply lock.
        var readRequests = fallbackQueue
            .Select(f => new ContentPackReadRequest(f.Descriptor.ObjectType, f.Descriptor.ObjectId, f.Descriptor.SemanticHash, f.Location))
            .ToList();
        var applyLock = new SemaphoreSlim(1, 1);

        await _packStore.ReadObjectsStreamingAsync(
            readRequests,
            async (readResult, ct) =>
            {
                var key = (readResult.Request.ObjectType, readResult.Request.ObjectId);
                if (!requestMap.TryGetValue(key, out var entry))
                {
                    return;
                }

                await applyLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!readResult.Succeeded || readResult.Payload is null)
                    {
                        foreach (var r in entry.Rows)
                        {
                            await _v4Store.RecordPendingFailureAsync(r, readResult.Error.ToString(), ct)
                                .ConfigureAwait(false);
                        }

                        return;
                    }

                    await ApplyPulledBodyWithReArbitrationAsync(
                        entry.Descriptor, readResult.Payload, entry.Rows, metrics, ct).ConfigureAwait(false);
                }
                finally
                {
                    applyLock.Release();
                }
            },
            maxConcurrency: _options.ReadConcurrency,
            maxCachedPacks: _options.MaxCachedPacks,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyPulledBodyWithReArbitrationAsync(
        SyncObjectDescriptor descriptor,
        byte[] versionBytes,
        List<SyncV4PendingApplyRow> rows,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        if (CheckAborted(cancellationToken) is { })
        {
            throw new OperationCanceledException(cancellationToken);
        }

        // Download & verify any encrypted attachment blobs referenced by this entry before DB write.
        var attachmentBlobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (string.Equals(descriptor.ObjectType, SyncObjectType.Entry, StringComparison.Ordinal))
        {
            var payload = JsonSerializer.Deserialize(versionBytes, SyncJsonContext.Default.SyncEntryPayload);
            if (payload?.Attachments is { Count: > 0 })
            {
                foreach (var att in payload.Attachments)
                {
                    if (att.Missing || string.IsNullOrWhiteSpace(att.Obj))
                    {
                        continue;
                    }

                    var localBytes = await _localStore.ReadAttachmentBlobAsync(att.Obj, cancellationToken)
                        .ConfigureAwait(false);
                    if (localBytes is not null)
                    {
                        attachmentBlobs[att.Obj] = localBytes;
                        continue;
                    }

                    var got = await _webDavClient.GetAsync($"shiguang-sync/attachments/{att.Obj}", cancellationToken)
                        .ConfigureAwait(false);
                    attachmentBlobs[att.Obj] = got.Content;
                }
            }
        }

        // Re-read local version right before write to prevent a late download from overwriting a newer local edit.
        var latestStates = await _localStore.LoadSyncStatesForKeysAsync(
            [(descriptor.ObjectType, descriptor.ObjectId)], cancellationToken).ConfigureAwait(false);
        var current = latestStates.FirstOrDefault(s =>
            string.Equals(s.ObjectType, descriptor.ObjectType, StringComparison.Ordinal)
            && string.Equals(s.ObjectId, descriptor.ObjectId, StringComparison.Ordinal));
        if (current is not null && current.Dirty
            && !string.Equals(current.SemanticHash, current.LastSyncedHash, StringComparison.Ordinal)
            && !string.Equals(current.SemanticHash, descriptor.SemanticHash, StringComparison.Ordinal))
        {
            // Local edit occurred during download: leave local dirty version intact and mark pending done
            // so the next publish cycle arbitrates/pushes it cleanly without losing user data.
            await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (CheckAborted(cancellationToken) is { })
        {
            throw new OperationCanceledException(cancellationToken);
        }

        await _localStore.ApplyRemoteObjectAsync(
            descriptor, versionBytes, attachmentBlobs, _session, cancellationToken).ConfigureAwait(false);
        metrics.PulledCount++;
        await CompleteRowsAsync(rows, cancellationToken).ConfigureAwait(false);
        _options.FaultHook?.Invoke($"after_apply:{descriptor.ObjectId}");
    }

    private async Task CompleteRowsAsync(List<SyncV4PendingApplyRow> rows, CancellationToken cancellationToken)
    {
        foreach (var r in rows)
        {
            await _v4Store.CompletePendingAndAdvanceWatermarkAsync(r, cancellationToken).ConfigureAwait(false);
        }
    }

    // ---- Step 6: Publish dirty local batches (auto-sliced, packed, attachment-safe, re-arbitrated) ----

    private async Task<(
        ContentSyncV4Outcome Outcome,
        ContentRootReadResultV4? UpdatedRoot,
        long UpdatedMaxPublishSeq,
        HashSet<(string ObjectType, string ObjectId)> BlockedKeys,
        bool NeedsReArbitration)>
    PublishLocalBatchesAsync(
        string contextKey,
        string libraryId,
        string ownDeviceId,
        ContentRootReadResultV4? ownRemoteRoot,
        long maxObservedPublishSeq,
        IReadOnlyList<LocalSyncObject> dirtyObjects,
        IReadOnlyList<SyncTombstoneRecord> dirtyTombstones,
        HashSet<Guid> missingByEntryId,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        var currentRoot = ownRemoteRoot;
        var nextPubSeq = Math.Max(currentRoot?.Root.MaxPublishSeq ?? 0, maxObservedPublishSeq);
        var blockedKeys = new HashSet<(string ObjectType, string ObjectId)>();
        var missingAttachmentIds = new HashSet<string>(StringComparer.Ordinal);
        var verifiedObjects = new List<LocalSyncObject>(dirtyObjects.Count);

        var stagingDir = Path.Combine(_options.NoBackupDirectory, "sync-staging", contextKey);
        Directory.CreateDirectory(stagingDir);
        var batchIntentId = Guid.NewGuid().ToString("D");
        var batchStagedFiles = new List<string>();
        var batchArtifacts = new List<PhaseArtifact>();
        var batchArtifactPaths = new HashSet<string>(StringComparer.Ordinal);
        var preparingIntentPersisted = false;
        var batchPrevRootRev = currentRoot?.Root.RootRevision ?? 0;
        var batchPrevRootSha = currentRoot?.Sha256;
        var batchPrevBaseGen = currentRoot?.Root.BaseRef?.Generation ?? 0;

        async Task EnsurePreparingIntentAsync(
            string phase,
            IReadOnlyList<PhaseArtifact> plannedArtifacts,
            CancellationToken ct)
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            // Cumulative across phases: a crash after the bodies
            // phase must still know the attachment artifacts the
            // earlier phase uploaded.
            foreach (var artifact in plannedArtifacts)
            {
                if (batchArtifactPaths.Add(artifact.Path))
                {
                    batchArtifacts.Add(artifact);
                }
            }

            var phaseJson = SerializePhaseMetadata(phase, contextKey, ownDeviceId, batchStagedFiles, batchArtifacts);
            if (!preparingIntentPersisted)
            {
                var plannedVersions = dirtyObjects
                    .Select(o => new SyncV4CommittedVersion
                    {
                        ObjectType = o.ObjectType,
                        ObjectId = o.ObjectId,
                        SemanticHash = o.SemanticHash,
                        ParentHash = o.ParentHash,
                        EditHlc = o.EditHlc,
                        PublishSeq = o.PublishSeq,
                        DeviceId = ownDeviceId,
                        IsTombstone = false,
                    })
                    .Concat(dirtyTombstones.Select(t => new SyncV4CommittedVersion
                    {
                        ObjectType = t.ObjectType,
                        ObjectId = t.ObjectId,
                        SemanticHash = t.LastHash ?? "",
                        EditHlc = t.DeletedHlc,
                        DeviceId = ownDeviceId,
                        IsTombstone = true,
                    }))
                    .ToList();
                var prepIntent = new SyncV4CommitIntentRow(
                    contextKey, batchIntentId, ownDeviceId,
                    batchPrevRootRev, batchPrevRootSha,
                    batchPrevRootRev + 1,
                    (currentRoot?.Root.LastDeltaSeq ?? 0) + 1,
                    batchPrevBaseGen,
                    JsonSerializer.Serialize(plannedVersions, SyncJsonContext.Default.ListSyncV4CommittedVersion),
                    StagedDeltaPath: null, StagedRootPath: "", StagedBasePath: null,
                    DeltaSha256: null, RootSha256: "", BaseSha256: null,
                    SyncV4IntentStatus.Preparing, now, now, phaseJson);
                await _v4Store.SaveCommitIntentAsync(prepIntent, ct).ConfigureAwait(false);
                preparingIntentPersisted = true;
                _options.FaultHook?.Invoke("before_first_data_put");
            }
            else
            {
                var targetStatus = phase == "bodies_confirmed"
                    ? SyncV4IntentStatus.BodiesUploaded
                    : SyncV4IntentStatus.Preparing;
                await _v4Store.UpdateCommitIntentPhaseAsync(
                    contextKey, batchIntentId, targetStatus, phaseJson, ct).ConfigureAwait(false);
            }
        }

        // 1. Verify / upload referenced encrypted attachments FIRST.
        //    Never silently skip a missing attachment (Risk E); exclude only the broken entry so others proceed.
        var attPlanned = new List<PhaseArtifact>();
        foreach (var obj in dirtyObjects)
        {
            if (obj.ObjectType == SyncObjectType.Entry
                && Guid.TryParse(obj.ObjectId, out var entryGuid)
                && missingByEntryId.Contains(entryGuid)
                && obj.AttachmentObjects.Count == 0)
            {
                blockedKeys.Add((obj.ObjectType, obj.ObjectId));
                missingAttachmentIds.Add($"entry-missing:{obj.ObjectId}");
                metrics.SkippedMissingAttachmentObjects++;
                continue;
            }

            var attachmentOk = true;
            foreach (var att in obj.AttachmentObjects)
            {
                if (string.IsNullOrWhiteSpace(att.ObjectId))
                {
                    attachmentOk = false;
                    missingAttachmentIds.Add($"entry-invalid-att:{obj.ObjectId}");
                    break;
                }

                var attPath = $"shiguang-sync/attachments/{att.ObjectId}";
                var blob = await _localStore.ReadAttachmentBlobAsync(att.ObjectId, cancellationToken)
                    .ConfigureAwait(false);

                if (blob is null)
                {
                    // Local blob missing: check if remote already holds a valid ciphertext object.
                    var remoteValid = await VerifyRemoteAttachmentExistsAsync(attPath, cancellationToken)
                        .ConfigureAwait(false);
                    if (remoteValid)
                    {
                        metrics.AttachmentVerifiedRemoteCount++;
                        continue;
                    }

                    // Neither local nor remote has a verified attachment -> do NOT publish or clear Dirty!
                    attachmentOk = false;
                    missingAttachmentIds.Add(att.ObjectId);
                    break;
                }

                var expectedSha = SyncKeyDerivation.Sha256Hex(blob);
                if (_recoveredVerified.Contains((attPath, expectedSha)))
                {
                    metrics.AttachmentVerifiedRemoteCount++;
                    continue;
                }

                var stagedAttPath = Path.Combine(stagingDir, $"{batchIntentId}.att-{att.ObjectId}.bin");
                await WriteFileAtomicAsync(stagedAttPath, blob, cancellationToken).ConfigureAwait(false);
                batchStagedFiles.Add(stagedAttPath);
                attPlanned.Add(new PhaseArtifact("attachment", attPath, blob.Length, expectedSha));
                await EnsurePreparingIntentAsync("attachments", attPlanned, cancellationToken).ConfigureAwait(false);

                try
                {
                    await ContentV4DavHelpers.PutWithCollectionRecoveryAsync(
                        _webDavClient, _collectionCache, "shiguang-sync/attachments",
                        attPath, blob, WebDavWriteCondition.CreateOnly, "application/octet-stream",
                        cancellationToken).ConfigureAwait(false);
                    metrics.AttachmentUploadCount++;
                    metrics.BytesUploaded += blob.Length;
                    _options.FaultHook?.Invoke("after_attachment_uploaded");
                }
                catch (WebDavSyncException ex) when (ex.Kind is WebDavErrorKind.PreconditionFailed or WebDavErrorKind.NetworkError)
                {
                    // 412 or lost response: MUST verify remote bytes actually exist and match SHA-256.
                    var verified = await VerifyRemoteAttachmentHashAsync(
                        attPath, blob.Length, expectedSha, cancellationToken).ConfigureAwait(false);
                    if (!verified)
                    {
                        attachmentOk = false;
                        missingAttachmentIds.Add(att.ObjectId);
                        break;
                    }

                    metrics.AttachmentVerifiedRemoteCount++;
                }
            }

            if (!attachmentOk)
            {
                blockedKeys.Add((obj.ObjectType, obj.ObjectId));
                metrics.SkippedMissingAttachmentObjects++;
                continue;
            }

            verifiedObjects.Add(obj);
        }

        metrics.MissingAttachmentFileCount += missingAttachmentIds.Count;

        if (verifiedObjects.Count == 0 && dirtyTombstones.Count == 0)
        {
            if (preparingIntentPersisted)
            {
                foreach (var sf in batchStagedFiles)
                {
                    TryDeleteFile(sf);
                }

                await _v4Store.UpdateCommitIntentStatusAsync(
                    contextKey, batchIntentId, SyncV4IntentStatus.Acked, cancellationToken).ConfigureAwait(false);
                await _v4Store.ClearAcknowledgedIntentsAsync(contextKey, ownDeviceId, cancellationToken).ConfigureAwait(false);
            }

            var noWorkOutcome = blockedKeys.Count > 0
                ? ContentSyncV4Outcome.PartialCompleted
                : ContentSyncV4Outcome.NoChange;
            return (noWorkOutcome, currentRoot, nextPubSeq, blockedKeys, false);
        }

        // 2. Assign immutable publishSeq to objects before slicing & packing.
        var assignedObjs = new List<(LocalSyncObject Obj, long PubSeq)>(verifiedObjects.Count);
        foreach (var obj in verifiedObjects)
        {
            var pubSeq = obj.PublishSeq > 0 ? obj.PublishSeq : ++nextPubSeq;
            assignedObjs.Add((obj, pubSeq));
        }

        // 3. Slice body objects into SGPACK01 pack batches (initial OR large append >= PackAppendThreshold)
        //    or standalone entries (small daily edits).
        var bodyItems = assignedObjs
            .Where(x => ContentPackV4Paths.IsSupportedBodyType(x.Obj.ObjectType) && x.Obj.VersionFileBytes is { Length: > 0 })
            .ToList();
        var useBatchPacking = bodyItems.Count >= _options.PackAppendThreshold
                              || (currentRoot is null && bodyItems.Count > 1);

        var confirmedLocs = new Dictionary<(string Type, string Id), ContentPackV4Loc>();
        var standalonePublishedKeys = new HashSet<(string Type, string Id)>();

        if (bodyItems.Count > 0)
        {
            var bodyInputs = bodyItems
                .Select(x => new ContentPackInput(x.Obj.ObjectType, x.Obj.ObjectId, x.Obj.SemanticHash, x.Obj.VersionFileBytes!))
                .ToList();

            if (useBatchPacking)
            {
                var preparedBatch = _packStore.PrepareBatch(bodyInputs);
                var bodyPlan = preparedBatch.Artifacts
                    .Select(a => new PhaseArtifact(
                        a.IsPack ? "pack" : "entry", a.RemotePath, a.Bytes.Length, a.Sha256))
                    .ToList();
                await EnsurePreparingIntentAsync("bodies", bodyPlan, cancellationToken).ConfigureAwait(false);

                // Upload packs/entries individually when there are multiple artifacts so we can
                // fire after_partial_body_uploaded accurately between real pack PUTs.
                if (preparedBatch.Artifacts.Count > 1 && _options.FaultHook is not null)
                {
                    var confirmedItems = new List<ContentPackPreparedItem>(preparedBatch.Items.Count);
                    var itemsBySha = preparedBatch.Items
                        .GroupBy(i => i.Location.Kind == ContentPackV4Loc.KindPack ? i.Location.PackSha256! : i.Location.PayloadSha256, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
                    for (var ai = 0; ai < preparedBatch.Artifacts.Count; ai++)
                    {
                        var art = preparedBatch.Artifacts[ai];
                        var subItems = itemsBySha.TryGetValue(art.Sha256, out var list) ? list : [];
                        var subConfirmed = await _packStore.UploadAndConfirmAsync(
                            new ContentPackPreparedBatch([art], subItems), cancellationToken).ConfigureAwait(false);
                        confirmedItems.AddRange(subConfirmed);
                        metrics.BytesUploaded += art.Bytes.Length;
                        if (ai == 0)
                        {
                            _options.FaultHook?.Invoke("after_partial_body_uploaded");
                        }
                    }

                    metrics.PacksUploaded += preparedBatch.Artifacts.Count(a => a.IsPack);
                    metrics.StandaloneUploaded += preparedBatch.Artifacts.Count(a => !a.IsPack);
                    foreach (var item in confirmedItems)
                    {
                        confirmedLocs[(item.ObjectType, item.ObjectId)] = item.Location;
                        if (item.Location.Kind == ContentPackV4Loc.KindEntry)
                        {
                            standalonePublishedKeys.Add((item.ObjectType, item.ObjectId));
                        }
                    }
                }
                else
                {
                    var confirmed = await _packStore.UploadAndConfirmAsync(preparedBatch, cancellationToken)
                        .ConfigureAwait(false);
                    metrics.PacksUploaded += preparedBatch.Artifacts.Count(a => a.IsPack);
                    metrics.StandaloneUploaded += preparedBatch.Artifacts.Count(a => !a.IsPack);
                    metrics.BytesUploaded += preparedBatch.Artifacts.Sum(a => (long)a.Bytes.Length);
                    foreach (var item in confirmed)
                    {
                        confirmedLocs[(item.ObjectType, item.ObjectId)] = item.Location;
                        if (item.Location.Kind == ContentPackV4Loc.KindEntry)
                        {
                            standalonePublishedKeys.Add((item.ObjectType, item.ObjectId));
                        }
                    }
                }

                await EnsurePreparingIntentAsync("bodies_confirmed", bodyPlan, cancellationToken).ConfigureAwait(false);
                _options.FaultHook?.Invoke("after_body_readback_before_delta");
            }
            else
            {
                var allArtifacts = new List<ContentPackUploadArtifact>(bodyInputs.Count);
                var allItems = new List<ContentPackPreparedItem>(bodyInputs.Count);
                foreach (var bi in bodyInputs)
                {
                    var single = _packStore.PrepareStandalone(bi);
                    allArtifacts.AddRange(single.Artifacts);
                    allItems.AddRange(single.Items);
                }

                var bodyPlan = allArtifacts
                    .Select(a => new PhaseArtifact(
                        "entry", a.RemotePath, a.Bytes.Length, a.Sha256))
                    .ToList();
                await EnsurePreparingIntentAsync("bodies", bodyPlan, cancellationToken).ConfigureAwait(false);

                var confirmed = await _packStore.UploadAndConfirmAsync(
                    new ContentPackPreparedBatch(allArtifacts, allItems), cancellationToken)
                    .ConfigureAwait(false);
                metrics.StandaloneUploaded += allArtifacts.Count;
                metrics.BytesUploaded += allArtifacts.Sum(a => (long)a.Bytes.Length);
                foreach (var item in confirmed)
                {
                    confirmedLocs[(item.ObjectType, item.ObjectId)] = item.Location;
                    standalonePublishedKeys.Add((item.ObjectType, item.ObjectId));
                }

                await EnsurePreparingIntentAsync("bodies_confirmed", bodyPlan, cancellationToken).ConfigureAwait(false);
                _options.FaultHook?.Invoke("after_body_readback_before_delta");
            }
        }

        // 4. Build V4 descriptors & committed versions.
        var allUpserts = new List<ContentV4Descriptor>(assignedObjs.Count);
        var versionByKey = new Dictionary<(string, string), SyncV4CommittedVersion>(assignedObjs.Count + dirtyTombstones.Count);
        foreach (var (obj, pubSeq) in assignedObjs)
        {
            var desc = obj.ToDescriptor() with { PublishSeq = pubSeq, DeviceId = ownDeviceId };
            ContentPackV4Loc? loc = null;
            if (ContentPackV4Paths.IsSupportedBodyType(obj.ObjectType))
            {
                if (!confirmedLocs.TryGetValue((obj.ObjectType, obj.ObjectId), out loc))
                {
                    continue;
                }
            }

            allUpserts.Add(ContentV4Descriptor.FromSyncDescriptor(desc, loc));
            versionByKey[(obj.ObjectType, obj.ObjectId)] = new SyncV4CommittedVersion
            {
                ObjectType = obj.ObjectType,
                ObjectId = obj.ObjectId,
                SemanticHash = obj.SemanticHash,
                ParentHash = obj.ParentHash,
                EditHlc = obj.EditHlc,
                PublishSeq = pubSeq,
                DeviceId = ownDeviceId,
                IsTombstone = false,
            };
        }

        var tombVersions = new List<SyncV4CommittedVersion>(dirtyTombstones.Count);
        foreach (var t in dirtyTombstones)
        {
            var tv = new SyncV4CommittedVersion
            {
                ObjectType = t.ObjectType,
                ObjectId = t.ObjectId,
                SemanticHash = t.LastHash ?? "",
                EditHlc = t.DeletedHlc,
                DeviceId = ownDeviceId,
                IsTombstone = true,
            };
            tombVersions.Add(tv);
            versionByKey[(t.ObjectType, t.ObjectId)] = tv;
        }

        if (allUpserts.Count == 0 && dirtyTombstones.Count == 0)
        {
            return (ContentSyncV4Outcome.NoChange, currentRoot, nextPubSeq, blockedKeys, false);
        }

        // 5. Auto-slice descriptors & tombstones into delta batches strictly <= MaxDeltaBytes (Risk B).
        var batches = SliceIntoCompliantDeltaBatches(
            libraryId, ownDeviceId, _session.SyncKeyFingerprint,
            currentRoot?.Root.BaseRef?.Generation ?? 0,
            (currentRoot?.Root.LastDeltaSeq ?? 0) + 1,
            nextPubSeq, allUpserts, dirtyTombstones, _options.ManifestLimits,
            out var oversizedKeys);

        foreach (var ok in oversizedKeys)
        {
            blockedKeys.Add(ok);
            metrics.SkippedOversizedObjects++;
        }

        if (batches.Count == 0)
        {
            if (preparingIntentPersisted)
            {
                foreach (var sf in batchStagedFiles)
                {
                    TryDeleteFile(sf);
                }

                await _v4Store.UpdateCommitIntentStatusAsync(
                    contextKey, batchIntentId, SyncV4IntentStatus.Acked, cancellationToken).ConfigureAwait(false);
                await _v4Store.ClearAcknowledgedIntentsAsync(contextKey, ownDeviceId, cancellationToken).ConfigureAwait(false);
            }

            return (blockedKeys.Count > 0 ? ContentSyncV4Outcome.PartialCompleted : ContentSyncV4Outcome.NoChange,
                currentRoot, nextPubSeq, blockedKeys, false);
        }

        var publishedAnyBatch = false;
        var needsReArbitration = false;

        for (var bi = 0; bi < batches.Count; bi++)
        {
            var batch = batches[bi];
            cancellationToken.ThrowIfCancellationRequested();

            var batchVersions = new List<SyncV4CommittedVersion>(batch.Upserts.Count + batch.Tombstones.Count);
            foreach (var u in batch.Upserts)
            {
                batchVersions.Add(versionByKey[(u.ObjectType, u.ObjectId)]);
            }

            foreach (var t in batch.Tombstones)
            {
                batchVersions.Add(versionByKey[(t.ObjectType, t.ObjectId)]);
            }

            var prevRootRev = currentRoot?.Root.RootRevision ?? 0;
            var prevRootSha = currentRoot?.Sha256;
            var prevDeltas = currentRoot?.Root.Deltas ?? [];
            var prevBaseGen = currentRoot?.Root.BaseRef?.Generation ?? 0;
            var targetDeltaSeq = (currentRoot?.Root.LastDeltaSeq ?? 0) + 1;

            var unsignedDelta = new ContentDeltaManifestV4
            {
                LibraryId = libraryId,
                DeviceId = ownDeviceId,
                KeyFingerprint = _session.SyncKeyFingerprint,
                DeltaSeq = targetDeltaSeq,
                BaseGeneration = prevBaseGen,
                MaxPublishSeq = nextPubSeq,
                Upserts = batch.Upserts,
                Tombstones = batch.Tombstones,
                Hmac = "",
            };
            var signedDelta = ContentManifestV4.SignDelta(unsignedDelta, _session);
            var (deltaBytes, deltaSha) = ContentManifestV4.EncodeDelta(signedDelta, _options.ManifestLimits);

            var nextDeltaCount = prevDeltas.Count + 1;
            var nextDeltaBytes = (currentRoot?.Root.TotalDeltaBytes ?? 0) + deltaBytes.Length;
            var exceedsHard = nextDeltaCount > _options.ManifestLimits.HardDeltaCount
                              || nextDeltaBytes > _options.ManifestLimits.HardDeltaBytes;
            var exceedsSoft = nextDeltaCount >= _options.ManifestLimits.SoftDeltaCount
                              || nextDeltaBytes >= _options.ManifestLimits.SoftDeltaBytes;

            var intentId = (bi == 0 && preparingIntentPersisted)
                ? batchIntentId
                : Guid.NewGuid().ToString("D");

            if (exceedsHard)
            {
                if (!_options.AllowAutoBaseRefresh)
                {
                    return (ContentSyncV4Outcome.NeedsBaseRefresh, currentRoot, nextPubSeq, blockedKeys, needsReArbitration);
                }

                var (refreshOutcome, refreshedRoot) = await PublishBaseRefreshAsync(
                    contextKey, libraryId, ownDeviceId, currentRoot,
                    batch.Upserts, batch.Tombstones, batchVersions, nextPubSeq,
                    stagingDir, intentId, metrics, cancellationToken).ConfigureAwait(false);
                if (refreshOutcome != ContentSyncV4Outcome.Completed)
                {
                    return (refreshOutcome, currentRoot, nextPubSeq, blockedKeys, needsReArbitration);
                }

                currentRoot = refreshedRoot;
                publishedAnyBatch = true;
            }
            else
            {
                if (exceedsSoft)
                {
                    metrics.NeedsDeferredBaseRefresh = true;
                }

                var deltaRef = new ContentV4DeltaRef
                {
                    Seq = targetDeltaSeq,
                    Path = ContentManifestV4Paths.DeltaPath(ownDeviceId, targetDeltaSeq, deltaSha),
                    Bytes = deltaBytes.Length,
                    Sha256 = deltaSha,
                    UpsertCount = batch.Upserts.Count,
                    TombstoneCount = batch.Tombstones.Count,
                };

                var nextDeltas = new List<ContentV4DeltaRef>(prevDeltas) { deltaRef };
                var unsignedRoot = new ContentRootV4
                {
                    LibraryId = libraryId,
                    DeviceId = ownDeviceId,
                    KeyFingerprint = _session.SyncKeyFingerprint,
                    RootRevision = prevRootRev + 1,
                    PrevRootSha256 = prevRootSha,
                    Retired = false,
                    MaxPublishSeq = nextPubSeq,
                    BaseRef = currentRoot?.Root.BaseRef,
                    Deltas = nextDeltas,
                    Hmac = "",
                };
                var signedRoot = ContentManifestV4.SignRoot(unsignedRoot, _session);
                var rootBytes = ContentManifestV4.SerializeRoot(signedRoot, _options.ManifestLimits);
                var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);

                // Persist EXACT staged bytes + intent BEFORE any manifest PUT (F-05).
                var stagedDeltaPath = Path.Combine(stagingDir, $"{intentId}.delta.json");
                var stagedRootPath = Path.Combine(stagingDir, $"{intentId}.root.json");
                await WriteFileAtomicAsync(stagedDeltaPath, deltaBytes, cancellationToken).ConfigureAwait(false);
                await WriteFileAtomicAsync(stagedRootPath, rootBytes, cancellationToken).ConfigureAwait(false);

                var now = DateTimeOffset.UtcNow.ToString("O");
                var phaseJson = intentId == batchIntentId
                    ? SerializePhaseMetadata(
                        "prepared", contextKey, ownDeviceId, batchStagedFiles, batchArtifacts)
                    : null;
                var intent = new SyncV4CommitIntentRow(
                    contextKey, intentId, ownDeviceId,
                    prevRootRev, prevRootSha,
                    signedRoot.RootRevision, targetDeltaSeq, prevBaseGen,
                    JsonSerializer.Serialize(batchVersions, SyncJsonContext.Default.ListSyncV4CommittedVersion),
                    stagedDeltaPath, stagedRootPath, StagedBasePath: null,
                    deltaSha, rootSha, BaseSha256: null,
                    SyncV4IntentStatus.Prepared, now, now, phaseJson);
                await _v4Store.SaveCommitIntentAsync(intent, cancellationToken).ConfigureAwait(false);

                _options.FaultHook?.Invoke("after_intent_prepared");

                await _manifestTransport.UploadImmutableDeltaAndVerifyAsync(
                    ownDeviceId, deltaRef, deltaBytes, cancellationToken).ConfigureAwait(false);
                await _v4Store.UpdateCommitIntentStatusAsync(
                    contextKey, intentId, SyncV4IntentStatus.DeltaUploaded, cancellationToken).ConfigureAwait(false);

                _options.FaultHook?.Invoke("after_delta_uploaded");

                if (CheckAborted(cancellationToken) is { } abortPrePut)
                {
                    return (abortPrePut, currentRoot, nextPubSeq, blockedKeys, needsReArbitration);
                }

                var recheck = await _manifestTransport.ReadRootAsync(ownDeviceId, libraryId, _session, cancellationToken)
                    .ConfigureAwait(false);
                if (prevRootRev == 0 ? recheck is not null
                    : recheck is null || !string.Equals(recheck.Sha256, prevRootSha, StringComparison.Ordinal))
                {
                    return (ContentSyncV4Outcome.IntegrityStopped, currentRoot, nextPubSeq, blockedKeys, needsReArbitration);
                }

                await _manifestTransport.UploadRootAndVerifyAsync(ownDeviceId, rootBytes, rootSha, cancellationToken)
                    .ConfigureAwait(false);
                await _v4Store.UpdateCommitIntentStatusAsync(
                    contextKey, intentId, SyncV4IntentStatus.RootPublished, cancellationToken).ConfigureAwait(false);

                _options.FaultHook?.Invoke("after_root_published_before_ack");

                var ownCandidates = new List<SyncV4CandidateRow>(batch.Upserts.Count + batch.Tombstones.Count);
                foreach (var u in batch.Upserts)
                {
                    ownCandidates.Add(SyncV4CandidateRow.FromDescriptor(contextKey, ownDeviceId, prevBaseGen, targetDeltaSeq, u));
                }

                foreach (var t in batch.Tombstones)
                {
                    ownCandidates.Add(SyncV4CandidateRow.FromTombstone(contextKey, ownDeviceId, prevBaseGen, targetDeltaSeq, t));
                }

                await _v4Store.ApplyDeltaBatchAndEnqueueAsync(
                    contextKey, ownDeviceId, prevBaseGen, targetDeltaSeq,
                    signedRoot.RootRevision, rootSha, retired: false, ownCandidates, cancellationToken)
                    .ConfigureAwait(false);
                var ownPending = (await _v4Store.LoadPendingAppliesAsync(contextKey, ownCandidates.Count + 16, cancellationToken)
                    .ConfigureAwait(false))
                    .Where(p => string.Equals(p.DeviceId, ownDeviceId, StringComparison.Ordinal) && p.SourceDeltaSeq == targetDeltaSeq)
                    .ToList();
                await CompleteRowsAsync(ownPending, cancellationToken).ConfigureAwait(false);

                await ConfirmIntentLocallyAsync(contextKey, ownDeviceId, intent, cancellationToken).ConfigureAwait(false);
                currentRoot = new ContentRootReadResultV4(ownDeviceId, signedRoot, rootBytes, rootSha);
                metrics.PushedCount += batchVersions.Count;
                metrics.DeltaBatchesPublished++;
                publishedAnyBatch = true;
            }

            // Record standalone body objects into persistent uncovered queue (Risk A)
            // and remove tombstoned / newly packed keys.
            if (_options.EnableSnapshots)
            {
                var snapNow = DateTimeOffset.UtcNow.ToString("O");
                var snapUpserts = new List<SyncV4SnapshotUncoveredRow>();
                var snapRemovals = new List<(string, string)>();
                foreach (var u in batch.Upserts)
                {
                    if (!ContentPackV4Paths.IsSupportedBodyType(u.ObjectType))
                    {
                        continue;
                    }

                    if (standalonePublishedKeys.Contains((u.ObjectType, u.ObjectId))
                        && u.Location?.Kind == ContentPackV4Loc.KindEntry)
                    {
                        snapUpserts.Add(new SyncV4SnapshotUncoveredRow(
                            contextKey, ownDeviceId, u.ObjectType, u.ObjectId, u.SemanticHash,
                            JsonSerializer.Serialize(u.Location, SyncJsonContext.Default.ContentPackV4Loc),
                            snapNow));
                    }
                    else
                    {
                        snapRemovals.Add((u.ObjectType, u.ObjectId));
                    }
                }

                foreach (var t in batch.Tombstones)
                {
                    snapRemovals.Add((t.ObjectType, t.ObjectId));
                }

                await _v4Store.RecordSnapshotUncoveredAsync(
                    contextKey, ownDeviceId, snapUpserts, snapRemovals, cancellationToken)
                    .ConfigureAwait(false);
            }

            // Post-publish conflict re-arbitration (fixes ConcurrentEditSameId permanent split-brain!):
            // For each key we just published, if any other device also authored a candidate,
            // verify who wins under SyncMergeCore. If we lost, enqueue the remote winner to pull!
            var touchedKeys = batch.Upserts.Select(u => (u.ObjectType, u.ObjectId)).ToList();
            if (touchedKeys.Count > 0)
            {
                var allCandidates = await _v4Store.LoadCandidatesForKeysAsync(contextKey, touchedKeys, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var group in allCandidates.GroupBy(c => (c.ObjectType, c.ObjectId)))
                {
                    var groupList = group.ToList();
                    if (groupList.Select(c => c.DeviceId).Distinct(StringComparer.Ordinal).Count() < 2)
                    {
                        continue;
                    }

                    var tomb = groupList.FirstOrDefault(c => c.IsTombstone);
                    if (tomb is not null && !string.Equals(tomb.DeviceId, ownDeviceId, StringComparison.Ordinal))
                    {
                        await _v4Store.EnqueuePendingKeyAsync(
                            contextKey, tomb.DeviceId, tomb.ObjectType, tomb.ObjectId,
                            tomb.SourceDeltaSeq, tomb.SemanticHash, isTombstone: true, cancellationToken)
                            .ConfigureAwait(false);
                        needsReArbitration = true;
                        continue;
                    }

                    var descs = groupList.Where(c => !c.IsTombstone).Select(c => c.ToSyncDescriptor()).ToList();
                    var reduced = SyncMergeCore.ReduceCandidates(descs, null);
                    var winner = reduced.Remote;
                    if (winner is not null && !string.Equals(winner.DeviceId, ownDeviceId, StringComparison.Ordinal))
                    {
                        var winRow = groupList.First(c =>
                            !c.IsTombstone
                            && string.Equals(c.DeviceId, winner.DeviceId, StringComparison.Ordinal)
                            && string.Equals(c.SemanticHash, winner.SemanticHash, StringComparison.Ordinal));
                        await _v4Store.EnqueuePendingKeyAsync(
                            contextKey, winRow.DeviceId, winRow.ObjectType, winRow.ObjectId,
                            winRow.SourceDeltaSeq, winRow.SemanticHash, isTombstone: false, cancellationToken)
                            .ConfigureAwait(false);
                        needsReArbitration = true;
                    }
                }
            }
        }

        return (publishedAnyBatch ? ContentSyncV4Outcome.Completed : ContentSyncV4Outcome.NoChange,
            currentRoot, nextPubSeq, blockedKeys, needsReArbitration);
    }

    private sealed record DeltaBatchSlice(
        List<ContentV4Descriptor> Upserts,
        List<SyncTombstoneRecord> Tombstones);

    private static List<DeltaBatchSlice> SliceIntoCompliantDeltaBatches(
        string libraryId,
        string deviceId,
        string keyFingerprint,
        int baseGen,
        long sampleSeq,
        long maxPubSeq,
        IReadOnlyList<ContentV4Descriptor> allUpserts,
        IReadOnlyList<SyncTombstoneRecord> allTombstones,
        ContentManifestV4Limits limits,
        out List<(string ObjectType, string ObjectId)> oversizedKeys)
    {
        oversizedKeys = [];
        var maxBytes = limits.MaxDeltaBytes;
        // Reserve modest headroom for HMAC (43 chars) + envelope JSON fields.
        const int envelopeReserve = 1024;
        var effectiveMax = Math.Max(1024, maxBytes - envelopeReserve);

        var slices = new List<DeltaBatchSlice>();
        var curUpserts = new List<ContentV4Descriptor>();
        var curTombs = new List<SyncTombstoneRecord>();
        var curEstimate = 0;

        void Flush()
        {
            if (curUpserts.Count > 0 || curTombs.Count > 0)
            {
                slices.Add(new DeltaBatchSlice(curUpserts, curTombs));
                curUpserts = [];
                curTombs = [];
                curEstimate = 0;
            }
        }

        foreach (var u in allUpserts)
        {
            var singleSize = JsonSerializer.SerializeToUtf8Bytes(u, SyncJsonContext.Default.ContentV4Descriptor).Length + 2;
            if (singleSize > effectiveMax)
            {
                // Verify exact single-item delta size before giving up.
                var singleDelta = new ContentDeltaManifestV4
                {
                    LibraryId = libraryId, DeviceId = deviceId, KeyFingerprint = keyFingerprint,
                    DeltaSeq = sampleSeq, BaseGeneration = baseGen, MaxPublishSeq = maxPubSeq,
                    Upserts = [u], Tombstones = [], Hmac = new string('A', 43),
                };
                var exactSingle = JsonSerializer.SerializeToUtf8Bytes(singleDelta, SyncJsonContext.Default.ContentDeltaManifestV4).Length;
                if (exactSingle > maxBytes)
                {
                    oversizedKeys.Add((u.ObjectType, u.ObjectId));
                    continue;
                }
            }

            if (curEstimate + singleSize > effectiveMax && (curUpserts.Count > 0 || curTombs.Count > 0))
            {
                Flush();
            }

            curUpserts.Add(u);
            curEstimate += singleSize;
        }

        foreach (var t in allTombstones)
        {
            var singleSize = JsonSerializer.SerializeToUtf8Bytes(t, SyncJsonContext.Default.SyncTombstoneRecord).Length + 2;
            if (curEstimate + singleSize > effectiveMax && (curUpserts.Count > 0 || curTombs.Count > 0))
            {
                Flush();
            }

            curTombs.Add(t);
            curEstimate += singleSize;
        }

        Flush();
        return slices;
    }

    private async Task<bool> VerifyRemoteAttachmentExistsAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var got = await _webDavClient.GetAsync(path, cancellationToken).ConfigureAwait(false);
            return got.Content.Length > 0 && Shiguang.Core.Attachments.AttachmentCrypto.HasEncryptedMagic(got.Content);
        }
        catch (WebDavSyncException ex) when (ex.Kind is WebDavErrorKind.NotFound)
        {
            return false;
        }
    }

    private async Task<bool> VerifyRemoteAttachmentHashAsync(
        string path, int expectedLength, string expectedSha256, CancellationToken cancellationToken)
    {
        try
        {
            var got = await _webDavClient.GetAsync(path, cancellationToken).ConfigureAwait(false);
            return got.Content.Length == expectedLength
                   && string.Equals(SyncKeyDerivation.Sha256Hex(got.Content), expectedSha256, StringComparison.Ordinal);
        }
        catch (WebDavSyncException ex) when (ex.Kind is WebDavErrorKind.NotFound)
        {
            return false;
        }
    }

    private async Task<(ContentSyncV4Outcome Outcome, ContentRootReadResultV4? RefreshedRoot)> PublishBaseRefreshAsync(
        string contextKey,
        string libraryId,
        string ownDeviceId,
        ContentRootReadResultV4? ownRemoteRoot,
        IReadOnlyList<ContentV4Descriptor> newUpserts,
        IReadOnlyList<SyncTombstoneRecord> newTombstones,
        IReadOnlyList<SyncV4CommittedVersion> committedVersions,
        long nextPubSeq,
        string stagingDir,
        string intentId,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        var prevRootRev = ownRemoteRoot?.Root.RootRevision ?? 0;
        var prevRootSha = ownRemoteRoot?.Sha256;
        var prevBaseGen = ownRemoteRoot?.Root.BaseRef?.Generation ?? 0;
        var newBaseGen = prevBaseGen + 1;
        var newBaseSeq = ownRemoteRoot?.Root.LastDeltaSeq ?? 0;

        var existingCandidates = await _v4Store.LoadDeviceCandidatesAsync(contextKey, ownDeviceId, cancellationToken)
            .ConfigureAwait(false);
        var mergedDescriptors = new Dictionary<(string, string), ContentV4Descriptor>();
        var mergedTombstones = new Dictionary<(string, string), SyncTombstoneRecord>();

        foreach (var c in existingCandidates)
        {
            if (c.IsTombstone)
            {
                mergedTombstones[(c.ObjectType, c.ObjectId)] = c.ToTombstoneRecord();
            }
            else
            {
                mergedDescriptors[(c.ObjectType, c.ObjectId)] = c.ToV4Descriptor();
            }
        }

        foreach (var u in newUpserts)
        {
            mergedDescriptors[(u.ObjectType, u.ObjectId)] = u;
        }

        foreach (var t in newTombstones)
        {
            mergedTombstones[(t.ObjectType, t.ObjectId)] = t;
            mergedDescriptors.Remove((t.ObjectType, t.ObjectId));
        }

        var unsignedBase = new ContentBaseManifestV4
        {
            LibraryId = libraryId,
            DeviceId = ownDeviceId,
            KeyFingerprint = _session.SyncKeyFingerprint,
            BaseGeneration = newBaseGen,
            BaseSeq = newBaseSeq,
            MaxPublishSeq = nextPubSeq,
            Descriptors = mergedDescriptors.Values.ToList(),
            Tombstones = mergedTombstones.Values.ToList(),
            Hmac = "",
        };
        var signedBase = ContentManifestV4.SignBase(unsignedBase, _session);
        var (baseBytes, rawLen, baseSha) = ContentManifestV4.EncodeBase(signedBase, _options.ManifestLimits);

        var baseRef = new ContentV4BaseRef
        {
            Generation = newBaseGen,
            BaseSeq = newBaseSeq,
            Path = ContentManifestV4Paths.BasePath(ownDeviceId, newBaseGen, baseSha),
            Bytes = baseBytes.Length,
            RawBytes = rawLen,
            Sha256 = baseSha,
            ItemCount = signedBase.Descriptors.Count,
            TombstoneCount = signedBase.Tombstones.Count,
        };

        var unsignedRoot = new ContentRootV4
        {
            LibraryId = libraryId,
            DeviceId = ownDeviceId,
            KeyFingerprint = _session.SyncKeyFingerprint,
            RootRevision = prevRootRev + 1,
            PrevRootSha256 = prevRootSha,
            Retired = false,
            MaxPublishSeq = nextPubSeq,
            BaseRef = baseRef,
            Deltas = [],
            Hmac = "",
        };
        var signedRoot = ContentManifestV4.SignRoot(unsignedRoot, _session);
        var rootBytes = ContentManifestV4.SerializeRoot(signedRoot, _options.ManifestLimits);
        var rootSha = SyncKeyDerivation.Sha256Hex(rootBytes);

        var stagedBasePath = Path.Combine(stagingDir, $"{intentId}.base.json.gz");
        var stagedRootPath = Path.Combine(stagingDir, $"{intentId}.root.json");
        await File.WriteAllBytesAsync(stagedBasePath, baseBytes, cancellationToken).ConfigureAwait(false);
        await File.WriteAllBytesAsync(stagedRootPath, rootBytes, cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow.ToString("O");
        var intent = new SyncV4CommitIntentRow(
            contextKey, intentId, ownDeviceId,
            prevRootRev, prevRootSha,
            signedRoot.RootRevision, newBaseSeq, newBaseGen,
            JsonSerializer.Serialize(committedVersions, SyncJsonContext.Default.ListSyncV4CommittedVersion),
            StagedDeltaPath: null, stagedRootPath, stagedBasePath,
            DeltaSha256: null, rootSha, baseSha,
            SyncV4IntentStatus.Prepared, now, now);
        await _v4Store.SaveCommitIntentAsync(intent, cancellationToken).ConfigureAwait(false);

        await _manifestTransport.UploadImmutableBaseAndVerifyAsync(
            ownDeviceId, baseRef, baseBytes, cancellationToken).ConfigureAwait(false);

        var recheck = await _manifestTransport.ReadRootAsync(ownDeviceId, libraryId, _session, cancellationToken)
            .ConfigureAwait(false);
        if (prevRootRev == 0 ? recheck is not null
            : recheck is null || !string.Equals(recheck.Sha256, prevRootSha, StringComparison.Ordinal))
        {
            return (ContentSyncV4Outcome.IntegrityStopped, null);
        }

        await _manifestTransport.UploadRootAndVerifyAsync(ownDeviceId, rootBytes, rootSha, cancellationToken)
            .ConfigureAwait(false);
        await _v4Store.UpdateCommitIntentStatusAsync(
            contextKey, intentId, SyncV4IntentStatus.RootPublished, cancellationToken).ConfigureAwait(false);

        var ownCandidates = new List<SyncV4CandidateRow>(signedBase.Descriptors.Count + signedBase.Tombstones.Count);
        foreach (var d in signedBase.Descriptors)
        {
            ownCandidates.Add(SyncV4CandidateRow.FromDescriptor(contextKey, ownDeviceId, newBaseGen, newBaseSeq, d));
        }

        foreach (var t in signedBase.Tombstones)
        {
            ownCandidates.Add(SyncV4CandidateRow.FromTombstone(contextKey, ownDeviceId, newBaseGen, newBaseSeq, t));
        }

        await _v4Store.ReplaceBaseCandidatesAndEnqueueAsync(
            contextKey, ownDeviceId, newBaseGen, newBaseSeq,
            signedRoot.RootRevision, rootSha, retired: false, ownCandidates, cancellationToken)
            .ConfigureAwait(false);

        var ownPending = (await _v4Store.LoadPendingAppliesAsync(contextKey, ownCandidates.Count + 16, cancellationToken)
            .ConfigureAwait(false))
            .Where(p => string.Equals(p.DeviceId, ownDeviceId, StringComparison.Ordinal))
            .ToList();
        await CompleteRowsAsync(ownPending, cancellationToken).ConfigureAwait(false);

        await ConfirmIntentLocallyAsync(contextKey, ownDeviceId, intent, cancellationToken).ConfigureAwait(false);
        metrics.PushedCount += committedVersions.Count;
        metrics.BaseRefreshes++;
        return (ContentSyncV4Outcome.Completed, new ContentRootReadResultV4(ownDeviceId, signedRoot, rootBytes, rootSha));
    }

    private async Task<List<SyncTombstoneRecord>> FindDirtyTombstonesAsync(
        IReadOnlyList<SyncTombstoneRecord> tombstones,
        CancellationToken cancellationToken)
    {
        if (tombstones.Count == 0)
        {
            return [];
        }

        var keys = tombstones.Select(t => (t.ObjectType, t.ObjectId)).ToList();
        var states = await _localStore.LoadSyncStatesForKeysAsync(keys, cancellationToken).ConfigureAwait(false);
        var dirtyKeys = states
            .Where(s => s.Dirty && string.Equals(s.ChangeKind, "tombstone", StringComparison.Ordinal))
            .Select(s => (s.ObjectType, s.ObjectId))
            .ToHashSet();

        return tombstones
            .Where(t => dirtyKeys.Contains((t.ObjectType, t.ObjectId)))
            .ToList();
    }

    private async Task TryMaintainPersistentSnapshotAsync(
        string contextKey,
        string libraryId,
        string ownDeviceId,
        ContentSyncV4Metrics metrics,
        CancellationToken cancellationToken)
    {
        try
        {
            var count = await _v4Store.CountSnapshotUncoveredAsync(contextKey, ownDeviceId, cancellationToken)
                .ConfigureAwait(false);
            metrics.SnapshotUncoveredCount = count;
            if (count < _options.SnapshotPolicy.DeltaThreshold)
            {
                return;
            }

            var batchLimit = Math.Max(_options.SnapshotPolicy.DeltaThreshold, 2000);
            var uncoveredRows = await _v4Store.LoadSnapshotUncoveredAsync(
                contextKey, ownDeviceId, batchLimit, cancellationToken).ConfigureAwait(false);
            if (uncoveredRows.Count < _options.SnapshotPolicy.DeltaThreshold)
            {
                return;
            }

            var descriptors = uncoveredRows
                .Select(r => new SyncObjectDescriptor
                {
                    ObjectType = r.ObjectType,
                    ObjectId = r.ObjectId,
                    SemanticHash = r.SemanticHash,
                    DeviceId = ownDeviceId,
                })
                .ToList();

            var exportedBytes = await _localStore.ExportVersionFileBytesAsync(
                descriptors, _session, ownDeviceId, cancellationToken).ConfigureAwait(false);

            var candidates = new List<ContentSnapshotCandidate>(exportedBytes.Count);
            var staleToRemove = new List<(string ObjectType, string ObjectId, string SemanticHash)>();
            foreach (var row in uncoveredRows)
            {
                if (exportedBytes.TryGetValue((row.ObjectType, row.ObjectId), out var bytes))
                {
                    candidates.Add(new ContentSnapshotCandidate(
                        row.ObjectType, row.ObjectId, row.SemanticHash, bytes));
                }
                else
                {
                    // Local version moved on or was deleted since publish: drop stale queued row.
                    staleToRemove.Add((row.ObjectType, row.ObjectId, row.SemanticHash));
                }
            }

            if (staleToRemove.Count > 0)
            {
                await _v4Store.ClearSnapshotUncoveredAsync(
                    contextKey, ownDeviceId, staleToRemove, cancellationToken).ConfigureAwait(false);
            }

            if (candidates.Count < _options.SnapshotPolicy.DeltaThreshold)
            {
                return;
            }

            var snapStateStore = _v4Store.CreateSnapshotStateStore(
                contextKey, _webDavClient.ServerBindingFingerprint, _session.SyncKeyFingerprint);
            var snapStore = new ContentSnapshotV4Store(
                _webDavClient, _session, libraryId, ownDeviceId, snapStateStore, _options.SnapshotPolicy);
            var winners = candidates
                .Select(c => new ContentSnapshotWinnerKey(c.ObjectType, c.ObjectId, c.SemanticHash))
                .ToHashSet();

            // Incremental input MUST pass winnersAreComplete: false so historical coverage is never cleared.
            var pubResult = await snapStore.PublishSnapshotAsync(
                candidates, winners, forceEvenBelowThreshold: false,
                cancellationToken: cancellationToken, winnersAreComplete: false)
                .ConfigureAwait(false);

            if (pubResult.Published)
            {
                metrics.SnapshotPublishesSucceeded++;
                var covered = candidates
                    .Select(c => (c.ObjectType, c.ObjectId, c.SemanticHash))
                    .ToList();
                await _v4Store.ClearSnapshotUncoveredAsync(
                    contextKey, ownDeviceId, covered, cancellationToken).ConfigureAwait(false);
                metrics.SnapshotUncoveredCount = await _v4Store.CountSnapshotUncoveredAsync(
                    contextKey, ownDeviceId, cancellationToken).ConfigureAwait(false);
            }
            else if (pubResult.Diagnostic is not null
                     && pubResult.Diagnostic.Contains("corrupt", StringComparison.OrdinalIgnoreCase))
            {
                metrics.SnapshotPublishesFailed++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            metrics.SnapshotPublishesFailed++;
            // Snapshot maintenance failure must never fail an authoritative sync commit.
            // Uncovered rows remain in SyncSnapshotUncovered for retry on the next round.
        }
    }

    private bool IsBindingStale() =>
        _options.GetCurrentBindingGeneration is { } getter
        && getter() != _options.BindingGeneration;

    private ContentSyncV4Outcome? CheckAborted(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ContentSyncV4Outcome.Cancelled;
        }

        if (!_session.IsUnlocked)
        {
            return ContentSyncV4Outcome.LockedPaused;
        }

        if (IsBindingStale())
        {
            return ContentSyncV4Outcome.AbortedByContextChange;
        }

        return null;
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of staging file.
        }
    }
}
