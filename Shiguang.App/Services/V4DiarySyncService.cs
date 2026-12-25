using System.Globalization;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Sync;

namespace Shiguang.App.Services;

/// <summary>
/// Production diary-sync adapter for the V4 content engine —
/// the only diary sync engine since the 2026-12-25 formal
/// switch (real-device dual-end verification passed). It speaks
/// the surface <see cref="SyncCoordinator"/> drives — join
/// assessment four-way, initialize, empty-book
/// join by diary password, same-key merge, clear-local join,
/// password alignment, status — so every trigger, page and
/// button above the coordinator stays unchanged. Accounting and
/// vault keep their own coordinators and never pass through here.
///
/// Join key recovery: library.json
/// carries the password-wrapped diary key material
/// (<see cref="SyncKeyMaterial"/>); a fresh device unwraps it
/// with the diary password through
/// <see cref="IDiaryEncryptionSession.AdoptRemoteKeyMaterialAsync"/>.
/// The fingerprint only proves identity. No database, metadata
/// or device id is ever copied between devices.
/// </summary>
public sealed class V4DiarySyncService
{
    /// <summary>Mode recorded in local meta + status for V4 libraries.</summary>
    public const string ModeName = ContentV4LibraryMarker.ModeName;

    /// <summary>
    /// Upper bound on automatic continuation rounds for one user
    /// command. A 10k cold recovery needs ~21 engine rounds; the
    /// cap only stops pathological no-progress loops, which the
    /// progress check below exits far earlier.
    /// </summary>
    internal const int MaxContinuationRounds = 256;

    private readonly IWebDavClient _client;
    private readonly ISyncLocalStore _store;
    private readonly ISyncV4LocalStore _v4Store;
    private readonly IDiaryEncryptionSession _session;
    private readonly IWebDavRequestGate _gate;
    private readonly string _noBackupDirectory;
    private readonly TimeProvider _timeProvider;
    private readonly WebDavCollectionCache _collectionCache;
    private readonly ManifestDeltaTransportV4 _transport;
    private long _bindingGeneration = 1;
    private int _lastPendingApplyCount;
    private int _lastMissingAttachments;

