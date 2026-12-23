namespace Shiguang.Core.Sync;

/// <summary>
/// Client-side request budget + concurrency cap (plan M12
/// transport side). Every HTTP request the transport makes —
/// including probe steps and the central-manifest read-back
/// verification (sign-off S6②, counted in the budget) — acquires
/// a lease first. The engine's debounce/checkpoint rhythm (B2)
/// sits above this; the gate is the hard floor that keeps a bug
/// or a retry storm from burning the server's quota
/// （坚果云免费版 600 请求/30 分钟）.
/// </summary>
public interface IWebDavRequestGate
{
    /// <summary>
    /// Waits until both a budget slot and a concurrency slot are
    /// available, then returns the lease to hold for the duration
    /// of one HTTP request. Dispose releases the concurrency slot;
    /// the budget slot is spent, never refunded.
    /// </summary>
    Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default);

    /// <summary>Non-blocking attempt; on refusal <paramref name="retryAfter"/> estimates the wait.</summary>
    bool TryAcquire(out IDisposable? lease, out TimeSpan retryAfter);

    /// <summary>Requests spent inside the current rolling window (diagnostics/status page).</summary>
    int RequestsInWindow { get; }

    /// <summary>Rolling-window budget (status page denominator).</summary>
    int Budget { get; }

    /// <summary>
    /// When the oldest spend leaves the window, but only while
    /// the budget is actually exhausted; null otherwise. The
    /// status page shows this as the recovery estimate instead
    /// of leaving the user staring at a full budget.
    /// </summary>
    DateTimeOffset? NextBudgetRecoveryAt { get; }

    /// <summary>
    /// True while at least one caller is parked in
    /// <see cref="AcquireAsync"/> waiting for the rolling window
    /// to release budget (B1 review deviation 2): the status
    /// page presents this waiting state instead of looking hung.
    /// </summary>
    bool IsWaitingForBudget { get; }

    /// <summary>Raised when <see cref="IsWaitingForBudget"/> flips.</summary>
    event EventHandler? WaitingChanged;

    /// <summary>
    /// The rolling-window spend timestamps, for persistence
    /// into SyncMeta (韩峻定， B1 review deviation 2): a process
    /// restart must not reset the self-limit, or repeated
    /// restarts would walk through the server quota.
    /// </summary>
    IReadOnlyList<DateTimeOffset> SnapshotTimestamps();

    /// <summary>Restores persisted spend timestamps (expired ones are pruned).</summary>
    void RestoreTimestamps(IEnumerable<DateTimeOffset> timestamps);

    /// <summary>Persistence hook invoked after every spend (engine → SyncMeta).</summary>
    Action<IReadOnlyList<DateTimeOffset>>? SpendPersisted { get; set; }
}

/// <summary>
/// Rolling-window budget: at most <c>budget</c> requests in any
/// <c>window</c> span, enforced exactly with a timestamp log
/// (a classic token bucket with burst = budget could spend
/// 2×budget across a window boundary and trip the server limit;
/// the log cannot). Default is the 坚果云 free-tier self-limit
/// from the plan: 500 requests / 30 minutes, leaving headroom
/// under the server's 600 for the probe and retries; the user
/// can switch to a paid-tier budget in settings (B3) by
/// constructing the gate with a larger budget. Concurrency is
/// capped at 2–4 in flight (plan M12), default 4 — the cap
/// itself, so first-join downloads/uploads keep the gate fed
/// instead of serialising behind a narrower window
/// (2026-12-21 first-sync performance pass; the rolling
/// request budget above is unchanged).
/// </summary>
public sealed class WebDavRequestGate : IWebDavRequestGate
{
    public const int FreeTierBudget = 500;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(30);
    public const int DefaultMaxConcurrency = 4;

    private readonly int _budget;
    private readonly TimeSpan _window;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _concurrency;
    private readonly Queue<DateTimeOffset> _spent = new();
    private readonly object _lock = new();
    private int _waitingCount;

    public bool IsWaitingForBudget => Volatile.Read(ref _waitingCount) > 0;

    public event EventHandler? WaitingChanged;

    /// <summary>
    /// Optional persistence hook invoked after every spend with
    /// the current window snapshot; the sync engine wires it to
    /// SyncMeta so the window survives restarts. Fire-and-forget
    /// by contract — a persistence failure must never fail a
    /// request that already spent its slot.
    /// </summary>
    public Action<IReadOnlyList<DateTimeOffset>>? SpendPersisted { get; set; }

