using System.Globalization;
using System.Text.Json;

namespace Shiguang.Core.Sync;

/// <summary>Outcome of one automatic-retirement housekeeping check.</summary>
public sealed record AutoRetirementHousekeepingResult(
    bool Acted,
    string? RetiredDeviceId = null,
    AutoCleanupSkipReason Reason = AutoCleanupSkipReason.None,
    bool Elected = false,
    string? Detail = null,
    bool HasSnapshot = true,
    RetirementState State = RetirementState.Observed,
    bool PhysicalDeletionDeferred = false);

/// <summary>
/// Background automatic diary-shard retirement (2026-12-22,
/// user ruling: the user must never be asked to retire
/// anything). Runs after a successful sync round, decides
/// from that round's shard snapshot (no extra requests to
/// decide), and feeds at most one candidate into the
/// adopt-verify engine (physical deletion is deferred — no
/// reliable conditional delete; see
/// <see cref="DiaryShardRetirementResult"/>). Every gate lives in
/// <see cref="AutoCleanupPolicy"/>; this layer adds the
/// observation table, the once-a-day check throttle, failure
/// backoff, and the shared one-action-per-day slot. Failures
/// only ever delay the next check — they never surface to
/// the user and never delete anything.
/// </summary>
public sealed partial class SyncEngine
{
    /// <summary>Housekeeping evaluates at most this often (the action cap is daily anyway).</summary>
    private static readonly TimeSpan AutoRetireCheckInterval = TimeSpan.FromHours(20);

    /// <summary>Retry delay after a failed retirement attempt.</summary>
    private static readonly TimeSpan AutoRetireFailureBackoff = TimeSpan.FromHours(6);

