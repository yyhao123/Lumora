using Shiguang.Core.Sync;

namespace Shiguang.Sync;

/// <summary>
/// Core unified round scheduler for Shiguang sync.
/// Owns:
/// - Unique round IDs and binding generation tracking.
/// - Per-binding mutual exclusion for writes.
/// - Frozen start-of-round authorization and re-checks before apply.
/// - Speculative prefetch overlap (Accounting/Vault may issue their
///   single read-only probe alongside Diary) with strict execution
///   ordering (Diary -> Accounting -> Vault).
/// - Join reuse (already-completed lines are not re-executed).
/// - Single-line scoping (never escalates to full sync).
/// - Full task observation and lease release on exception/cancel.
/// - Non-reentrant progress/completion notifications emitted outside locks.
/// </summary>
public sealed class SyncRoundScheduler : IDisposable
{
    private readonly ISyncLineAdapter _diary;
    private readonly ISyncLineAdapter _accounting;
    private readonly ISyncLineAdapter _vault;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _roundLock = new(1, 1);
    private readonly object _stateLock = new();

    private long _bindingGeneration = 1;
    private CancellationTokenSource? _activeRoundCts;
    private Task? _activeRoundTask;
    private SyncRoundSummary? _lastSummary;
    private bool _disposed;

    public SyncRoundScheduler(
        ISyncLineAdapter diary,
        ISyncLineAdapter accounting,
        ISyncLineAdapter vault,
        TimeProvider? timeProvider = null)
    {
        _diary = diary ?? throw new ArgumentNullException(nameof(diary));
        _accounting = accounting ?? throw new ArgumentNullException(nameof(accounting));
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public event EventHandler<SyncProgressEvent>? ProgressChanged;

    public event EventHandler<SyncRoundSummary>? RoundCompleted;

    public long CurrentBindingGeneration => Interlocked.Read(ref _bindingGeneration);

    public SyncRoundSummary? LastSummary
    {
        get
        {
            lock (_stateLock)
            {
                return _lastSummary;
            }
        }
    }

    /// <summary>
    /// Advances the binding generation (account switch, rebind,
    /// package switch, or lock) and cancels any in-flight round
    /// so stale prefetches and callbacks are discarded.
    /// </summary>
    public long AdvanceBindingGeneration()
    {
        CancellationTokenSource? cts;
        var next = Interlocked.Increment(ref _bindingGeneration);
        lock (_stateLock)
        {
            cts = _activeRoundCts;
        }

        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Active round already finished disposing its CTS.
        }

        return next;
    }

    /// <summary>
    /// Cancels the active round (if any), advances the binding
    /// generation, and waits for all tasks to drain cleanly.
    /// </summary>
    public async Task CancelAndWaitAsync(CancellationToken cancellationToken = default)
    {
        AdvanceBindingGeneration();
        Task? active;
        lock (_stateLock)
        {
            active = _activeRoundTask;
        }

        if (active is not null)
        {
            try
            {
                await active.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Cancelled round drained as expected.
            }
        }
    }

