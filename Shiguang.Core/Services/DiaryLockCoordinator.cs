namespace Shiguang.Core.Services;

/// <summary>Outcome of a lock request through <see cref="IDiaryLockCoordinator"/>.</summary>
public enum DiaryLockOutcome
{
    /// <summary>The diary locked: no save was in flight (or it finished in time) and the key is now zeroed.</summary>
    Locked,

    /// <summary>
    /// Locking was postponed because the editor has unsaved content
    /// (<see cref="IDiaryLockCoordinator.IsDirtyProvider"/>). The caller
    /// should retry after the next save completes or the editor closes;
    /// <see cref="IDiaryLockCoordinator.LockDeferred"/> fired with the
    /// user-facing notice.
    /// </summary>
    DeferredForUnsavedContent,

    /// <summary>
    /// A save was still in flight when the bounded wait expired: the
    /// save was asked to cancel and reports an error instead of landing,
    /// and the diary locked anyway. The caller surfaces the timeout.
    /// </summary>
    LockedAfterSaveTimeout,

    /// <summary>The diary was already locked; nothing to do.</summary>
    AlreadyLocked,
}

/// <summary>
/// The save ↔ lock mutual-exclusion gate (Phase 3 B3, plan §六.5 / R9
/// frozen scheme, M13). Exactly one concern lives here:
///
/// <list type="bullet">
/// <item>content saves register as in-flight; while "locking" is set,
/// new saves are refused outright (no memory draft, no disk draft —
/// the refused save stays dirty in the editor and retries after
/// unlock);</item>
/// <item>locking waits a bounded time for in-flight saves to finish;
/// on timeout the in-flight save is asked to cancel and errors instead
/// of landing;</item>
/// <item>while the editor reports unsaved content, locking is deferred
/// until the next save completes or the editor closes, and the UI is
/// told to say so — the deferral ends at one of those two events, it
/// is not an indefinite postponement (in practice the autosaver bounds
/// the wait; the lock is never forced over unsaved content, because
/// forcing it would discard exactly the content autosave exists to
/// protect).</item>
/// </list>
/// </summary>
public interface IDiaryLockCoordinator
{
    /// <summary>True while a lock request is waiting for in-flight saves to drain.</summary>
    bool IsLocking { get; }

    /// <summary>
    /// The editor's dirty flag, supplied by the editor view-model.
    /// Null means "no editor is open / nothing unsaved".
    /// </summary>
    Func<bool>? IsDirtyProvider { get; set; }

    /// <summary>How long <see cref="RequestLockAsync"/> waits for in-flight saves. Default 5 seconds.</summary>
    TimeSpan SaveDrainTimeout { get; set; }

    /// <summary>Raised when a lock is deferred for unsaved content, with the user-facing notice text.</summary>
    event EventHandler<string>? LockDeferred;

    /// <summary>Raised when a save completes while a lock was deferred, so the caller can retry the lock.</summary>
    event EventHandler? PendingLockRetryRequested;

    /// <summary>
    /// Registers an in-flight content save. Returns false when the
    /// diary is locking or locked — the caller must refuse the save
    /// (throw <see cref="DiaryEncryption.DiaryEncryptionLockedException"/>)
    /// and must NOT call <see cref="EndSave"/> for a refused save.
    /// A true result must be balanced by exactly one
    /// <see cref="EndSave"/> call.
    /// </summary>
    bool TryBeginSave();

    /// <summary>Marks one in-flight content save finished (success or failure).</summary>
    void EndSave();

    /// <summary>
    /// True after a lock request timed out waiting for a save: saves
    /// in flight should abort instead of landing. Checked by the
    /// repository at its write points.
    /// </summary>
    bool IsCancellationRequested { get; }

    /// <summary>Throws <see cref="OperationCanceledException"/> when a timed-out lock asked in-flight saves to cancel.</summary>
    void ThrowIfLockCancellationRequested();

    /// <summary>
    /// The editor reports a save completed (manual or auto): clears the
    /// dirty-deferral and asks any deferred lock to retry.
    /// </summary>
    void NotifySaveCompleted();