    public async Task<AutoRetirementHousekeepingResult>
        RunAutoRetirementHousekeepingAsync(
            CancellationToken cancellationToken = default)
    {
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunAutoRetirementHousekeepingCoreAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex is SyncIntegrityException or WebDavSyncException)
        {
            InvalidateServerAssumptions();
            return new AutoRetirementHousekeepingResult(
                false, Detail: ex.Message);
        }
        finally
        {
            _roundLock.Release();
        }
    }

    private async Task<AutoRetirementHousekeepingResult>
        RunAutoRetirementHousekeepingCoreAsync(CancellationToken cancellationToken)
    {
        var snapshot = _lastShardRound;
        _lastShardRound = null;
        if (snapshot is null)
        {
            // No sharded round has run in this process (central
            // tier, locked, or housekeeping called out of
            // order): nothing to observe, nothing to do.
            return new AutoRetirementHousekeepingResult(false,
                Reason: AutoCleanupSkipReason.NoCandidate,
                Detail: "no shard round snapshot", HasSnapshot: false);
        }

        var libraryId = snapshot.LibraryId;
        var now = Now;

        // The observation table updates on every check —
        // including joining rounds and throttled checks — so
        // the inactivity clock starts as early as possible.
        var observations = AutoCleanupPolicy.UpdateObservations(
            await LoadAutoCleanupObservationsAsync(
                libraryId, "diary", cancellationToken).ConfigureAwait(false),
            snapshot.Identities, now);
        await SaveAutoCleanupObservationsAsync(
            libraryId, "diary", observations, cancellationToken)
            .ConfigureAwait(false);

        var backoffUntil = ParseMetaTime(await _store.GetMetaAsync(
            AutoCleanupKeys.BackoffUntilUtc(libraryId, "diary"), cancellationToken)
            .ConfigureAwait(false));
        if (backoffUntil is { } backoff && now < backoff)
        {
            return new AutoRetirementHousekeepingResult(false,
                Reason: AutoCleanupSkipReason.NoCandidate,
                Detail: $"backoff until {backoff:O}");
        }

        var lastCheck = ParseMetaTime(await _store.GetMetaAsync(
            AutoCleanupKeys.LastCheckAtUtc(libraryId, "diary"), cancellationToken)
            .ConfigureAwait(false));
        if (!snapshot.JoiningRound
            && lastCheck is { } check
            && now - check < AutoRetireCheckInterval)
        {
            return new AutoRetirementHousekeepingResult(false,
                Reason: AutoCleanupSkipReason.NoCandidate,
                Detail: "check throttled");
        }

        var lastAction = ParseMetaTime(await _store.GetMetaAsync(
            AutoCleanupKeys.LastActionAtUtc(libraryId), cancellationToken)
            .ConfigureAwait(false));
        var decision = AutoCleanupPolicy.Decide(
            snapshot.Identities, observations, snapshot.OwnDeviceId, now,
            budgetUsed: _gate?.RequestsInWindow ?? 0,
            budget: _gate?.Budget ?? 0,
            lastActionAtUtc: lastAction,
            joiningRound: snapshot.JoiningRound,
            legacyGate: true);

        if (decision.CandidateDeviceId is null)
        {
            // A budget skip does not consume the daily check:
            // the window recovers within the half hour, and the
            // next successful round may retry. Every other
            // verdict is stable for the day.
            if (decision.Reason != AutoCleanupSkipReason.Budget)
            {
                await _store.SetMetaAsync(
                    AutoCleanupKeys.LastCheckAtUtc(libraryId, "diary"),
                    now.ToString("O", CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
            }

            return new AutoRetirementHousekeepingResult(false,
                Reason: decision.Reason, Elected: decision.Elected);
        }

        var candidate = snapshot.Identities.First(
            i => i.DeviceId == decision.CandidateDeviceId);
        var result = await RetireDiaryShardCoreAsync(
            decision.CandidateDeviceId, cancellationToken,
            alreadySynced: true, expectedTargetHash: candidate.SignatureHash)
            .ConfigureAwait(false);
        await _store.SetMetaAsync(
            AutoCleanupKeys.LastCheckAtUtc(libraryId, "diary"),
            now.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        if (result.Retired && result.AlreadyAdopted)
        {
            // Repeat verification of a shard adopted earlier:
            // equivalence still holds, nothing was rewritten,
            // and the shared daily action slot is not spent.
            // Restart its observation clock so re-verification
            // runs on the policy cadence instead of every check.
            await SaveAutoCleanupObservationsAsync(
                libraryId, "diary",
                observations
                    .Where(o => o.DeviceId != decision.CandidateDeviceId)
                    .ToList(),
                cancellationToken).ConfigureAwait(false);
            return new AutoRetirementHousekeepingResult(false,
                RetiredDeviceId: decision.CandidateDeviceId,
                Elected: decision.Elected, Detail: result.Detail,
                State: result.State,
                PhysicalDeletionDeferred: result.PhysicalDeletionDeferred);
        }

        if (!result.Retired)
        {
            // Log-and-backoff only: the adoption half is
            // harmless, the shard is untouched, and a later
            // check retries from fresh observations.
            await _store.SetMetaAsync(
                AutoCleanupKeys.BackoffUntilUtc(libraryId, "diary"),
                (now + AutoRetireFailureBackoff)
                    .ToString("O", CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
            return new AutoRetirementHousekeepingResult(false,
                Reason: AutoCleanupSkipReason.NoCandidate,
                Elected: decision.Elected, Detail: result.Detail);
        }

        await _store.SetMetaAsync(
            AutoCleanupKeys.LastActionAtUtc(libraryId),
            now.ToString("O", CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        await _store.SetMetaAsync(
            AutoCleanupKeys.BackoffUntilUtc(libraryId, "diary"), null, cancellationToken)
            .ConfigureAwait(false);
        // The adopted shard stays on the server and stays
        // readable; restart its observation clock so the next
        // adoption verification is a policy period away, not
        // the next check. If it writes meanwhile, the changed
        // hash is witnessed against the fresh observation.
        await SaveAutoCleanupObservationsAsync(
            libraryId, "diary",
            observations
                .Where(o => o.DeviceId != decision.CandidateDeviceId)
                .ToList(),
            cancellationToken).ConfigureAwait(false);
        return new AutoRetirementHousekeepingResult(true,
            RetiredDeviceId: decision.CandidateDeviceId,
            Elected: decision.Elected, Detail: result.Detail,
            State: result.State,
            PhysicalDeletionDeferred: result.PhysicalDeletionDeferred);
    }

    internal async Task<IReadOnlyList<AutoCleanupObservation>>
        LoadAutoCleanupObservationsAsync(
            string libraryId, string line, CancellationToken cancellationToken)
    {
        var raw = await _store.GetMetaAsync(
            AutoCleanupKeys.Observations(libraryId, line), cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrEmpty(raw))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize(
                raw, SyncJsonContext.Default.ListAutoCleanupObservation) ?? [];
        }
        catch (JsonException)
        {
            // A corrupt observation table only restarts the
            // inactivity clocks — never fatal, never a reason
            // to delete sooner.
            return [];
        }
    }

    internal async Task SaveAutoCleanupObservationsAsync(
        string libraryId, string line,
        IReadOnlyList<AutoCleanupObservation> observations,
        CancellationToken cancellationToken)
    {
        await _store.SetMetaAsync(
            AutoCleanupKeys.Observations(libraryId, line),
            JsonSerializer.Serialize(
                observations.ToList(),
                SyncJsonContext.Default.ListAutoCleanupObservation),
            cancellationToken).ConfigureAwait(false);
    }
}