    public async Task<SyncRoundSummary> RunRoundAsync(
        SyncRoundRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var generationAtRequest = CurrentBindingGeneration;
        await _roundLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? linkedCts = null;
        Task<SyncRoundSummary>? roundTask = null;
        try
        {
            // If binding changed while waiting for the mutex,
            // do not run a stale round under the old request.
            var roundGeneration = CurrentBindingGeneration;
            var roundId = Guid.NewGuid().ToString("N")[..8];
            var startedAt = _timeProvider.GetUtcNow();

            if (roundGeneration != generationAtRequest)
            {
                var stale = BuildCancelledSummary(roundId, roundGeneration, request.Trigger, startedAt);
                return stale;
            }

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_stateLock)
            {
                _activeRoundCts = linkedCts;
            }

            roundTask = ExecuteRoundCoreAsync(
                roundId, roundGeneration, startedAt, request, linkedCts.Token);
            lock (_stateLock)
            {
                _activeRoundTask = roundTask;
            }

            var summary = await roundTask.ConfigureAwait(false);
            lock (_stateLock)
            {
                if (CurrentBindingGeneration == roundGeneration)
                {
                    _lastSummary = summary;
                }
            }

            // Emit completion outside _roundLock so re-entrant UI listeners never deadlock.
            RoundCompleted?.Invoke(this, summary);
            return summary;
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeRoundCts, linkedCts))
                {
                    _activeRoundCts = null;
                }

                if (ReferenceEquals(_activeRoundTask, roundTask))
                {
                    _activeRoundTask = null;
                }
            }

            linkedCts?.Dispose();
            _roundLock.Release();
        }
    }

    /// <summary>
    /// Runs exactly one line without escalating to a full multi-line round.
    /// </summary>
    public Task<SyncRoundSummary> RunSingleLineAsync(
        SyncLine line,
        SyncRoundTrigger trigger = SyncRoundTrigger.SingleLine,
        Func<SyncLine, bool>? stillAuthorized = null,
        CancellationToken cancellationToken = default)
    {
        var allowed = new HashSet<SyncLine> { line };
        return RunRoundAsync(
            new SyncRoundRequest(
                trigger,
                allowed,
                StillAuthorized: stillAuthorized),
            cancellationToken);
    }

    private async Task<SyncRoundSummary> ExecuteRoundCoreAsync(
        string roundId,
        long bindingGeneration,
        DateTimeOffset startedAt,
        SyncRoundRequest request,
        CancellationToken token)
    {
        // Freeze allowed lines at round start. Later grants never expand this set.
        var allowed = request.AllowedLines.ToHashSet();
        var completed = request.CompletedLines is null
            ? new HashSet<SyncLine>()
            : request.CompletedLines.ToHashSet();
        var stillAuthorized = request.StillAuthorized ?? (_ => true);

        EmitProgress(new SyncProgressEvent(roundId, bindingGeneration, null, SyncRoundPhase.Starting));

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = new Dictionary<SyncLine, SyncLineResult>();

        SyncRoundContext CreateContext(SyncLine line, Func<Task> waitForPredecessors) =>
            new(
                roundId,
                bindingGeneration,
                request.Trigger,
                allowed,
                request.DiscoverVault,
                startedAt,
                token,
                () => CurrentBindingGeneration,
                stillAuthorized,
                EmitProgress,
                waitForPredecessors,
                () => startGate.Task);

        // 1. Diary task (waits on startGate so Accounting/Vault read-only
        //    probes can open local state before Diary takes the SQLite write lock).
        Task<SyncLineResult> diaryTask;
        if (completed.Contains(SyncLine.Diary))
        {
            diaryTask = Task.FromResult(new SyncLineResult(SyncLine.Diary, SyncLineStatus.ReusedFromJoin));
        }
        else if (!allowed.Contains(SyncLine.Diary))
        {
            diaryTask = Task.FromResult(new SyncLineResult(SyncLine.Diary, SyncLineStatus.NotAllowed));
        }
        else
        {
            var diaryContext = CreateContext(SyncLine.Diary, () => Task.CompletedTask);
            diaryTask = RunLineSafelyAsync(_diary, diaryContext, waitForStartGate: true);
        }

        // 2. Accounting task (may overlap 1 manifest read with Diary, must wait
        //    for Diary before expanding downloads or writing).
        Task<SyncLineResult> accountingTask;
        if (completed.Contains(SyncLine.Accounting))
        {
            accountingTask = Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.ReusedFromJoin));
        }
        else if (!allowed.Contains(SyncLine.Accounting))
        {
            accountingTask = Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.NotAllowed));
        }
        else
        {
            var accountingContext = CreateContext(SyncLine.Accounting, () => diaryTask);
            accountingTask = RunLineSafelyAsync(_accounting, accountingContext, waitForStartGate: false);
        }

        var predecessors = Task.WhenAll(diaryTask, accountingTask);

        // 3. Vault task (may overlap 1 directory listing with Diary/Accounting,
        //    must wait for both predecessors before expanding downloads or writing).
        Task<SyncLineResult> vaultTask;
        if (completed.Contains(SyncLine.Vault))
        {
            vaultTask = Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.ReusedFromJoin));
        }
        else if (!allowed.Contains(SyncLine.Vault) && !request.DiscoverVault)
        {
            vaultTask = Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.NotAllowed));
        }
        else
        {
            var vaultContext = CreateContext(SyncLine.Vault, () => predecessors);
            vaultTask = RunLineSafelyAsync(_vault, vaultContext, waitForStartGate: false);
        }

        // Optional side task (e.g. join clock-skew HEAD probe).
        var sideTask = request.SideTask is null
            ? Task.CompletedTask
            : RunSideTaskSafelyAsync(request.SideTask, token);

        // Release Diary immediately after the speculative probes have been dispatched.
        startGate.TrySetResult();

        try
        {
            await Task.WhenAll(diaryTask, accountingTask, vaultTask).ConfigureAwait(false);
        }
        finally
        {
            await sideTask.ConfigureAwait(false);
        }

        results[SyncLine.Diary] = await diaryTask.ConfigureAwait(false);
        results[SyncLine.Accounting] = await accountingTask.ConfigureAwait(false);
        results[SyncLine.Vault] = await vaultTask.ConfigureAwait(false);

        var isCancelled = token.IsCancellationRequested
            || CurrentBindingGeneration != bindingGeneration
            || results.Values.Any(r => r.Status == SyncLineStatus.Cancelled);

        var endedAt = _timeProvider.GetUtcNow();
        var summary = new SyncRoundSummary(
            roundId,
            bindingGeneration,
            request.Trigger,
            startedAt,
            endedAt,
            results,
            isCancelled);

        EmitProgress(new SyncProgressEvent(
            roundId,
            bindingGeneration,
            null,
            isCancelled ? SyncRoundPhase.Cancelled
                : summary.HasFailures ? SyncRoundPhase.Failed
                : SyncRoundPhase.Completed,
            CompletedCount: results.Values.Count(r =>
                r.Status is SyncLineStatus.Completed or SyncLineStatus.NoChange or SyncLineStatus.ReusedFromJoin),
            TotalCount: results.Count));

        return summary;
    }

    private async Task<SyncLineResult> RunLineSafelyAsync(
        ISyncLineAdapter adapter,
        SyncRoundContext context,
        bool waitForStartGate)
    {
        try
        {
            if (waitForStartGate)
            {
                await context.WaitForStartGateAsync().ConfigureAwait(false);
            }

            if (context.CancellationToken.IsCancellationRequested || !context.IsStillBound())
            {
                return new SyncLineResult(adapter.Line, SyncLineStatus.Cancelled);
            }

            EmitProgress(new SyncProgressEvent(
                context.RoundId, context.BindingGeneration, adapter.Line, SyncRoundPhase.Executing));
            return await adapter.ExecuteAsync(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            context.CancellationToken.IsCancellationRequested || !context.IsStillBound())
        {
            return new SyncLineResult(adapter.Line, SyncLineStatus.Cancelled);
        }
        catch (Exception ex)
        {
            return new SyncLineResult(
                adapter.Line,
                SyncLineStatus.Failed,
                ErrorCategory: ex.GetType().Name,
                Detail: ex.Message);
        }
    }

    private static async Task RunSideTaskSafelyAsync(
        Func<CancellationToken, Task> sideTask,
        CancellationToken token)
    {
        try
        {
            await sideTask(token).ConfigureAwait(false);
        }
        catch
        {
            // Side tasks (e.g. clock-skew hint) are strictly best-effort
            // and must never fail or mask the primary round outcome.
        }
    }

    private static SyncRoundSummary BuildCancelledSummary(
        string roundId, long bindingGeneration, SyncRoundTrigger trigger, DateTimeOffset now)
    {
        var results = new Dictionary<SyncLine, SyncLineResult>
        {
            [SyncLine.Diary] = new(SyncLine.Diary, SyncLineStatus.Cancelled),
            [SyncLine.Accounting] = new(SyncLine.Accounting, SyncLineStatus.Cancelled),
            [SyncLine.Vault] = new(SyncLine.Vault, SyncLineStatus.Cancelled),
        };
        return new SyncRoundSummary(roundId, bindingGeneration, trigger, now, now, results, IsCancelled: true);
    }

    private void EmitProgress(SyncProgressEvent progress)
    {
        // Always invoked outside _roundLock / _stateLock.
        ProgressChanged?.Invoke(this, progress);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AdvanceBindingGeneration();
    }
}