    /// <summary>
    /// Spend timestamps are kept at exactly the precision the
    /// persisted form carries (Unix milliseconds): the runtime
    /// clock has sub-millisecond ticks, and a spend recorded
    /// with them never compares equal to its own persisted /
    /// restored copy, so restoring the window into the shared
    /// gate after an engine rebuild double-counted every spend
    /// (250 in window became 500). Flooring at enqueue (and on
    /// restore, for any caller still handing over raw clock
    /// values) makes the in-memory log and the persisted log
    /// the same multiset; several spends inside one millisecond
    /// keep their multiplicity as duplicate entries.
    /// </summary>
    private static DateTimeOffset ToPersistedPrecision(DateTimeOffset timestamp) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timestamp.ToUnixTimeMilliseconds());

    public IReadOnlyList<DateTimeOffset> SnapshotTimestamps()
    {
        lock (_lock)
        {
            Prune(_timeProvider.GetUtcNow());
            return _spent.ToArray();
        }
    }

    public void RestoreTimestamps(IEnumerable<DateTimeOffset> timestamps)
    {
        ArgumentNullException.ThrowIfNull(timestamps);
        lock (_lock)
        {
            // Multiset merge, never append: the gate is a
            // process-wide singleton while engines are rebuilt
            // on reconfigure, so restoring the same persisted
            // window twice must not double-count it (the
            // per-engine restored flag could not see that).
            // Legitimate duplicate timestamps inside one
            // persisted list (several spends in the same
            // millisecond) keep their multiplicity: only the
            // excess over what the gate already holds is added.
            var held = _spent.GroupBy(t => t)
                .ToDictionary(g => g.Key, g => g.Count());
            var additions = new List<DateTimeOffset>();
            foreach (var group in timestamps
                         .Select(ToPersistedPrecision).GroupBy(t => t))
            {
                var excess = group.Count() - held.GetValueOrDefault(group.Key);
                for (var i = 0; i < excess; i++)
                {
                    additions.Add(group.Key);
                }
            }

            if (additions.Count > 0)
            {
                var merged = _spent.Concat(additions).OrderBy(t => t).ToList();
                _spent.Clear();
                foreach (var timestamp in merged)
                {
                    _spent.Enqueue(timestamp);
                }
            }

            Prune(_timeProvider.GetUtcNow());
        }
    }

    public WebDavRequestGate(
        int budget = FreeTierBudget,
        TimeSpan? window = null,
        int maxConcurrency = DefaultMaxConcurrency,
        TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget, 1);
        if (maxConcurrency is < 1 or > 4)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrency), maxConcurrency,
                "Sync concurrency is capped at 4 (plan M12).");
        }

        _budget = budget;
        _window = window ?? DefaultWindow;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_window, TimeSpan.Zero);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _concurrency = new SemaphoreSlim(maxConcurrency, maxConcurrency);
    }

    public int Budget => _budget;

    public DateTimeOffset? NextBudgetRecoveryAt
    {
        get
        {
            lock (_lock)
            {
                Prune(_timeProvider.GetUtcNow());
                return _spent.Count >= _budget && _spent.Count > 0
                    ? _spent.Peek() + _window
                    : null;
            }
        }
    }

    public int RequestsInWindow
    {
        get
        {
            lock (_lock)
            {
                Prune(_timeProvider.GetUtcNow());
                return _spent.Count;
            }
        }
    }

    public async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken = default)
    {
        await _concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                TimeSpan wait;
                lock (_lock)
                {
                    var now = _timeProvider.GetUtcNow();
                    Prune(now);
                    if (_spent.Count < _budget)
                    {
                        _spent.Enqueue(ToPersistedPrecision(now));
                        PersistLocked();
                        return new Lease(_concurrency);
                    }

                    wait = _spent.Peek() + _window - now;
                    if (wait <= TimeSpan.Zero)
                    {
                        wait = TimeSpan.FromMilliseconds(50);
                    }
                }

                // Budget exhausted: wait for the oldest spend to
                // leave the window. The concurrency slot is held
                // while waiting, which bounds how many callers can
                // pile up here; the engine sees a slow round, not
                // a failure, and manual sync remains cancellable.
                // The wait is published (IsWaitingForBudget) so the
                // status page shows 等待限流窗口 instead of a hang
                // (B1 review deviation 2); the engine always passes
                // its cancellation token through.
                if (Interlocked.Increment(ref _waitingCount) == 1)
                {
                    WaitingChanged?.Invoke(this, EventArgs.Empty);
                }

                try
                {
                    await Task.Delay(wait, _timeProvider, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    if (Interlocked.Decrement(ref _waitingCount) == 0)
                    {
                        WaitingChanged?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
        }
        catch
        {
            _concurrency.Release();
            throw;
        }
    }

    public bool TryAcquire(out IDisposable? lease, out TimeSpan retryAfter)
    {
        lease = null;
        retryAfter = TimeSpan.Zero;
        if (!_concurrency.Wait(0))
        {
            retryAfter = TimeSpan.FromMilliseconds(100);
            return false;
        }

        lock (_lock)
        {
            var now = _timeProvider.GetUtcNow();
            Prune(now);
            if (_spent.Count < _budget)
            {
                _spent.Enqueue(ToPersistedPrecision(now));
                PersistLocked();
                lease = new Lease(_concurrency);
                return true;
            }

            retryAfter = _spent.Peek() + _window - now;
            if (retryAfter < TimeSpan.Zero)
            {
                retryAfter = TimeSpan.Zero;
            }
        }

        _concurrency.Release();
        return false;
    }

    private void PersistLocked()
    {
        var hook = SpendPersisted;
        if (hook is null)
        {
            return;
        }

        var snapshot = _spent.ToArray();
        // Outside the lock would race snapshot order; the hook
        // contract is fire-and-forget and cheap (engine queues
        // the SyncMeta write), so invoke inline but never let it
        // break the spend.
        try
        {
            hook(snapshot);
        }
        catch
        {
            // Persistence is best-effort at spend time; the 429
            // backoff path persists again.
        }
    }

    private void Prune(DateTimeOffset now)
    {
        var cutoff = now - _window;
        while (_spent.Count > 0 && _spent.Peek() <= cutoff)
        {
            _spent.Dequeue();
        }
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