    public V4DiarySyncService(
        IWebDavClient client,
        ISyncLocalStore store,
        ISyncV4LocalStore v4Store,
        IDiaryEncryptionSession session,
        IWebDavRequestGate gate,
        string noBackupDirectory,
        TimeProvider? timeProvider = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _v4Store = v4Store ?? throw new ArgumentNullException(nameof(v4Store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _noBackupDirectory = noBackupDirectory
            ?? throw new ArgumentNullException(nameof(noBackupDirectory));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _collectionCache = new WebDavCollectionCache(client.ServerBindingFingerprint);
        _transport = new ManifestDeltaTransportV4(
            client, ContentManifestV4Limits.Default, _collectionCache);
    }

    /// <summary>Progress snapshots from the engine, for the settings page.</summary>
    public event EventHandler<ContentSyncV4Progress>? ProgressChanged;

    /// <summary>
    /// Advances the binding generation; in-flight rounds from an
    /// older binding abort instead of writing into a new one.
    /// </summary>
    public long AdvanceBindingGeneration() =>
        Interlocked.Increment(ref _bindingGeneration);

    private ContentSyncEngineV4 BuildEngine(bool forcePrepareScan = false)
    {
        var generation = Interlocked.Read(ref _bindingGeneration);
        return new ContentSyncEngineV4(
            _client, _store, _v4Store, _session,
            new ContentSyncV4Options
            {
                NoBackupDirectory = _noBackupDirectory,
                ForcePrepareScan = forcePrepareScan,
                BindingGeneration = generation,
                GetCurrentBindingGeneration = () =>
                    Interlocked.Read(ref _bindingGeneration),
                CollectionCache = _collectionCache,
                ProgressCallback = progress =>
                    ProgressChanged?.Invoke(this, progress),
            },
            _transport);
    }

    // ---- join assessment ----

    public async Task<SyncJoinAssessment> AssessJoinAsync(
        CancellationToken cancellationToken = default)
    {
        var inventory = await _store.GetLocalInventoryAsync(cancellationToken)
            .ConfigureAwait(false);
        var (marker, markerError) = await ReadMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (markerError is not null)
        {
            return new SyncJoinAssessment(
                SyncJoinCase.ForeignLibraryRefused, inventory, null, null, false,
                markerError);
        }

        if (!_session.HasEncryption)
        {
            // First run without a book: an existing V4 library is
            // joined by diary password alone; an empty server
            // needs a local book first (same semantics as legacy).
            if (marker is null)
            {
                var foreign = await ForeignNonEmptyRootAsync(cancellationToken)
                    .ConfigureAwait(false);
                return foreign is not null
                    ? new SyncJoinAssessment(
                        SyncJoinCase.ForeignLibraryRefused, inventory, null, null,
                        false, foreign)
                    : new SyncJoinAssessment(
                        SyncJoinCase.NoLocalBook, inventory, null, 0, false);
            }

            return new SyncJoinAssessment(
                inventory.IsEmptyBook
                    ? SyncJoinCase.EmptyBookJoin
                    : SyncJoinCase.DifferentKeyRefused,
                inventory, ModeName, null, false);
        }

        if (!_session.IsUnlocked)
        {
            return new SyncJoinAssessment(
                SyncJoinCase.Locked, inventory, null, null, false);
        }

        var plaintext = await _store.CountPlaintextRowsAsync(cancellationToken)
            .ConfigureAwait(false);
        if (plaintext > 0)
        {
            return new SyncJoinAssessment(
                SyncJoinCase.EncryptionGateBlocked, inventory, null, null, false,
                "还有未加密的日记内容，先完成加密再同步。");
        }

        if (marker is null)
        {
            var foreign = await ForeignNonEmptyRootAsync(cancellationToken)
                .ConfigureAwait(false);
            return foreign is not null
                ? new SyncJoinAssessment(
                    SyncJoinCase.ForeignLibraryRefused, inventory, null, null,
                    false, foreign)
                : new SyncJoinAssessment(
                    SyncJoinCase.Initialize, inventory, ModeName, 0, false);
        }

        var sameKey = string.Equals(
            marker.KeyFingerprint, _session.SyncKeyFingerprint,
            StringComparison.Ordinal);
        if (sameKey)
        {
            var deviceId = await _store.EnsureDeviceIdAsync(
                _noBackupDirectory, cancellationToken).ConfigureAwait(false);
            var boundLibraryId = await _store.GetMetaAsync(
                SyncMetaKeys.LibraryId, cancellationToken).ConfigureAwait(false);
            var conflict = false;
            if (!string.Equals(boundLibraryId, marker.LibraryId, StringComparison.Ordinal))
            {
                try
                {
                    var rootDevices = await _transport.ListRootDeviceIdsAsync(
                        cancellationToken).ConfigureAwait(false);
                    conflict = rootDevices.Contains(deviceId, StringComparer.Ordinal);
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
                {
                    conflict = false;
                }
            }

            return new SyncJoinAssessment(
                SyncJoinCase.SameKeyMerge, inventory, ModeName, null, conflict);
        }

        return new SyncJoinAssessment(
            inventory.IsEmptyBook
                ? SyncJoinCase.EmptyBookJoin
                : SyncJoinCase.DifferentKeyRefused,
            inventory, ModeName, null, false);
    }

    /// <summary>
    /// Reads and classifies library.json. A present-but-foreign
    /// marker (legacy schema, other format, corrupt) is a hard
    /// refusal with a plain reason — never an invitation to
    /// overwrite or wipe.
    /// </summary>
    private async Task<(ContentV4LibraryMarker? Marker, string? Error)>
        ReadMarkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await _transport.ReadLibraryMarkerAsync(cancellationToken)
                .ConfigureAwait(false), null);
        }
        catch (ManifestDeltaException ex)
            when (ex.Kind == ManifestDeltaErrorKind.SchemaUnsupported)
        {
            return (null, "这个同步库的版本比当前应用新，请先升级应用。原数据不会被修改。");
        }
        catch (ManifestDeltaException)
        {
            return (null,
                "这个目录里已有一个不是当前格式的同步库，已停止写入，原数据不会被修改。请换一个全新的空目录，或确认目录地址。");
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return (null, null);
        }
    }

