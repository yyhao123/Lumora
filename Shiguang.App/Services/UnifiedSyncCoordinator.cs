using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;

namespace Shiguang.App.Services;

/// <summary>
/// The single sync entry's coordinator (user ruling 2026-12-19):
/// diary, accounting and vault sync share ONE WebDAV configuration
/// and ONE master switch, managed only from the sync center
/// (settings page). There are no per-line opt-in switches anymore;
/// the accounting/vault panels show status and jump here.
///
/// Semantics (see <see cref="UnifiedSyncState"/>):
/// - Migration: any legacy line on => master on, those lines keep
///   running, credentials/data untouched; lines that were off stay
///   held until the one-time unified disclosure is confirmed, then
///   turn on automatically. All three legacy on => disclosure not
///   owed again.
/// - Enable (after disclosure): accounting turns on and syncs,
///   diary turns on once joined (join keeps its existing password
///   flow), vault runs only if already joined — first vault join
///   still requires master-password identity verification (that
///   is identity, not a switch): the sync center guides it inside
///   the join/enable flow when the server already holds a vault
///   (2026-12-21 — hiding it in the vault panel left factory-reset
///   joins with diary+accounting synced and the vault silently
///   behind), and a foreign vault on the server is still
///   hard-refused, never merged.
/// - Disable: all three lines stop. Server copies are kept;
///   re-enabling later does not repeat the disclosure, but the
///   vault line needs master-password verification again because
///   disabling clears its joined flag.
/// </summary>
/// <summary>Why one line did not finish the last unified round.</summary>
public enum UnifiedSyncIssue
{
    DiaryFailed,
    AccountingFailed,
    AccountingSkipped,
    VaultFailed,
    VaultJoinPending,
    /// <summary>Expected deferral, not a failure: the vault only
    /// syncs while unlocked and is never remembered, so a locked
    /// vault must not turn every round into "partially synced".</summary>
    VaultLocked,
    /// <summary>Diary locked, so accounting (keyed by the diary
    /// key) waits too; the locked diary status already says so.</summary>
    AccountingLocked,
}

/// <summary>Localized per-line partial-sync copy shared by the sync
/// center headline/detail and the sync button toast.</summary>
public static class UnifiedSyncIssueText
{
    public static IReadOnlyList<UnifiedSyncIssue> RealIssues(
        UnifiedSyncCoordinator? unified)
    {
        var issues = (unified?.LastRoundIssues ?? [])
            .Where(issue => issue is not (UnifiedSyncIssue.VaultLocked
                or UnifiedSyncIssue.AccountingLocked))
            .ToList();
        if (unified?.VaultJoinPending == true
            && !issues.Contains(UnifiedSyncIssue.VaultJoinPending))
        {
            issues.Add(UnifiedSyncIssue.VaultJoinPending);
        }

        return issues;
    }

    public static string Headline(IFuXLocalizer localizer, UnifiedSyncCoordinator? unified)
    {
        var issues = RealIssues(unified);
        return issues.Count == 0
            ? localizer.GetString("Sync.Unified.Partial")
            : string.Join(localizer.GetString("Sync.Unified.IssueSeparator"),
                issues.Select(issue => localizer.GetString(
                    $"Sync.Unified.Issue.{issue}.Headline")));
    }

    public static string Detail(IFuXLocalizer localizer, UnifiedSyncCoordinator? unified)
    {
        var issues = RealIssues(unified);
        return issues.Count == 0
            ? localizer.GetString("Sync.Unified.Partial")
            : string.Join(localizer.GetString("Sync.Unified.IssueSeparator"),
                issues.Select(issue => issue == UnifiedSyncIssue.AccountingSkipped
                    ? localizer.GetFormatString(
                        "Sync.Unified.Issue.AccountingSkipped.Detail",
                        unified?.LastAccountingResult?.SkippedRemoteRecords ?? 0)
                    : localizer.GetString($"Sync.Unified.Issue.{issue}.Detail")));
    }
}

