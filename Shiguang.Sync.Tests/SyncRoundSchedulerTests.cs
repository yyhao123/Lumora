using Shiguang.Core.Sync;
using Shiguang.Sync;

namespace Shiguang.Sync.Tests;

public sealed class SyncRoundSchedulerTests
{
    private sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubLineAdapter(
        SyncLine line,
        Func<SyncRoundContext, Task<SyncLineResult>> handler) : ISyncLineAdapter
    {
        public SyncLine Line => line;
        public int CallCount => Volatile.Read(ref _callCount);
        private int _callCount;

        public Task<SyncLineResult> ExecuteAsync(SyncRoundContext context)
        {
            Interlocked.Increment(ref _callCount);
            return handler(context);
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<SyncLine> AllLines =
        [SyncLine.Diary, SyncLine.Accounting, SyncLine.Vault];

    [Fact]
    public async Task Round_AllowsSpeculativePrefetchOverlap_ButExecutesInStrictOrder()
    {
        var clock = new FakeTimeProvider(T0);
        var events = new List<string>();
        var eventsLock = new object();
        void Record(string e)
        {
            lock (eventsLock) events.Add(e);
        }

        var diaryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDiaryFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accountingPrefetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var vaultPrefetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var diary = new StubLineAdapter(SyncLine.Diary, async ctx =>
        {
            Record("diary:start");
            diaryStarted.SetResult();
            await allowDiaryFinish.Task;
            Record("diary:done");
            return new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed, ConfirmedCount: 2);
        });
        var accounting = new StubLineAdapter(SyncLine.Accounting, async ctx =>
        {
            Record("accounting:prefetch");
            accountingPrefetched.SetResult();
            await ctx.WaitForPredecessorsAsync();
            Record("accounting:apply");
            return new SyncLineResult(SyncLine.Accounting, SyncLineStatus.NoChange);
        });
        var vault = new StubLineAdapter(SyncLine.Vault, async ctx =>
        {
            Record("vault:prefetch");
            vaultPrefetched.SetResult();
            await ctx.WaitForPredecessorsAsync();
            Record("vault:apply");
            return new SyncLineResult(SyncLine.Vault, SyncLineStatus.Completed, ConfirmedCount: 1);
        });

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault, clock);
        var run = scheduler.RunRoundAsync(new SyncRoundRequest(SyncRoundTrigger.Manual, AllLines));

        // Both speculative probes must complete before Diary finishes.
        await Task.WhenAll(diaryStarted.Task, accountingPrefetched.Task, vaultPrefetched.Task);
        Assert.False(run.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(5));
        allowDiaryFinish.SetResult();
        var summary = await run;

        Assert.False(summary.IsCancelled);
        Assert.False(summary.HasFailures);
        Assert.Equal(TimeSpan.FromSeconds(5), summary.Duration);
        Assert.Equal(SyncLineStatus.Completed, summary.GetLineResult(SyncLine.Diary).Status);
        Assert.Equal(SyncLineStatus.NoChange, summary.GetLineResult(SyncLine.Accounting).Status);
        Assert.Equal(SyncLineStatus.Completed, summary.GetLineResult(SyncLine.Vault).Status);

        var diaryDoneIdx = events.IndexOf("diary:done");
        var accApplyIdx = events.IndexOf("accounting:apply");
        var vaultApplyIdx = events.IndexOf("vault:apply");
        Assert.True(diaryDoneIdx < accApplyIdx, "Accounting must apply after Diary completes.");
        Assert.True(accApplyIdx < vaultApplyIdx, "Vault must apply after Accounting completes.");
    }