    /// <summary>
    /// No marker but the sync root already holds files: a foreign
    /// or legacy library. Refuse; a temporarily unreachable root
    /// (404 on list) is the only "empty" evidence accepted, and
    /// auth/network failures propagate as stops, not as empty.
    /// </summary>
    private async Task<string?> ForeignNonEmptyRootAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            var children = await _client.ListAsync(SyncLayout.Root, cancellationToken)
                .ConfigureAwait(false);
            return children.Count > 0
                ? "这个目录不是空的，里面已有其他数据，已停止初始化，原数据不会被修改。请换一个全新的空目录。"
                : null;
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            return null;
        }
    }

    // ---- create / join ----

    public async Task<SyncResult> InitializeLibraryAsync(
        string? serverBindingFingerprint,
        CancellationToken cancellationToken = default)
    {
        var assessment = await AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        if (assessment.Case != SyncJoinCase.Initialize)
        {
            return OutcomeFor(assessment);
        }

        // A brand-new library has none of our objects: baselines
        // from a previous library (forget -> initialize in a new
        // empty directory) must not mark everything already
        // synced, or the new library stays empty while the UI
        // reports success. Clear transfer state BEFORE creating
        // the marker so a crash after marker creation still
        // resumes through merge with baselines cleared
        // (baselineComplete absent -> full prepare scan ->
        // republish). Business rows and device identities
        // survive; accounting/vault publish state resets with it.
        await _store.ClearSyncBaselinesAsync(cancellationToken)
            .ConfigureAwait(false);

        var engine = BuildEngine();
        ContentSyncV4Result init;
        try
        {
            init = await engine.InitializeLibraryAsync(
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (ManifestDeltaException ex)
            when (ex.Kind == ManifestDeltaErrorKind.ReadBackMismatch)
        {
            // Concurrent creation won the create-only race, or the
            // marker response was lost and another library is
            // there now. Re-assess honestly instead of claiming
            // success or overwriting.
            var again = await AssessJoinAsync(cancellationToken).ConfigureAwait(false);
            return again.Case == SyncJoinCase.SameKeyMerge
                ? await MergeSameKeyAsync(serverBindingFingerprint, cancellationToken)
                    .ConfigureAwait(false)
                : new SyncResult(
                    SyncOutcome.LibraryInconsistent,
                    Detail: "同步库已由另一台设备创建，请改用加入已有同步库。原数据不会被修改。");
        }
        catch (WebDavSyncException ex)
        {
            return MapWebDavFailure(ex);
        }

        if (init.Outcome != ContentSyncV4Outcome.Completed)
        {
            return MapResult(init);
        }

        await BindAsync(init.LibraryId!, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        return await SyncMultiRoundAsync(SyncTrigger.Manual, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SyncResult> JoinEmptyBookAsync(
        string libraryPassword,
        string? serverBindingFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(libraryPassword);
        var assessment = await AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        if (assessment.Case != SyncJoinCase.EmptyBookJoin)
        {
            return OutcomeFor(assessment);
        }

        var (marker, material, record, failure) =
            await ReadJoinMaterialAsync(cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var adopted = await _session.AdoptRemoteKeyMaterialAsync(
            record!, libraryPassword, marker!.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (adopted != DiaryKeyAdoptionResult.Adopted)
        {
            return AdoptionFailure(adopted);
        }

        await BindAsync(marker.LibraryId, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        await RecordJoinedGenerationAsync(material!, cancellationToken)
            .ConfigureAwait(false);
        return await SyncMultiRoundAsync(SyncTrigger.Manual, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<SyncResult> MergeSameKeyAsync(
        string? serverBindingFingerprint,
        CancellationToken cancellationToken = default)
    {
        var assessment = await AssessJoinAsync(cancellationToken).ConfigureAwait(false);
        if (assessment.Case != SyncJoinCase.SameKeyMerge)
        {
            return OutcomeFor(assessment);
        }

        if (assessment.DeviceIdConflict)
        {
            await RegenerateDeviceIdAsync(cancellationToken).ConfigureAwait(false);
        }

        var (marker, error) = await ReadMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            return new SyncResult(
                SyncOutcome.LibraryInconsistent,
                Detail: error ?? "同步库标记已消失，已停止加入。");
        }

        await BindAsync(marker.LibraryId, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (marker.KeyMaterial is { } material)
        {
            await RecordJoinedGenerationAsync(material, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            // Pre-S5 marker without key material: this same-key
            // device backfills it so future devices can join.
            await BuildEngine().RefreshKeyMaterialAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return await SyncMultiRoundAsync(SyncTrigger.Manual, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Export-then-clear join: verify the library password FIRST
    /// (a wrong password must never cost the local book), then
    /// clear syncable local objects and adopt the library key.
    /// The caller exports a backup before calling.
    /// </summary>
    public async Task<SyncResult> ClearLocalAndJoinAsync(
        string libraryPassword,
        string? serverBindingFingerprint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(libraryPassword);
        var (marker, material, record, failure) =
            await ReadJoinMaterialAsync(cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var verified = await _session.VerifyRemoteKeyMaterialAsync(
            record!, libraryPassword, marker!.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (verified != DiaryKeyAdoptionResult.Adopted)
        {
            return AdoptionFailure(verified);
        }

        await _store.ClearLocalLibraryAsync(cancellationToken).ConfigureAwait(false);
        var adopted = await _session.AdoptRemoteKeyMaterialReplacingLocalBookAsync(
            record!, libraryPassword, marker.KeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        if (adopted != DiaryKeyAdoptionResult.Adopted)
        {
            return AdoptionFailure(adopted);
        }

        await BindAsync(marker.LibraryId, serverBindingFingerprint, cancellationToken)
            .ConfigureAwait(false);
        await RecordJoinedGenerationAsync(material!, cancellationToken)
            .ConfigureAwait(false);
        return await SyncMultiRoundAsync(SyncTrigger.Manual, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Password alignment after another device changed the diary
    /// password: verify the new password against the marker's
    /// wrapped material and adopt that wrapping locally. The
    /// diary key itself never changes.
    /// </summary>
    public async Task<SyncResult> AlignPasswordAsync(
        string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newPassword);
        if (!_session.IsUnlocked)
        {
            return new SyncResult(SyncOutcome.LockedPaused);
        }

        var (marker, material, record, failure) =
            await ReadJoinMaterialAsync(cancellationToken).ConfigureAwait(false);
        if (failure is not null)
        {
            return failure;
        }

        var aligned = await _session.AlignKeyMaterialAsync(
            record!, newPassword, cancellationToken).ConfigureAwait(false);
        if (aligned != DiaryKeyAdoptionResult.Adopted)
        {
            return new SyncResult(
                aligned == DiaryKeyAdoptionResult.WrongPassword
                    ? SyncOutcome.WrongLibraryPassword
                    : SyncOutcome.KeyMismatch,
                Detail: aligned == DiaryKeyAdoptionResult.WrongPassword
                    ? "新口令不正确，两边数据均未改动。"
                    : "密钥材料与同步库标记不一致，已停止对齐。");
        }

        await RecordJoinedGenerationAsync(material!, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(
            SyncMetaKeys.PasswordChangedElsewhere, null, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(
            SyncMetaKeys.RemoteKeyGenerationSeen, null, cancellationToken)
            .ConfigureAwait(false);
        _ = marker;
        return new SyncResult(SyncOutcome.Completed);
    }

    private async Task<(
        ContentV4LibraryMarker? Marker,
        SyncKeyMaterial? Material,
        DiaryEncryptionMetaRecord? Record,
        SyncResult? Failure)> ReadJoinMaterialAsync(
        CancellationToken cancellationToken)
    {
        var (marker, error) = await ReadMarkerAsync(cancellationToken)
            .ConfigureAwait(false);
        if (marker is null)
        {
            return (null, null, null, new SyncResult(
                SyncOutcome.LibraryInconsistent,
                Detail: error ?? "服务端没有同步库，无法加入。"));
        }

        if (marker.KeyMaterial is not { } material
            || material.TryToMetaRecord() is not { } record)
        {
            return (null, null, null, new SyncResult(
                SyncOutcome.LibraryInconsistent,
                Detail: "服务端同步库缺少可用的密钥材料，无法用口令加入。请先在已加入的设备上同步一次再重试。"));
        }

        return (marker, material, record, null);
    }

    private async Task BindAsync(
        string libraryId,
        string? serverBindingFingerprint,
        CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(SyncMetaKeys.LibraryId, libraryId, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(
            SyncMetaKeys.KeyFingerprint, _session.SyncKeyFingerprint, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.Mode, ModeName, cancellationToken)
            .ConfigureAwait(false);
        if (serverBindingFingerprint is not null)
        {
            await _store.SetMetaAsync(
                SyncMetaKeys.ServerBindingFingerprint, serverBindingFingerprint,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RecordJoinedGenerationAsync(
        SyncKeyMaterial material, CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(
            SyncMetaKeys.WrappedKeyGeneration,
            material.WrappedKeyGeneration.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialDirty, null, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.KeyMaterialConflict, null, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(
            SyncMetaKeys.PasswordChangedElsewhere, null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task RegenerateDeviceIdAsync(CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(SyncMetaKeys.DeviceId, null, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            File.Delete(Path.Combine(_noBackupDirectory, "sync-device-id.txt"));
        }
        catch (IOException)
        {
            // EnsureDeviceId regenerates once the meta is cleared.
        }

        await _store.EnsureDeviceIdAsync(_noBackupDirectory, cancellationToken)
            .ConfigureAwait(false);
    }

    private static SyncResult AdoptionFailure(DiaryKeyAdoptionResult adopted) =>
        adopted switch
        {
            DiaryKeyAdoptionResult.WrongPassword => new SyncResult(
                SyncOutcome.WrongLibraryPassword,
                Detail: "该库口令不正确，两边数据均未改动。"),
            DiaryKeyAdoptionResult.NotUnlocked => new SyncResult(
                SyncOutcome.LockedPaused,
                Detail: "本机日记本已上锁，请先解锁本机日记本再加入同步。"),
            _ => new SyncResult(
                SyncOutcome.KeyMismatch,
                Detail: "密钥材料与同步库标记不一致，已停止加入。"),
        };

    private static SyncResult OutcomeFor(SyncJoinAssessment assessment) =>
        new(
            assessment.Case switch
            {
                SyncJoinCase.Locked => SyncOutcome.LockedPaused,
                SyncJoinCase.EncryptionGateBlocked => SyncOutcome.EncryptionGateBlocked,
                SyncJoinCase.DifferentKeyRefused => SyncOutcome.KeyMismatch,
                SyncJoinCase.Initialize => SyncOutcome.NotInitialized,
                SyncJoinCase.UpgradeRequired => SyncOutcome.UpgradeRequired,
                SyncJoinCase.ForeignLibraryRefused => SyncOutcome.LibraryInconsistent,
                SyncJoinCase.NoLocalBook => SyncOutcome.NotJoined,
                _ => SyncOutcome.Failed,
            },
            Detail: assessment.Detail);

    // ---- sync rounds ----

    /// <summary>
    /// One user command, as many engine rounds as make net
    /// progress. PartialCompleted with shrinking remaining work
    /// continues automatically (a 10k recovery is ~21 rounds);
    /// missing attachments, budget waits, locks, integrity stops
    /// and no-progress partials exit immediately with an honest
    /// pending count — never a false full success, never a spin.
    /// </summary>
    public async Task<SyncResult> SyncMultiRoundAsync(
        SyncTrigger trigger, CancellationToken cancellationToken = default)
    {
        _ = trigger;
        if (!_session.IsUnlocked)
        {
            return new SyncResult(
                SyncOutcome.LockedPaused,
                PendingCount: await PendingCountAsync(cancellationToken)
                    .ConfigureAwait(false));
        }

        // Local password change pending publication: refresh the
        // marker wrapping first so other devices can still join
        // with the new password. Cheap meta check; the refresh
        // itself is one marker read (+write when stale).
        if (await _store.GetMetaAsync(
                SyncMetaKeys.KeyMaterialDirty, cancellationToken)
            .ConfigureAwait(false) == "1")
        {
            var refreshed = await BuildEngine()
                .RefreshKeyMaterialAsync(cancellationToken).ConfigureAwait(false);
            if (refreshed.Outcome is ContentSyncV4Outcome.RetryableError
                or ContentSyncV4Outcome.WaitingForBudget)
            {
                return MapResult(refreshed);
            }
        }

        // No completed baseline scan yet (first sync, or
        // baselines cleared for a new library): one full local
        // prepare scan reconciles every object against its
        // sync state and marks unbaselined objects dirty.
        // Steady-state rounds stay dirty-only incremental.
        var forceScan = await _store.GetMetaAsync(
                SyncMetaKeys.BaselineComplete, cancellationToken)
            .ConfigureAwait(false) != "1";
        var engine = BuildEngine(forceScan);
        var pushed = 0;
        var pulled = 0;
        var tombstones = 0;
        var bestRemaining = int.MaxValue;
        var noProgressRounds = 0;
        ContentSyncV4Result? last = null;

        for (var round = 0; round < MaxContinuationRounds; round++)
        {
            last = await engine.SyncRoundAsync(cancellationToken).ConfigureAwait(false);
            var metrics = last.Metrics;
            pushed += metrics.PushedCount;
            pulled += metrics.PulledCount;
            tombstones += metrics.TombstonesApplied;
            _lastPendingApplyCount = metrics.PendingApplyCount;
            _lastMissingAttachments = metrics.MissingAttachmentFileCount;

            if (forceScan)
            {
                // The scan ran (baselineComplete now set); later
                // continuation rounds must not rescan everything.
                forceScan = false;
                engine = BuildEngine();
            }

            if (last.Outcome != ContentSyncV4Outcome.PartialCompleted)
            {
                break;
            }

            var remaining = metrics.RemainingDirtyCount + metrics.PendingApplyCount;
            var moved = metrics.PushedCount + metrics.PulledCount
                + metrics.TombstonesApplied + metrics.EmptyBatchesCompleted;
            if (remaining < bestRemaining || moved > 0)
            {
                bestRemaining = Math.Min(bestRemaining, remaining);
                noProgressRounds = 0;
            }
            else
            {
                noProgressRounds++;
            }

            // Missing attachment files cannot fix themselves by
            // retrying; healthy entries already moved this round.
            if (metrics.MissingAttachmentFileCount > 0 && moved == 0)
            {
                break;
            }

            if (noProgressRounds >= 2 || remaining == 0)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        var result = MapResult(last!, pushed, pulled, tombstones);
        await RecordRoundMetaAsync(result, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private async Task RecordRoundMetaAsync(
        SyncResult result, CancellationToken cancellationToken)
    {
        if (result.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
        {
            await _store.SetMetaAsync(
                SyncMetaKeys.LastSyncAtUtc,
                _timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            await _store.SetMetaAsync(SyncMetaKeys.BackoffUntilUtc, null, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (result.NextEligibleAt is { } next)
        {
            await _store.SetMetaAsync(
                SyncMetaKeys.BackoffUntilUtc,
                next.ToString("O", CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private SyncResult MapResult(
        ContentSyncV4Result result,
        int? pushedOverride = null,
        int? pulledOverride = null,
        int? tombstonesOverride = null)
    {
        var metrics = result.Metrics;
        var pending = metrics.RemainingDirtyCount + metrics.PendingApplyCount;
        var pushed = pushedOverride ?? metrics.PushedCount;
        var pulled = pulledOverride ?? metrics.PulledCount;
        var tombstones = tombstonesOverride ?? metrics.TombstonesApplied;
        var now = _timeProvider.GetUtcNow();

        return result.Outcome switch
        {
            ContentSyncV4Outcome.Completed => new SyncResult(
                SyncOutcome.Completed, pushed, pulled, tombstones,
                PendingCount: pending, Detail: result.Diagnostic),
            ContentSyncV4Outcome.NoChange => new SyncResult(
                SyncOutcome.NoChange, pushed, pulled, tombstones,
                PendingCount: pending, Detail: result.Diagnostic),
            ContentSyncV4Outcome.PartialCompleted => new SyncResult(
                SyncOutcome.Deferred, pushed, pulled, tombstones,
                PendingCount: Math.Max(pending, 1),
                Detail: metrics.MissingAttachmentFileCount > 0
                    ? $"还有 {metrics.MissingAttachmentFileCount} 个附件未上传，补回文件后可重试。"
                    : $"还有 {pending} 项尚未同步完成，可稍后继续。"),
            ContentSyncV4Outcome.LockedPaused => new SyncResult(
                SyncOutcome.LockedPaused, pushed, pulled, tombstones,
                PendingCount: pending, Detail: "日记本已锁定，解锁后继续同步。"),
            ContentSyncV4Outcome.EncryptionRequired => new SyncResult(
                SyncOutcome.EncryptionGateBlocked, pushed, pulled, tombstones,
                PendingCount: pending,
                Detail: "还有未加密的日记内容，先完成加密再同步。"),
            ContentSyncV4Outcome.UpgradeRequired => new SyncResult(
                SyncOutcome.UpgradeRequired, pushed, pulled, tombstones,
                PendingCount: pending,
                Detail: "服务端不是当前版本的同步库，已停止写入，原数据不会被修改。"),
            ContentSyncV4Outcome.WaitingForBudget => new SyncResult(
                SyncOutcome.RateLimited, pushed, pulled, tombstones,
                PendingCount: Math.Max(pending, 1),
                NextEligibleAt: _gate.NextBudgetRecoveryAt ?? now.AddMinutes(5),
                Detail: "已达到请求频率保护，稍后会自动继续。"),
            ContentSyncV4Outcome.RetryableError => new SyncResult(
                SyncOutcome.Backoff, pushed, pulled, tombstones,
                PendingCount: Math.Max(pending, 1),
                NextEligibleAt: now.AddMinutes(1),
                Detail: "网络波动，同步已暂停，恢复后会自动继续。"),
            ContentSyncV4Outcome.NeedsBaseRefresh => new SyncResult(
                SyncOutcome.Deferred, pushed, pulled, tombstones,
                PendingCount: Math.Max(pending, 1),
                NextEligibleAt: now.AddMinutes(1),
                Detail: "同步索引需要整理，稍后会自动继续。"),
            ContentSyncV4Outcome.Cancelled => new SyncResult(
                SyncOutcome.Deferred, pushed, pulled, tombstones,
                PendingCount: pending,
                Detail: "已取消，未完成内容会在下次继续。"),
            ContentSyncV4Outcome.AbortedByContextChange => new SyncResult(
                SyncOutcome.Deferred, pushed, pulled, tombstones,
                PendingCount: pending, Detail: "同步配置已变更，本轮已安全停止。"),
            _ => new SyncResult(
                SyncOutcome.IntegrityStopped, pushed, pulled, tombstones,
                PendingCount: pending,
                Detail: "同步已安全停止，未覆盖本地数据。请确认同步目录与口令一致后再重试。"),
        };
    }

    private SyncResult MapWebDavFailure(WebDavSyncException ex) =>
        ex.Kind switch
        {
            WebDavErrorKind.Unauthorized => new SyncResult(
                SyncOutcome.Unauthorized,
                Detail: "WebDAV 账号或应用密码不正确。注意应用密码不是登录密码。"),
            WebDavErrorKind.TooManyRequests or WebDavErrorKind.LocalBudgetExceeded =>
                new SyncResult(
                    SyncOutcome.RateLimited,
                    NextEligibleAt: _gate.NextBudgetRecoveryAt
                        ?? _timeProvider.GetUtcNow().AddMinutes(5),
                    Detail: "已达到请求频率保护，稍后会自动继续。"),
            _ when ex.IsRetryable => new SyncResult(
                SyncOutcome.Backoff,
                NextEligibleAt: _timeProvider.GetUtcNow().AddMinutes(1),
                Detail: "网络波动，同步已暂停，恢复后会自动继续。"),
            _ => new SyncResult(
                SyncOutcome.Failed, Detail: $"连接同步目录失败（{ex.Kind}）。"),
        };

    // ---- status ----

    private async Task<int> PendingCountAsync(CancellationToken cancellationToken) =>
        await _store.PendingCountAsync(cancellationToken).ConfigureAwait(false)
        + _lastPendingApplyCount;

    public async Task<SyncStatus> GetStatusAsync(
        CancellationToken cancellationToken = default)
    {
        var pending = await PendingCountAsync(cancellationToken).ConfigureAwait(false);
        var lastSyncRaw = await _store.GetMetaAsync(
            SyncMetaKeys.LastSyncAtUtc, cancellationToken).ConfigureAwait(false);
        var backoffRaw = await _store.GetMetaAsync(
            SyncMetaKeys.BackoffUntilUtc, cancellationToken).ConfigureAwait(false);
        var libraryId = await _store.GetMetaAsync(
            SyncMetaKeys.LibraryId, cancellationToken).ConfigureAwait(false);
        var mode = await _store.GetMetaAsync(
            SyncMetaKeys.Mode, cancellationToken).ConfigureAwait(false);
        string? deviceId = null;
        try
        {
            deviceId = await _store.EnsureDeviceIdAsync(
                _noBackupDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            deviceId = null;
        }

        return new SyncStatus(
            PendingCount: pending,
            LastSyncAt: ParseTimestamp(lastSyncRaw),
            BackoffUntil: ParseTimestamp(backoffRaw),
            WaitingForBudget: _gate.IsWaitingForBudget,
            RequestsInWindow: _gate.RequestsInWindow,
            UploadedBytesThisMonth: 0,
            MissingAttachments: _lastMissingAttachments > 0
                ? [new SyncMissingAttachment(
                    Guid.Empty, Guid.Empty,
                    $"{_lastMissingAttachments} 个附件未上传", null)]
                : [],
            Capabilities: new SyncCapabilityInfo(null, null, null, null),
            PasswordChangedElsewhere: await _store.GetMetaAsync(
                SyncMetaKeys.PasswordChangedElsewhere, cancellationToken)
                .ConfigureAwait(false) == "1",
            KeyMaterialConflict: await _store.GetMetaAsync(
                SyncMetaKeys.KeyMaterialConflict, cancellationToken)
                .ConfigureAwait(false) == "1",
            DeviceId: deviceId,
            LibraryId: libraryId,
            Mode: mode,
            ClockSkew: null,
            RequestBudget: _gate.Budget,
            BudgetRecoveryAt: _gate.NextBudgetRecoveryAt);
    }

    private static DateTimeOffset? ParseTimestamp(string? raw) =>
        DateTimeOffset.TryParse(
            raw, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;
}