    /// <summary>The editor closed: clears the dirty-deferral and asks any deferred lock to retry.</summary>
    void NotifyEditorClosed();

    /// <summary>
    /// Runs the lock procedure against <paramref name="session"/>:
    /// dirty-deferral, then bounded drain-wait, then the actual lock
    /// (the session zeroes the Diary Key). The session itself is locked
    /// only through this method or an explicit user lock action.
    /// </summary>
    Task<DiaryLockOutcome> RequestLockAsync(
        DiaryEncryption.IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IDiaryLockCoordinator"/>
public sealed class DiaryLockCoordinator : IDiaryLockCoordinator
{
    private readonly object _gate = new();
    private int _inFlightSaves;
    private bool _locking;
    private bool _deferred;
    private CancellationTokenSource? _cancelInFlight;
    private TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsLocking
    {
        get { lock (_gate) { return _locking; } }
    }

    public Func<bool>? IsDirtyProvider { get; set; }

    public TimeSpan SaveDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public event EventHandler<string>? LockDeferred;

    public event EventHandler? PendingLockRetryRequested;

    public bool TryBeginSave()
    {
        lock (_gate)
        {
            if (_locking)
            {
                return false;
            }

            _inFlightSaves++;
            return true;
        }
    }

    public void EndSave()
    {
        TaskCompletionSource? toComplete = null;
        lock (_gate)
        {
            if (_inFlightSaves > 0)
            {
                _inFlightSaves--;
            }

            if (_inFlightSaves == 0 && _locking)
            {
                toComplete = _drained;
            }
        }

        toComplete?.TrySetResult();
    }

    public bool IsCancellationRequested
    {
        get { lock (_gate) { return _cancelInFlight?.IsCancellationRequested ?? false; } }
    }

    public void ThrowIfLockCancellationRequested()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cancelInFlight;
        }

        cts?.Token.ThrowIfCancellationRequested();
    }

    public void NotifySaveCompleted()
    {
        var wasDeferred = false;
        lock (_gate)
        {
            wasDeferred = _deferred;
            _deferred = false;
        }

        if (wasDeferred)
        {
            PendingLockRetryRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public void NotifyEditorClosed()
    {
        var wasDeferred = false;
        lock (_gate)
        {
            wasDeferred = _deferred;
            _deferred = false;
        }

        if (wasDeferred)
        {
            PendingLockRetryRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task<DiaryLockOutcome> RequestLockAsync(
        DiaryEncryption.IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsUnlocked)
        {
            return DiaryLockOutcome.AlreadyLocked;
        }

        // (iii) A dirty editor postpones the lock until the next save
        // completes or the editor closes — with the UI notice.
        if (IsDirtyProvider?.Invoke() == true)
        {
            lock (_gate)
            {
                _deferred = true;
            }

            LockDeferred?.Invoke(this, DiaryEncryption.DiaryEncryptionCopy.LockDeferredForUnsavedContent);
            return DiaryLockOutcome.DeferredForUnsavedContent;
        }

        Task drain;
        lock (_gate)
        {
            _locking = true;
            _cancelInFlight = new CancellationTokenSource();
            drain = _inFlightSaves == 0
                ? Task.CompletedTask
                : _drained.Task;
        }

        try
        {
            // (i) Bounded wait for the in-flight save to finish.
            var completed = await Task.WhenAny(drain, Task.Delay(SaveDrainTimeout, cancellationToken))
                .ConfigureAwait(false) == drain;
            if (!completed)
            {
                // Timeout: cancel the save (it errors instead of
                // landing) and lock anyway — nothing is in flight
                // anymore once the cancellation is observed.
                CancellationTokenSource? cts;
                lock (_gate)
                {
                    cts = _cancelInFlight;
                }

                cts?.Cancel();
                session.Lock();
                return DiaryLockOutcome.LockedAfterSaveTimeout;
            }

            session.Lock();
            return DiaryLockOutcome.Locked;
        }
        finally
        {
            lock (_gate)
            {
                _locking = false;
                _cancelInFlight?.Dispose();
                _cancelInFlight = null;
                _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }
}
