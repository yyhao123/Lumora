namespace Shiguang.Core.Services;

/// <summary>
/// Why a lock was requested (remembered unlock, review M3): the
/// distinction is semantic, not cosmetic — a manual lock suspends
/// remembered unlock until the password is entered once, an
/// automatic lock never does.
/// </summary>
public enum DiaryLockReason
{
    /// <summary>Idle timeout, background grace, countdown: never suspends remembered unlock.</summary>
    Auto,

    /// <summary>The user's explicit "lock now": persists the remembered-unlock suspension before locking.</summary>
    Manual,
}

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
    /// True while a lock request stands deferred for unsaved content
    /// (C2 review R3/R6): the session is still unlocked and content
    /// stays visible with the deferral notice; the login page must
    /// not be presented until the retry actually locks.
    /// </summary>
    bool IsLockDeferred { get; }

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
    /// Reason of the currently deferred lock (review M3): the
    /// deferred retry must carry the original reason, with Manual
    /// winning any merge. Read by the shell gate's retry
    /// subscription when <see cref="PendingLockRetryRequested"/> fires.
    /// </summary>
    DiaryLockReason DeferredLockReason { get; }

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
        DiaryLockReason reason = DiaryLockReason.Auto,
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
    private Task<DiaryLockOutcome>? _inFlightLock;
    private DiaryLockReason _deferredReason = DiaryLockReason.Auto;

    // Single-flight merge state (review M3): a Manual request that
    // joins an in-flight Auto lock upgrades the flight — the
    // suspension is persisted before the lock lands if the flight
    // has not locked yet, and immediately after if it just has.
    private bool _manualMergeRequested;
    private bool _suspensionDoneForFlight;

    public bool IsLocking
    {
        get { lock (_gate) { return _locking; } }
    }

    public bool IsLockDeferred
    {
        get { lock (_gate) { return _deferred; } }
    }

    public DiaryLockReason DeferredLockReason
    {
        get { lock (_gate) { return _deferredReason; } }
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

    /// <summary>
    /// Single-flight entry (C2 review R6): manual lock, the idle
    /// timer, foreground return, the encryption page countdown and
    /// the deferred-lock retry all land here; concurrent callers
    /// share the one in-flight procedure instead of overwriting
    /// each other's drain/cancellation state. M13 semantics inside
    /// the procedure are unchanged.
    /// </summary>
    public Task<DiaryLockOutcome> RequestLockAsync(
        DiaryEncryption.IDiaryEncryptionSession session,
        DiaryLockReason reason = DiaryLockReason.Auto,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        TaskCompletionSource<DiaryLockOutcome> completion;
        lock (_gate)
        {
            if (_inFlightLock is { IsCompleted: false } inFlight)
            {
                // M3 single-flight merge: Manual wins. The flight
                // checks this flag before locking (and once more
                // before completing), so the suspension is never
                // dropped by joining an automatic lock.
                if (reason == DiaryLockReason.Manual)
                {
                    _manualMergeRequested = true;
                }

                return inFlight;
            }

            _manualMergeRequested = false;
            _suspensionDoneForFlight = false;

            // Reserve the slot before running the procedure: its
            // synchronous head raises LockDeferred / StateChanged,
            // and a handler re-entering here must join this flight,
            // not start a second one.
            completion = new TaskCompletionSource<DiaryLockOutcome>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightLock = completion.Task;
        }

        _ = CompleteLockAsync(completion, session, reason, cancellationToken);
        return completion.Task;
    }

    private async Task CompleteLockAsync(
        TaskCompletionSource<DiaryLockOutcome> completion,
        DiaryEncryption.IDiaryEncryptionSession session,
        DiaryLockReason reason,
        CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await RequestLockCoreAsync(session, reason, cancellationToken)
                .ConfigureAwait(false);
            // A Manual request that merged after the flight had
            // already locked still suspends before any caller sees
            // completion (M3: AlreadyLocked/deferred/manual intent
            // always suspends).
            if (EffectiveReason(reason) == DiaryLockReason.Manual && !SuspensionDone)
            {
                await SuspendOrClearAsync(session, cancellationToken).ConfigureAwait(false);
            }

            completion.TrySetResult(outcome);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private DiaryLockReason EffectiveReason(DiaryLockReason reason)
    {
        lock (_gate)
        {
            return reason == DiaryLockReason.Manual || _manualMergeRequested
                ? DiaryLockReason.Manual
                : DiaryLockReason.Auto;
        }
    }

    private bool SuspensionDone
    {
        get { lock (_gate) { return _suspensionDoneForFlight; } }
    }

    /// <summary>
    /// M3: persist the suspension (fsync) BEFORE the lock lands;
    /// persistence failure degrades to clearing custody entirely —
    /// never pretend a suspension holds that did not reach disk.
    /// </summary>
    private async Task SuspendOrClearAsync(
        DiaryEncryption.IDiaryEncryptionSession session,
        CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_suspensionDoneForFlight)
            {
                return;
            }

            _suspensionDoneForFlight = true;
        }

        var persisted = false;
        try
        {
            persisted = await session.SuspendRememberedUnlockAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            persisted = false;
        }

        if (!persisted)
        {
            try
            {
                await session.ClearRememberedUnlockAsync(
                    cancellationToken,
                    Shiguang.Core.Platform.DiaryKeyCustodyClearReason.SuspensionPersistFailureDegrade)
                    .ConfigureAwait(false);
            }
            catch
            {
                // The lock itself must still proceed.
            }
        }
    }

    private async Task<DiaryLockOutcome> RequestLockCoreAsync(
        DiaryEncryption.IDiaryEncryptionSession session,
        DiaryLockReason reason,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsUnlocked)
        {
            // M3: the manual intent was expressed even though the
            // diary is already locked — suspend all the same (this
            // is also what supersedes an in-flight one-tap attempt).
            if (EffectiveReason(reason) == DiaryLockReason.Manual)
            {
                await SuspendOrClearAsync(session, cancellationToken).ConfigureAwait(false);
            }

            return DiaryLockOutcome.AlreadyLocked;
        }

        // (iii) A dirty editor postpones the lock until the next save
        // completes or the editor closes — with the UI notice.
        if (IsDirtyProvider?.Invoke() == true)
        {
            var effective = EffectiveReason(reason);
            lock (_gate)
            {
                _deferred = true;
                // M3: the deferred retry keeps the original reason;
                // a manual deferral is never downgraded by a later
                // automatic one.
                if (effective == DiaryLockReason.Manual)
                {
                    _deferredReason = DiaryLockReason.Manual;
                }
            }

            if (effective == DiaryLockReason.Manual)
            {
                // Suspend now, not when the deferred lock finally
                // lands: the intent is expressed and a kill in
                // between must not resurrect automatic entry.
                await SuspendOrClearAsync(session, cancellationToken).ConfigureAwait(false);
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
                lock (_gate) { _deferred = false; }
                if (EffectiveReason(reason) == DiaryLockReason.Manual)
                {
                    await SuspendOrClearAsync(session, cancellationToken).ConfigureAwait(false);
                }

                session.Lock();
                return DiaryLockOutcome.LockedAfterSaveTimeout;
            }

            lock (_gate) { _deferred = false; }
            if (EffectiveReason(reason) == DiaryLockReason.Manual)
            {
                await SuspendOrClearAsync(session, cancellationToken).ConfigureAwait(false);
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
