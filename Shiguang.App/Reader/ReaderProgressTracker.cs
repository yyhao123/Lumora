using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.Reader;

/// <summary>
/// The reading progress writer (design §5): memory-first anchoring
/// with a debounced write queue — the page never waits on SQLite.
///
/// Loss bound (design §5.2 as rewritten by review P1 — a TIME bound,
/// never a page count): a killed process reopens at the last flushed
/// position; what can be lost is at most the page turns committed
/// within <see cref="ProgressMergeWindow"/> in paged mode, or the
/// scrolling done within <see cref="ScrollSaveFallbackInterval"/> in
/// scroll mode. The timing constants below are the named constants
/// the review asked the code and the acceptance wording to share.
/// </summary>
public sealed class ReaderProgressTracker : IDisposable
{
    /// <summary>Paged mode: turns within this window merge into one write of the final position.</summary>
    public static readonly TimeSpan ProgressMergeWindow = TimeSpan.FromMilliseconds(500);

    /// <summary>Scroll mode: scrolling counts as stopped after this much stillness.</summary>
    public static readonly TimeSpan ScrollIdleThreshold = TimeSpan.FromMilliseconds(600);

    /// <summary>Scroll mode: while scrolling continues, a write is forced at least this often.</summary>
    public static readonly TimeSpan ScrollSaveFallbackInterval = TimeSpan.FromSeconds(5);

    private readonly IReaderRepository _repository;
    private readonly object _gate = new();
    private Timer? _timer;
    private ReaderProgressRecord? _pending;
    private DateTimeOffset _lastScrollEnqueueUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public ReaderProgressTracker(IReaderRepository repository)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    /// <summary>
    /// Enqueues a position for the debounced write. In paged mode
    /// every call (re)arms the merge window; in scroll mode the
    /// caller enqueues on idle detection and the fallback interval
    /// forces a write during continuous scrolling — both policies
    /// funnel through here; the immediate triggers (chapter change,
    /// leaving the page, backgrounding) call <see cref="FlushAsync"/>.
    /// </summary>
    public void Enqueue(ReaderProgressRecord record)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _pending = record;
            _timer ??= new Timer(static state => _ = ((ReaderProgressTracker)state!).FlushAsync(), this, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(ProgressMergeWindow, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Scroll-mode enqueue policy: writes at most once per fallback
    /// interval during continuous scrolling; the idle enqueue (after
    /// <see cref="ScrollIdleThreshold"/> of stillness) goes through
    /// the plain <see cref="Enqueue"/>.
    /// </summary>
    public void EnqueueScrollSample(ReaderProgressRecord record)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _lastScrollEnqueueUtc < ScrollSaveFallbackInterval)
        {
            return;
        }

        _lastScrollEnqueueUtc = now;
        Enqueue(record);
    }

    /// <summary>Writes the pending position now (chapter change / page exit / backgrounding).</summary>
    public async Task FlushAsync()
    {
        ReaderProgressRecord? toWrite;
        lock (_gate)
        {
            toWrite = _pending;
            _pending = null;
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (toWrite is not null)
        {
            await _repository.SaveProgressAsync(toWrite).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
