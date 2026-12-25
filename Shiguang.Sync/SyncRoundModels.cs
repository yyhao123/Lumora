using Shiguang.Core.Sync;

namespace Shiguang.Sync;

/// <summary>Trigger source recorded for each unified sync round.</summary>
public enum SyncRoundTrigger
{
    Manual,
    Auto,
    Startup,
    Join,
    SingleLine,
    Maintenance,
    Foreground,
    EditorExit,
    AppClose,
    UnlockResume,
    DebouncedEdit,
}

/// <summary>High-level phase of a round or line (safe for UI/log events).</summary>
public enum SyncRoundPhase
{
    Starting,
    SpeculativePrefetch,
    Executing,
    Reconciling,
    Housekeeping,
    Completed,
    Cancelled,
    Failed,
}

/// <summary>
/// Distinct per-line outcome for a single round. Never carries
/// forward a previous round's success into an empty slot.
/// </summary>
public enum SyncLineStatus
{
    Completed,
    NoChange,
    ReusedFromJoin,
    Skipped,
    NotAllowed,
    PendingUnlock,
    Deferred,
    Backoff,
    RateLimited,
    Cancelled,
    Failed,
}

/// <summary>
/// Log- and UI-safe progress payload. Carries no plaintext,
/// raw file paths, credentials, or key material.
/// </summary>
public sealed record SyncProgressEvent(
    string RoundId,
    long BindingGeneration,
    SyncLine? Line,
    SyncRoundPhase Phase,
    int CompletedCount = 0,
    int? TotalCount = null,
    bool WaitingForBudget = false,
    DateTimeOffset? BudgetWaitUntilUtc = null);

/// <summary>Outcome of one sync line inside a single round.</summary>
public sealed record SyncLineResult(
    SyncLine Line,
    SyncLineStatus Status,
    int ConfirmedCount = 0,
    int PendingCount = 0,
    int SkippedCount = 0,
    DateTimeOffset? RetryAfterUtc = null,
    string? ErrorCategory = null,
    string? Detail = null,
    object? Metadata = null);

/// <summary>Immutable summary produced when a round ends.</summary>
public sealed record SyncRoundSummary(
    string RoundId,
    long BindingGeneration,
    SyncRoundTrigger Trigger,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset EndedAtUtc,
    IReadOnlyDictionary<SyncLine, SyncLineResult> LineResults,
    bool IsCancelled)
{
    public SyncLineResult GetLineResult(SyncLine line) =>
        LineResults.TryGetValue(line, out var result)
            ? result
            : new SyncLineResult(line, SyncLineStatus.Skipped);

    public bool HasFailures =>
        LineResults.Values.Any(r => r.Status == SyncLineStatus.Failed);

    public bool HasPartialFailure =>
        HasFailures && LineResults.Values.Any(r =>
            r.Status is SyncLineStatus.Completed or SyncLineStatus.NoChange or SyncLineStatus.ReusedFromJoin);

    public TimeSpan Duration => EndedAtUtc >= StartedAtUtc
        ? EndedAtUtc - StartedAtUtc
        : TimeSpan.Zero;
}

/// <summary>
/// Request describing one round passed to <see cref="SyncRoundScheduler"/>.
/// The scheduler freezes <paramref name="AllowedLines"/> at round start;
/// later authorization grants never expand an in-flight round.
/// </summary>
public sealed record SyncRoundRequest(
    SyncRoundTrigger Trigger,
    IReadOnlySet<SyncLine> AllowedLines,
    IReadOnlySet<SyncLine>? CompletedLines = null,
    bool DiscoverVault = false,
    Func<SyncLine, bool>? StillAuthorized = null,
    Func<CancellationToken, Task>? SideTask = null);

/// <summary>
/// Read-only speculative prefetch handle scoped to one round
/// and binding generation. Disposed by the scheduler after
/// the owning line finishes or the round aborts.
/// </summary>
public interface ISyncPrefetchHandle : IDisposable
{
    long BindingGeneration { get; }
}