public sealed class UnifiedSyncCoordinator
{
    private readonly ISyncLocalStore _store;
    private readonly SyncCoordinator _diary;
    private readonly AccountingSyncCoordinator _accounting;
    private readonly VaultSyncCoordinator _vault;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private UnifiedSyncState? _state;

    public UnifiedSyncCoordinator(
        ISyncLocalStore store,
        SyncCoordinator diary,
        AccountingSyncCoordinator accounting,
        VaultSyncCoordinator vault)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _diary = diary ?? throw new ArgumentNullException(nameof(diary));
        _accounting = accounting ?? throw new ArgumentNullException(nameof(accounting));
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
    }

    /// <summary>Raised when master/disclosure state may have changed.</summary>
    public event EventHandler? StateChanged;

    public bool MasterEnabled => _state?.MasterEnabled == true;

    public bool DisclosureAcknowledged => _state?.DisclosureAcknowledged == true;

    public bool DisclosurePending => _state?.DisclosurePending == true;

    /// <summary>
    /// The server holds a vault this device has not joined yet:
    /// master-password verification is still owed before the
    /// vault line can sync. Persisted (SyncMetaKeys.VaultJoinPending)
    /// so the sync center keeps reminding across restarts instead
    /// of silently leaving the vault behind after a diary join.
    /// </summary>
    public bool VaultJoinPending { get; private set; }

    public bool LastRoundIncomplete { get; private set; }

    /// <summary>Per-line reasons behind <see cref="LastRoundIncomplete"/>
    /// (plus expected locked deferrals) so the status page names the
    /// line instead of a bare "partially synced".</summary>
    public IReadOnlyList<UnifiedSyncIssue> LastRoundIssues { get; private set; } = [];

    /// <summary>Last accounting round outcome (sync-center skip/backoff line).</summary>
    public Shiguang.Core.Accounting.AccountingSyncResult? LastAccountingResult { get; private set; }

    /// <summary>Master on + disclosure satisfied for this line (vault also needs its joined flag).</summary>
    public bool IsLineAllowed(SyncLine line) => _state?.IsLineAllowed(line) == true;

    /// <summary>
    /// Loads (and if needed migrates) the unified state, then
    /// reconciles the per-line flags with it. Idempotent; safe to
    /// call from both shells and the sync center. When the master
    /// switch is on and lines were just un-held by migration, the
    /// accounting line runs a round so a second device that
    /// configured the same WebDAV pulls without further switches
    /// (diary/vault keep their own unlock triggers).
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var firstLoad = _state is null;
            _state = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (_state.NeedsMigrationPersist)
            {
                await PersistAsync(_state, cancellationToken).ConfigureAwait(false);
            }

            await ApplyLineFlagsAsync(cancellationToken).ConfigureAwait(false);
            VaultJoinPending = await _store.GetMetaAsync(
                SyncMetaKeys.VaultJoinPending, cancellationToken)
                .ConfigureAwait(false) == "1";
            if (VaultJoinPending
                && await _vault.IsEnabledAsync(cancellationToken).ConfigureAwait(false))
            {
                // Joined through the vault page meanwhile: the
                // reminder has done its job.
                VaultJoinPending = false;
                await _store.SetMetaAsync(
                    SyncMetaKeys.VaultJoinPending, null, cancellationToken)
                    .ConfigureAwait(false);
            }

            Notify();
            if (firstLoad && IsLineAllowed(SyncLine.Accounting))
            {
                // Same startup rule as the diary line: settle into
                // the main UI first, and skip entirely when the
                // last successful sync is fresh with nothing
                // pending — opening the app must not spin sync
                // when it just synced (2026-12-23 user report).
                _ = RunStartupAccountingRoundDelayedAsync();
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("UnifiedSyncCoordinator.InitializeAsync", ex);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Fresh read of the resolved state (sync center / panels).</summary>
    public async Task<UnifiedSyncState> RefreshAsync(
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        return _state!;
    }

    /// <summary>
    /// Turn the master switch on. Callers must have shown the
    /// one-time unified disclosure first unless it was already
    /// acknowledged (<see cref="DisclosureAcknowledged"/>); passing
    /// <paramref name="disclosureConfirmed"/> records that
    /// acknowledgement permanently. Runs one round per line that
    /// can run now (vault only when joined + unlocked; locked or
    /// unjoined vault waits for its unlock/verification).
    /// </summary>
    public async Task EnableAllAsync(
        bool disclosureConfirmed, CancellationToken cancellationToken = default)
    {
        await EnableLinesAsync(disclosureConfirmed, cancellationToken).ConfigureAwait(false);
        await SyncAllAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnableLinesAsync(bool disclosureConfirmed, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _state ?? await LoadStateAsync(cancellationToken)
                .ConfigureAwait(false);
            _state = current with
            {
                MasterEnabled = true,
                DisclosureAcknowledged =
                    current.DisclosureAcknowledged || disclosureConfirmed,
                NeedsMigrationPersist = false,
            };
            await PersistAsync(_state, cancellationToken).ConfigureAwait(false);
            await ApplyLineFlagsAsync(cancellationToken).ConfigureAwait(false);
            Notify();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Confirm the one-time disclosure for a migrated device and un-hold the remaining lines.</summary>
    public Task ConfirmDisclosureAsync(CancellationToken cancellationToken = default) =>
        EnableAllAsync(disclosureConfirmed: true, cancellationToken);

    /// <summary>Master switch off: diary, accounting and vault sync all stop; server copies kept.</summary>
    public async Task DisableAllAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _state ?? await LoadStateAsync(cancellationToken)
                .ConfigureAwait(false);
            _state = current with
            {
                MasterEnabled = false,
                NeedsMigrationPersist = false,
            };
            await PersistAsync(_state, cancellationToken).ConfigureAwait(false);
            await ApplyLineFlagsAsync(cancellationToken).ConfigureAwait(false);
            Notify();
        }
        finally
        {
            _lock.Release();
        }
    }

    public sealed record JoinDiscovery(bool? HasServerVault, bool Failed, VaultSyncErrorKind? VaultError = null);

    // A successful join has already completed its diary round. A deferred
    // join still goes through the normal retry/backoff gate.
    public async Task<JoinDiscovery> OnDiaryJoinedAsync(
        bool disclosureConfirmed, CancellationToken cancellationToken = default, bool diaryDone = false)
    {
        await EnableLinesAsync(disclosureConfirmed, cancellationToken).ConfigureAwait(false);
        return await RunLinesAsync(diaryDone, discover: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records/clears the vault-join reminder (see <see cref="VaultJoinPending"/>).</summary>
    public async Task SetVaultJoinPendingAsync(
        bool pending, CancellationToken cancellationToken = default)
    {
        VaultJoinPending = pending;
        await _store.SetMetaAsync(
            SyncMetaKeys.VaultJoinPending, pending ? "1" : null,
            cancellationToken).ConfigureAwait(false);
        Notify();
    }

    /// <summary>One round per line that is allowed and able to run now; failures stay per-line.</summary>
    public async Task SyncAllAsync(CancellationToken cancellationToken = default)
    {
        if (_state is null)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }

        await RunLinesAsync(false, false, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JoinDiscovery> RunLinesAsync(
        bool diaryDone, bool discover, CancellationToken token)
    {
        // At most two speculative reads: one manifest and one listing.
        // Neither can fan out or write until all predecessors have finished.
        // The clock hint runs alongside the other lines. Observe it before
        // returning, including when cancellation stops a sibling request.
        var clock = diaryDone ? _diary.MeasureJoinClockSkewAsync(token) : Task.CompletedTask;
        // Let the two read-only probes open their local state before the
        // diary reconciliation transaction contends for the same SQLite DB.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diary = !diaryDone && IsLineAllowed(SyncLine.Diary) && _diary.IsEnabled
            ? RunDiaryAsync()
            : Task.CompletedTask;
        var accounting = IsLineAllowed(SyncLine.Accounting)
            ? RunAccountingRoundAsync(token, diary)
            : Task.FromResult(true);
        var predecessors = Task.WhenAll(diary, accounting);
        var vault = RunVaultAsync();
        start.SetResult();
        try
        {
            await Task.WhenAll(predecessors, vault).ConfigureAwait(false);
        }
        finally
        {
            await clock.ConfigureAwait(false);
        }
        var discovery = await vault.ConfigureAwait(false);
        var accountingRan = await accounting.ConfigureAwait(false);
        var accountingOk = IsLineAllowed(SyncLine.Accounting)
            && accountingRan
            && LastAccountingResult is { SkippedRemoteRecords: 0 };
        var issues = new List<UnifiedSyncIssue>();
        if (_diary.IsEnabled && _diary.LastResult?.Outcome is { } diaryOutcome
            and not (SyncOutcome.Completed or SyncOutcome.NoChange
                or SyncOutcome.LockedPaused or SyncOutcome.Deferred
                or SyncOutcome.Backoff or SyncOutcome.RateLimited))
        {
            // Locked/deferred/backoff/rate-limited have their own
            // status lines; only real diary failures are partial.
            issues.Add(UnifiedSyncIssue.DiaryFailed);
        }

        if (IsLineAllowed(SyncLine.Accounting) && !accountingRan)
        {
            issues.Add(_accounting.IsUnlocked
                ? UnifiedSyncIssue.AccountingFailed
                : UnifiedSyncIssue.AccountingLocked);
        }
        else if (accountingRan && LastAccountingResult is { SkippedRemoteRecords: > 0 })
        {
            issues.Add(UnifiedSyncIssue.AccountingSkipped);
        }

        if (discovery.VaultError == VaultSyncErrorKind.Locked)
        {
            issues.Add(UnifiedSyncIssue.VaultLocked);
        }
        else if (discovery.Failed)
        {
            issues.Add(UnifiedSyncIssue.VaultFailed);
        }

        if (VaultJoinPending)
        {
            issues.Add(UnifiedSyncIssue.VaultJoinPending);
        }

        LastRoundIssues = issues;
        LastRoundIncomplete = issues.Any(issue => issue
            is not (UnifiedSyncIssue.VaultLocked or UnifiedSyncIssue.AccountingLocked));
        Notify();
        // Background housekeeping after a successful round:
        // diary shard retirement (already fired by the diary
        // round; joined here) plus accounting/vault orphan
        // mirrors. Never on a joining round, never surfaced to
        // the user; failures log and back off.
        if (!discover && (accountingOk || !discovery.Failed))
        {
            _ = RunHousekeepingAsync(accountingOk, discovery.Failed);
        }

        return discovery;

        async Task RunDiaryAsync()
        {
            await start.Task.ConfigureAwait(false);
            await _diary.SyncCoreAsync(SyncTrigger.Manual, token, hint => clock = hint)
                .ConfigureAwait(false);
        }

        async Task<JoinDiscovery> RunVaultAsync()
        {
            try
            {
                var assessment = await _vault.RunAfterAsync(predecessors, discover,
                    () => IsLineAllowed(SyncLine.Vault), token).ConfigureAwait(false);
                return new JoinDiscovery(assessment?.HasServerVault, false);
            }
            catch (VaultSyncException ex)
            {
                CrashLog.Step($"unified-sync: vault round skipped ({ex.Kind})");
                return new JoinDiscovery(null, true, ex.Kind);
            }
        }
    }

    /// <summary>
    /// Device identities on the server across all three lines
    /// (sync-center read-only diagnostics; cleanup is automatic
    /// background housekeeping, never a user action).
    /// </summary>
    public async Task<IReadOnlyList<SyncDeviceInfo>> ListSyncDevicesAsync(
        CancellationToken cancellationToken = default, bool detailed = true)
    {
        var accountingId = await _accounting.CurrentDeviceIdAsync(cancellationToken)
            .ConfigureAwait(false);
        var vaultState = await _vault.LoadStateAsync(cancellationToken)
            .ConfigureAwait(false);
        var access = await _diary.InventoryAccessAsync(cancellationToken)
            .ConfigureAwait(false);
        return access is null
            ? []
            : await SyncDeviceInventory.ListAsync(
                access.Value.Client, access.Value.DeviceId, accountingId,
                vaultState.Get(VaultSyncKeys.DeviceId), cancellationToken, detailed)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Automatic old-device cleanup after a successful unified
    /// round: joins the diary housekeeping the diary round
    /// started, then — if the shared one-action-per-day slot is
    /// still free — checks accounting/vault orphan mirrors.
    /// Cleanup is logical adoption only; physical deletion of
    /// rewritable device files is deferred (no reliable
    /// conditional delete), and adopted files keep being read.
    /// Throttled to one mirror check per 20 h, failures back
    /// off 6 h, and nothing here ever prompts the user.
    /// </summary>
    private async Task RunHousekeepingAsync(bool accountingOk, bool vaultFailed)
    {
        try
        {
            var diary = await _diary.RunAutoHousekeepingAsync()
                .ConfigureAwait(false);
            if (diary?.Acted == true)
            {
                return; // daily slot spent on the diary shard
            }

            var vaultOk = !vaultFailed
                && IsLineAllowed(SyncLine.Vault)
                && await _vault.IsEnabledAsync().ConfigureAwait(false);
            if (!accountingOk && !vaultOk)
            {
                return;
            }

            var libraryId = await _store.GetMetaAsync(SyncMetaKeys.LibraryId)
                .ConfigureAwait(false) ?? "default";
            var now = DateTimeOffset.UtcNow;
            var backoffUntil = ParseMetaTime(await _store.GetMetaAsync(
                AutoCleanupKeys.BackoffUntilUtc(libraryId, "mirrors"))
                .ConfigureAwait(false));
            if (backoffUntil is { } backoff && now < backoff)
            {
                return;
            }

            var lastCheck = ParseMetaTime(await _store.GetMetaAsync(
                AutoCleanupKeys.LastCheckAtUtc(libraryId, "mirrors"))
                .ConfigureAwait(false));
            if (lastCheck is { } check && now - check < TimeSpan.FromHours(20))
            {
                return;
            }

            var access = await _diary.InventoryAccessAsync().ConfigureAwait(false);
            if (access is null)
            {
                return;
            }

            var accountingId = await _accounting.CurrentDeviceIdAsync()
                .ConfigureAwait(false);
            var vaultState = await _vault.LoadStateAsync().ConfigureAwait(false);
            var lastAction = ParseMetaTime(await _store.GetMetaAsync(
                AutoCleanupKeys.LastActionAtUtc(libraryId)).ConfigureAwait(false));
            var result = await SyncDeviceInventory.AutoCleanOrphanMirrorsAsync(
                access.Value.Client, accountingId,
                vaultState.Get(VaultSyncKeys.DeviceId),
                await LoadObservationsAsync(libraryId, "accounting")
                    .ConfigureAwait(false),
                await LoadObservationsAsync(libraryId, "vault")
                    .ConfigureAwait(false),
                now, _diary.BudgetUsed, _diary.Budget, lastAction,
                accountingMergedAndPublished: accountingOk,
                vaultMergedAndPublished: vaultOk,
                electionOverride: diary is { HasSnapshot: true }
                    ? diary.Elected
                    : null).ConfigureAwait(false);
            await SaveObservationsAsync(
                libraryId, "accounting", result.AccountingObservations)
                .ConfigureAwait(false);
            await SaveObservationsAsync(
                libraryId, "vault", result.VaultObservations)
                .ConfigureAwait(false);
            if (result.Reason != AutoCleanupSkipReason.Budget)
            {
                await _store.SetMetaAsync(
                    AutoCleanupKeys.LastCheckAtUtc(libraryId, "mirrors"),
                    now.ToString("O", System.Globalization.CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
            }

            // State distinguishes observed / adopted (logical
            // retirement, physical deletion deferred) /
            // physically deleted — never report an adoption
            // as a deletion.
            CrashLog.Step(
                $"auto-clean-mirrors: acted={result.Acted} line={result.Line} "
                + $"reason={result.Reason} state={result.State} "
                + $"physicalDeletionDeferred={result.PhysicalDeletionDeferred}");
            if (result.Acted)
            {
                await _store.SetMetaAsync(
                    AutoCleanupKeys.LastActionAtUtc(libraryId),
                    now.ToString("O", System.Globalization.CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
                await _store.SetMetaAsync(
                    AutoCleanupKeys.BackoffUntilUtc(libraryId, "mirrors"), null)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("UnifiedSyncCoordinator.Housekeeping", ex);
            try
            {
                var libraryId = await _store.GetMetaAsync(SyncMetaKeys.LibraryId)
                    .ConfigureAwait(false) ?? "default";
                await _store.SetMetaAsync(
                    AutoCleanupKeys.BackoffUntilUtc(libraryId, "mirrors"),
                    DateTimeOffset.UtcNow.AddHours(6).ToString(
                        "O", System.Globalization.CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
            }
            catch
            {
                // Backoff persistence is best-effort; the daily
                // check throttle still bounds retries.
            }
        }
    }

    private async Task<IReadOnlyList<AutoCleanupObservation>>
        LoadObservationsAsync(string libraryId, string line)
    {
        var raw = await _store.GetMetaAsync(
            AutoCleanupKeys.Observations(libraryId, line)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return [];
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(
                raw, SyncJsonContext.Default.ListAutoCleanupObservation) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private async Task SaveObservationsAsync(
        string libraryId, string line,
        IReadOnlyList<AutoCleanupObservation> observations)
    {
        await _store.SetMetaAsync(
            AutoCleanupKeys.Observations(libraryId, line),
            System.Text.Json.JsonSerializer.Serialize(
                observations.ToList(),
                SyncJsonContext.Default.ListAutoCleanupObservation))
            .ConfigureAwait(false);
    }

    private static DateTimeOffset? ParseMetaTime(string? raw) =>
        DateTimeOffset.TryParse(
            raw, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private async Task RunStartupAccountingRoundDelayedAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (!IsLineAllowed(SyncLine.Accounting)
                || !await _diary.IsAutomaticRoundDueAsync().ConfigureAwait(false))
            {
                CrashLog.Step(
                    "sync-round: line=accounting trigger=AppOpen skipped=fresh-no-pending");
                return;
            }

            await RunAccountingRoundAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("UnifiedSyncCoordinator.StartupAccounting", ex);
        }
    }

    private async Task<bool> RunAccountingRoundAsync(
        CancellationToken cancellationToken = default, Task? diary = null)
    {
        CrashLog.Step("join-diag accounting-line-start");
        try
        {
            // The coordinator holds no per-line switch state:
            // authorize here and re-check the unified gate at
            // the moment the round applies, so closing the
            // master switch (or disclosure still being owed)
            // mid-wait stops the round before it writes.
            var result = await _accounting.SyncAfterAsync(
                    diary ?? Task.CompletedTask, cancellationToken,
                    stillAllowed: () => Task.FromResult(
                        IsLineAllowed(SyncLine.Accounting)))
                .ConfigureAwait(false);
            if (result is not null)
            {
                LastAccountingResult = result;
                CrashLog.Step(
                    $"sync-round: line=accounting downloadedMirrors={result.DownloadedMirrors} "
                    + $"uploadedMirrors={result.UploadedMirrors} "
                    + $"skippedRemote={result.SkippedRemoteRecords} "
                    + $"scanBackoffUntil={result.ScanBackoffUntil?.ToString("HH:mm") ?? "-"}");
            }

            CrashLog.Step(
                $"join-diag accounting-line-end ran={result is not null}");
            return result is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Schema/fingerprint gates stop the accounting line
            // alone and surface in the accounting panel.
            CrashLog.Step(
                $"unified-sync: accounting round skipped ({ex.GetType().Name})");
            return false;
        }
    }

    private async Task<UnifiedSyncState> LoadStateAsync(
        CancellationToken cancellationToken)
    {
        var unified = await _store.GetMetaAsync(
            SyncMetaKeys.UnifiedEnabled, cancellationToken).ConfigureAwait(false);
        var ack = await _store.GetMetaAsync(
            SyncMetaKeys.UnifiedDisclosureAcknowledged, cancellationToken)
            .ConfigureAwait(false);
        var legacy = await _store.GetMetaAsync(
            SyncMetaKeys.UnifiedLegacyLines, cancellationToken).ConfigureAwait(false);
        var diaryEnabled = await _store.GetMetaAsync(
            SyncMetaKeys.Enabled, cancellationToken).ConfigureAwait(false) == "1";
        var vaultEnabled = await _vault.IsEnabledAsync(cancellationToken)
            .ConfigureAwait(false);
        // Accounting holds no per-line switch state anymore,
        // so it contributes nothing to the legacy derivation:
        // a persisted unified state (including its recorded
        // legacy lines) still resolves exactly as before, and
        // a never-migrated device derives the master switch
        // from the diary/vault flags alone, with accounting
        // held until the one-time disclosure like any line
        // that was off.
        return UnifiedSyncState.Resolve(
            unified, ack, legacy, diaryEnabled,
            accountingEnabled: false, vaultEnabled);
    }

    private async Task PersistAsync(
        UnifiedSyncState state, CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(SyncMetaKeys.UnifiedEnabled,
            state.MasterEnabled ? "1" : "0", cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.UnifiedDisclosureAcknowledged,
            state.DisclosureAcknowledged ? "1" : null, cancellationToken)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(SyncMetaKeys.UnifiedLegacyLines,
            state.LegacyEnabledLines.Count > 0
                ? UnifiedSyncState.FormatLegacyLines(state.LegacyEnabledLines)
                : null,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reconcile per-line flags with the master state. Diary flag
    /// only turns on once joined (a library binding exists);
    /// accounting has no flag to reconcile (the unified gate is
    /// checked at round time); vault joined flag is cleared when
    /// the gate closes but never set here — setting it requires
    /// master-password verification.
    /// </summary>
    private async Task ApplyLineFlagsAsync(CancellationToken cancellationToken)
    {
        var state = _state!;
        var diaryAllowed = state.IsLineAllowed(SyncLine.Diary);
        var joined = await _store.GetMetaAsync(
            SyncMetaKeys.LibraryId, cancellationToken).ConfigureAwait(false) is not null;
        if (diaryAllowed && joined && !_diary.IsEnabled)
        {
            await _diary.SetEnabledAsync(true, cancellationToken).ConfigureAwait(false);
        }
        else if (!diaryAllowed && _diary.IsEnabled)
        {
            await _diary.SetEnabledAsync(false, cancellationToken).ConfigureAwait(false);
        }
        else if (!diaryAllowed)
        {
            // Diary coordinator may not have loaded its flag yet
            // (shell init order); clear the persisted flag too so
            // its Initialize cannot resurrect a held line.
            await _store.SetMetaAsync(SyncMetaKeys.Enabled, null, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!state.IsLineAllowed(SyncLine.Vault)
            && await _vault.IsEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            await _vault.DisableAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void Notify() => StateChanged?.Invoke(this, EventArgs.Empty);
}
