namespace Shiguang.Tests.DiaryLayoutBenchmark;

/// <summary>
/// Deterministic virtual clock for S3 layout benchmarks.
/// Advances simulated time whenever a timer waits on the rolling
/// 30-minute request budget window so multi-window transfers run
/// in minimal real wall-clock time while preserving exact simulated
/// budget wait totals.
/// </summary>
internal sealed class VirtualTimeProvider : TimeProvider
{
    private readonly object _lock = new();
    private DateTimeOffset _now;
    private long _budgetWaitTicks;

    public VirtualTimeProvider(DateTimeOffset? start = null)
    {
        Start = start ?? new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        _now = Start;
    }

    public DateTimeOffset Start { get; }

    public TimeSpan TotalBudgetWait
    {
        get
        {
            lock (_lock)
            {
                return TimeSpan.FromTicks(_budgetWaitTicks);
            }
        }
    }

    public void ResetBudgetWait()
    {
        lock (_lock)
        {
            _budgetWaitTicks = 0;
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan span)
    {
        if (span <= TimeSpan.Zero)
        {
            return;
        }

        lock (_lock)
        {
            _now += span;
        }
    }

    internal void RecordBudgetWait(TimeSpan span)
    {
        if (span <= TimeSpan.Zero)
        {
            return;
        }

        lock (_lock)
        {
            _now += span;
            _budgetWaitTicks += span.Ticks;
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period) =>
        new VirtualTimer(this, callback, state, dueTime);

    private sealed class VirtualTimer : ITimer
    {
        private readonly VirtualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private int _disposed;

        public VirtualTimer(
            VirtualTimeProvider owner,
            TimerCallback callback,
            object? state,
            TimeSpan dueTime)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            Schedule(dueTime);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Schedule(dueTime);
            return true;
        }

        private void Schedule(TimeSpan dueTime)
        {
            if (Volatile.Read(ref _disposed) != 0 || dueTime == Timeout.InfiniteTimeSpan)
            {
                return;
            }

            if (dueTime > TimeSpan.Zero)
            {
                _owner.RecordBudgetWait(dueTime);
            }

            _ = Task.Run(() =>
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    _callback(_state);
                }
            });
        }

        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