/// <summary>
/// Context handed to each line adapter during a round.
/// Adapters must re-check <see cref="CanApply(SyncLine)"/> before
/// committing any local write or publishing to the server.
/// </summary>
public sealed class SyncRoundContext
{
    private readonly Func<long> _currentBindingGeneration;
    private readonly Func<SyncLine, bool> _stillAuthorized;
    private readonly Action<SyncProgressEvent> _reportProgress;
    private readonly Func<Task> _waitForPredecessors;
    private readonly Func<Task> _waitForStartGate;

    internal SyncRoundContext(
        string roundId,
        long bindingGeneration,
        SyncRoundTrigger trigger,
        IReadOnlySet<SyncLine> allowedLines,
        bool discoverVault,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken,
        Func<long> currentBindingGeneration,
        Func<SyncLine, bool> stillAuthorized,
        Action<SyncProgressEvent> reportProgress,
        Func<Task> waitForPredecessors,
        Func<Task> waitForStartGate)
    {
        RoundId = roundId;
        BindingGeneration = bindingGeneration;
        Trigger = trigger;
        AllowedLines = allowedLines;
        DiscoverVault = discoverVault;
        StartedAtUtc = startedAtUtc;
        CancellationToken = cancellationToken;
        _currentBindingGeneration = currentBindingGeneration;
        _stillAuthorized = stillAuthorized;
        _reportProgress = reportProgress;
        _waitForPredecessors = waitForPredecessors;
        _waitForStartGate = waitForStartGate;
    }

    public string RoundId { get; }
    public long BindingGeneration { get; }
    public SyncRoundTrigger Trigger { get; }
    public IReadOnlySet<SyncLine> AllowedLines { get; }
    public bool DiscoverVault { get; }
    public DateTimeOffset StartedAtUtc { get; }
    public CancellationToken CancellationToken { get; }

    public bool IsStillBound() =>
        _currentBindingGeneration() == BindingGeneration
        && !CancellationToken.IsCancellationRequested;

    public bool IsAuthorizedAtStart(SyncLine line) =>
        AllowedLines.Contains(line);

    public bool CanApply(SyncLine line) =>
        IsStillBound()
        && AllowedLines.Contains(line)
        && _stillAuthorized(line);

    /// <summary>
    /// Waits for earlier lines in the round's execution order
    /// (Diary -> Accounting -> Vault) to finish before expanding
    /// downloads, minting identities, adopting keys, or writing.
    /// </summary>
    public Task WaitForPredecessorsAsync() => _waitForPredecessors();

    /// <summary>
    /// Optional start barrier so speculative read-only probes
    /// can open local state before Diary starts its write transaction.
    /// </summary>
    public Task WaitForStartGateAsync() => _waitForStartGate();

    public void ReportProgress(
        SyncLine line,
        SyncRoundPhase phase,
        int completedCount = 0,
        int? totalCount = null,
        bool waitingForBudget = false,
        DateTimeOffset? budgetWaitUntilUtc = null)
    {
        _reportProgress(new SyncProgressEvent(
            RoundId,
            BindingGeneration,
            line,
            phase,
            completedCount,
            totalCount,
            waitingForBudget,
            budgetWaitUntilUtc));
    }
}

/// <summary>
/// Narrow contract each business sync line (Diary, Accounting, Vault)
/// implements so <see cref="SyncRoundScheduler"/> controls scheduling
/// without referencing business models, SQLite, or WebDAV clients.
/// </summary>
public interface ISyncLineAdapter
{
    SyncLine Line { get; }

    /// <summary>
    /// Executes the line inside the round. Lines that support
    /// speculative prefetch (Accounting manifest read, Vault
    /// directory listing) should perform that single read-only
    /// probe first and call <see cref="SyncRoundContext.WaitForPredecessorsAsync"/>
    /// before expanding downloads or writing.
    /// </summary>
    Task<SyncLineResult> ExecuteAsync(SyncRoundContext context);
}