    [Fact]
    public async Task JoinRound_ReusesCompletedDiary_WithoutRunningItAgain()
    {
        var diary = new StubLineAdapter(SyncLine.Diary, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed)));
        var accounting = new StubLineAdapter(SyncLine.Accounting, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.Completed)));
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.NoChange)));

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault);
        var summary = await scheduler.RunRoundAsync(new SyncRoundRequest(
            SyncRoundTrigger.Join,
            AllLines,
            CompletedLines: new HashSet<SyncLine> { SyncLine.Diary },
            DiscoverVault: true));

        Assert.Equal(0, diary.CallCount);
        Assert.Equal(1, accounting.CallCount);
        Assert.Equal(1, vault.CallCount);
        Assert.Equal(SyncLineStatus.ReusedFromJoin, summary.GetLineResult(SyncLine.Diary).Status);
    }

    [Fact]
    public async Task SingleLineRound_DoesNotEscalateToOtherLines()
    {
        var diary = new StubLineAdapter(SyncLine.Diary, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed)));
        var accounting = new StubLineAdapter(SyncLine.Accounting, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.Completed)));
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.Completed)));

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault);
        var summary = await scheduler.RunSingleLineAsync(SyncLine.Accounting, SyncRoundTrigger.Startup);

        Assert.Equal(0, diary.CallCount);
        Assert.Equal(1, accounting.CallCount);
        Assert.Equal(0, vault.CallCount);
        Assert.Equal(SyncLineStatus.NotAllowed, summary.GetLineResult(SyncLine.Diary).Status);
        Assert.Equal(SyncLineStatus.Completed, summary.GetLineResult(SyncLine.Accounting).Status);
        Assert.Equal(SyncLineStatus.NotAllowed, summary.GetLineResult(SyncLine.Vault).Status);
    }

    [Fact]
    public async Task RevokingAuthorizationMidRound_BlocksApply_AndNewGrantDoesNotExpand()
    {
        var allowed = new HashSet<SyncLine> { SyncLine.Diary, SyncLine.Accounting };
        var authGranted = true;
        var diaryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? accountingCanApplyAfterWait = null;

        var diary = new StubLineAdapter(SyncLine.Diary, async _ =>
        {
            await diaryGate.Task;
            return new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed);
        });
        var accounting = new StubLineAdapter(SyncLine.Accounting, async ctx =>
        {
            await ctx.WaitForPredecessorsAsync();
            accountingCanApplyAfterWait = ctx.CanApply(SyncLine.Accounting);
            return new SyncLineResult(
                SyncLine.Accounting,
                accountingCanApplyAfterWait == true ? SyncLineStatus.Completed : SyncLineStatus.NotAllowed);
        });
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.Completed)));

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault);
        var run = scheduler.RunRoundAsync(new SyncRoundRequest(
            SyncRoundTrigger.Manual,
            allowed,
            StillAuthorized: line => line == SyncLine.Accounting ? authGranted : true));

        // Revoke accounting & grant vault while diary is running.
        authGranted = false;
        allowed.Add(SyncLine.Vault);
        diaryGate.SetResult();

        var summary = await run;
        Assert.False(accountingCanApplyAfterWait);
        Assert.Equal(SyncLineStatus.NotAllowed, summary.GetLineResult(SyncLine.Accounting).Status);
        Assert.Equal(0, vault.CallCount);
        Assert.Equal(SyncLineStatus.NotAllowed, summary.GetLineResult(SyncLine.Vault).Status);
    }

    [Fact]
    public async Task BindingChange_CancelsActiveRound_DrainsAndAllowsNextRound()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roundNumber = 0;

        var diary = new StubLineAdapter(SyncLine.Diary, async ctx =>
        {
            var current = Interlocked.Increment(ref roundNumber);
            if (current == 1)
            {
                entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ctx.CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    drained.SetResult();
                    throw;
                }
            }

            return new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed);
        });
        var accounting = new StubLineAdapter(SyncLine.Accounting, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.NoChange)));
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.NoChange)));

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault);
        var genBefore = scheduler.CurrentBindingGeneration;
        var first = scheduler.RunRoundAsync(new SyncRoundRequest(SyncRoundTrigger.Manual, AllLines));
        await entered.Task;

        await scheduler.CancelAndWaitAsync();
        Assert.True(scheduler.CurrentBindingGeneration > genBefore);
        await drained.Task;
        var firstSummary = await first;
        Assert.True(firstSummary.IsCancelled);
        Assert.Null(scheduler.LastSummary); // Stale cancelled round from old generation must not overwrite LastSummary.

        var secondSummary = await scheduler.RunRoundAsync(new SyncRoundRequest(SyncRoundTrigger.Manual, AllLines));
        Assert.False(secondSummary.IsCancelled);
        Assert.Equal(SyncLineStatus.Completed, secondSummary.GetLineResult(SyncLine.Diary).Status);
        Assert.Equal(scheduler.CurrentBindingGeneration, secondSummary.BindingGeneration);
    }

    [Fact]
    public async Task PartialFailure_PreservesSuccessfulLines_AndReportsExactStatuses()
    {
        var diary = new StubLineAdapter(SyncLine.Diary, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed, ConfirmedCount: 3)));
        var accounting = new StubLineAdapter(SyncLine.Accounting, _ =>
            throw new InvalidOperationException("boom"));
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.PendingUnlock)));

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault);
        var summary = await scheduler.RunRoundAsync(new SyncRoundRequest(SyncRoundTrigger.Manual, AllLines));

        Assert.True(summary.HasFailures);
        Assert.True(summary.HasPartialFailure);
        Assert.Equal(SyncLineStatus.Completed, summary.GetLineResult(SyncLine.Diary).Status);
        Assert.Equal(3, summary.GetLineResult(SyncLine.Diary).ConfirmedCount);
        Assert.Equal(SyncLineStatus.Failed, summary.GetLineResult(SyncLine.Accounting).Status);
        Assert.Equal(nameof(InvalidOperationException), summary.GetLineResult(SyncLine.Accounting).ErrorCategory);
        Assert.Equal(SyncLineStatus.PendingUnlock, summary.GetLineResult(SyncLine.Vault).Status);
    }

    [Fact]
    public async Task OverlappingRounds_SerializeOnSameBinding_AndEventsDoNotDeadlock()
    {
        var inFlight = 0;
        var maxInFlight = 0;
        var progressCount = 0;
        var completedCount = 0;

        var diary = new StubLineAdapter(SyncLine.Diary, async _ =>
        {
            var current = Interlocked.Increment(ref inFlight);
            maxInFlight = Math.Max(maxInFlight, current);
            await Task.Yield();
            Interlocked.Decrement(ref inFlight);
            return new SyncLineResult(SyncLine.Diary, SyncLineStatus.NoChange);
        });
        var noop = new StubLineAdapter(SyncLine.Accounting, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.NoChange)));
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.NoChange)));

        using var scheduler = new SyncRoundScheduler(diary, noop, vault);
        scheduler.ProgressChanged += (_, _) =>
        {
            Interlocked.Increment(ref progressCount);
            _ = scheduler.CurrentBindingGeneration;
        };
        scheduler.RoundCompleted += (_, _) =>
        {
            Interlocked.Increment(ref completedCount);
            _ = scheduler.LastSummary;
        };

        await Task.WhenAll(
            scheduler.RunRoundAsync(new SyncRoundRequest(SyncRoundTrigger.Manual, AllLines)),
            scheduler.RunRoundAsync(new SyncRoundRequest(SyncRoundTrigger.Auto, AllLines)));

        Assert.Equal(1, maxInFlight);
        Assert.Equal(2, completedCount);
        Assert.True(progressCount >= 4);
    }

    [Fact]
    public async Task SideTaskFailure_IsObservedAndNeverMasksPrimaryResult()
    {
        var sideRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var diary = new StubLineAdapter(SyncLine.Diary, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Diary, SyncLineStatus.Completed)));
        var accounting = new StubLineAdapter(SyncLine.Accounting, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Accounting, SyncLineStatus.NoChange)));
        var vault = new StubLineAdapter(SyncLine.Vault, _ =>
            Task.FromResult(new SyncLineResult(SyncLine.Vault, SyncLineStatus.NoChange)));

        using var scheduler = new SyncRoundScheduler(diary, accounting, vault);
        var summary = await scheduler.RunRoundAsync(new SyncRoundRequest(
            SyncRoundTrigger.Join,
            AllLines,
            SideTask: _ =>
            {
                sideRan.SetResult();
                throw new TimeoutException("clock head timed out");
            }));

        Assert.True(sideRan.Task.IsCompleted);
        Assert.False(summary.HasFailures);
        Assert.Equal(SyncLineStatus.Completed, summary.GetLineResult(SyncLine.Diary).Status);
    }

    [Fact]
    public void RequestGate_RestoresMultisetWithoutDoubleCounting_AndRecoversWithVirtualClock()
    {
        var clock = new FakeTimeProvider(T0);
        var gate = new WebDavRequestGate(budget: 3, window: TimeSpan.FromMinutes(30), timeProvider: clock);

        Assert.True(gate.TryAcquire(out var l1, out _));
        l1!.Dispose();
        var snap = gate.SnapshotTimestamps();
        Assert.Single(snap);

        // Restoring the exact same window twice must not double-count it.
        gate.RestoreTimestamps(snap);
        gate.RestoreTimestamps(snap);
        Assert.Equal(1, gate.RequestsInWindow);

        Assert.True(gate.TryAcquire(out var l2, out _));
        l2!.Dispose();
        Assert.True(gate.TryAcquire(out var l3, out _));
        l3!.Dispose();
        Assert.False(gate.TryAcquire(out _, out var retryAfter));
        Assert.NotNull(gate.NextBudgetRecoveryAt);
        Assert.True(retryAfter > TimeSpan.Zero);

        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(0, gate.RequestsInWindow);
        Assert.Null(gate.NextBudgetRecoveryAt);
        Assert.True(gate.TryAcquire(out var l4, out _));
        l4!.Dispose();
    }

    [Fact]
    public void DebounceAndBackoffPolicies_HonorVirtualClockAndRetryAfter()
    {
        var editAt = T0;
        var (allowedTooSoon, nextAt) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.DebouncedEdit, T0 + TimeSpan.FromSeconds(2), editAt, null, null);
        Assert.False(allowedTooSoon);
        Assert.Equal(T0 + SyncDebouncePolicy.EditQuietPeriod, nextAt);

        var (allowedAfterQuiet, _) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.DebouncedEdit, T0 + TimeSpan.FromSeconds(6), editAt, null, null);
        Assert.True(allowedAfterQuiet);

        var backoffUntil = T0 + TimeSpan.FromMinutes(5);
        var (manualDuringBackoff, retryAt) = SyncDebouncePolicy.Evaluate(
            SyncTrigger.Manual, T0 + TimeSpan.FromMinutes(1), null, null, backoffUntil);
        Assert.False(manualDuringBackoff);
        Assert.Equal(backoffUntil, retryAt);

        Assert.Equal(TimeSpan.FromMinutes(7), SyncBackoffPolicy.Compute(0, TimeSpan.FromMinutes(7)));
        Assert.Equal(SyncBackoffPolicy.MaxDelay, SyncBackoffPolicy.Compute(10, null, jitterFraction: 0));
    }

    [Fact]
    public void UnifiedSyncState_MigratesLegacyFlagsCorrectly()
    {
        var migrated = UnifiedSyncState.Resolve(null, null, null, diaryEnabled: true, accountingEnabled: false, vaultEnabled: false);
        Assert.True(migrated.MasterEnabled);
        Assert.True(migrated.DisclosurePending);
        Assert.True(migrated.IsLineAllowed(SyncLine.Diary));
        Assert.False(migrated.IsLineAllowed(SyncLine.Accounting));
        Assert.False(migrated.IsLineAllowed(SyncLine.Vault));

        var allThree = UnifiedSyncState.Resolve(null, null, null, true, true, true);
        Assert.True(allThree.MasterEnabled);
        Assert.True(allThree.DisclosureAcknowledged);
        Assert.False(allThree.DisclosurePending);
    }
}
