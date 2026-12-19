using System.Security.Cryptography;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>Progress snapshot of one FTS index rebuild run.</summary>
public sealed record DiarySearchIndexRebuildProgress(
    DiaryBulkJobState State,
    int Processed,
    int Remaining,
    int Total,
    int Failed);

/// <summary>The result of one <see cref="DiarySearchIndexRebuildJob"/> run.</summary>
public sealed record DiarySearchIndexRebuildResult(
    DiaryBulkJobState FinalState,
    int Processed,
    int Failed,
    int Remaining);

/// <summary>
/// The unlock-triggered FTS index rebuild (Phase 3 B4, plan §六.3):
/// while unlocked, every live encrypted row gets its plaintext back
/// into the FTS index (decrypted through the session, handed to the
/// store at the encryption boundary); while locked those rows have no
/// index row at all (the repository clears them on lock).
///
/// The job reuses the bulk-encryption job's idempotent pattern (plan
/// §五.2): one instance at a time, pause on lock (the key is gone, so
/// the run cannot continue), resume after a fresh unlock, and the only
/// durable record of "done" is the index row itself — an interrupted
/// run resumes from <see cref="IDiarySearchIndexStore.ListUnindexedEncryptedRowsAsync"/>
/// and never processes a row twice. It never blocks the unlock: the
/// caller starts it fire-and-forget after a successful unlock and the
/// search UI shows "index rebuilding" until it completes. Rows whose
/// ciphertext fails authentication are counted as failed and skipped
/// for the run (they stay unindexed, like the bulk job's failed rows).
/// </summary>
public sealed class DiarySearchIndexRebuildJob
{
    /// <summary>Rows read per batch; the job yields after every <see cref="YieldEveryRows"/> rows.</summary>
    public const int BatchSize = 50;

    /// <summary>Yield back to the scheduler this often so editing is never starved.</summary>
    public const int YieldEveryRows = 10;

    private readonly IDiaryEncryptionSession _session;
    private readonly IDiarySearchIndexStore _store;
    private readonly SemaphoreSlim _singleInstance = new(1, 1);
    private readonly object _stateGate = new();

    private DiaryBulkJobState _state = DiaryBulkJobState.NotStarted;
    private DiarySearchIndexRebuildProgress _progress = new(DiaryBulkJobState.NotStarted, 0, 0, 0, 0);
    private bool _pauseRequested;
    private int _processed;
    private int _failed;
    private int _totalAtStart;
    private TaskCompletionSource _runEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Test/diagnostics seam: invoked after a row is read and before it
    /// is decrypted, on the job's thread. Production code never sets it.
    /// Tests use it to cancel the run mid-batch (interrupt/resume
    /// coverage).
    /// </summary>
    public Func<DiarySearchIndexRow, Task>? OnRowReadAsync { get; set; }

    public DiarySearchIndexRebuildJob(IDiaryEncryptionSession session, IDiarySearchIndexStore store)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session.StateChanged += OnSessionStateChanged;
    }

    public DiaryBulkJobState State
    {
        get { lock (_stateGate) { return _state; } }
    }

    public DiarySearchIndexRebuildProgress Progress
    {
        get { lock (_stateGate) { return _progress; } }
    }

    /// <summary>Raised whenever the progress snapshot changes (state, counts).</summary>
    public event EventHandler<DiarySearchIndexRebuildProgress>? ProgressChanged;

    /// <summary>
    /// Runs the rebuild to completion, pausing instead of failing when
    /// the diary locks. Returns false when another rebuild is already
    /// running; the caller retries later (unlock and bulk-completion
    /// triggers both call this, so a missed start is re-attempted).
    /// </summary>
    public async Task<(bool Started, DiarySearchIndexRebuildResult Result)> RunAsync(CancellationToken cancellationToken = default)
    {
        if (!await _singleInstance.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return (false, SnapshotResult());
        }

        try
        {
            return (true, await RunLockedAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _singleInstance.Release();
        }
    }

    /// <summary>Asks a running rebuild to pause at the next row boundary. The job reports <see cref="DiaryBulkJobState.Paused"/>.</summary>
    public void RequestPause()
    {
        lock (_stateGate)
        {
            _pauseRequested = true;
        }
    }

    /// <summary>
    /// Completes when the current run ends (paused or completed);
    /// already completed when no run is active. The lock-time index
    /// clearing awaits this so an in-flight upsert cannot re-add a
    /// plaintext index row after the clear.
    ///
    /// The initial TCS is never completed (no run ever started), so
    /// it cannot stand for "no run active": the state decides. The
    /// state is set to Running before the first row is read, and a
    /// run that starts while locked pauses before any upsert, so a
    /// waiter that sees "not Running" can safely proceed.
    /// </summary>
    public Task WaitForCurrentRunAsync()
    {
        lock (_stateGate)
        {
            return _state == DiaryBulkJobState.Running ? _runEnded.Task : Task.CompletedTask;
        }
    }

    /// <summary>True when no live encrypted row is missing its index row.</summary>
    public async Task<bool> IsUpToDateAsync(CancellationToken cancellationToken = default)
    {
        return await _store.CountUnindexedEncryptedRowsAsync(cancellationToken).ConfigureAwait(false) == 0;
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        // Auto-lock zeroes the Diary Key: the job cannot decrypt
        // without it, so a lock pauses the run. Resume happens only
        // after a fresh unlock (the unlock path restarts the job).
        if (!_session.IsUnlocked)
        {
            RequestPause();
        }
    }

    private async Task<DiarySearchIndexRebuildResult> RunLockedAsync(CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            _pauseRequested = false;
            // A fresh TaskCompletionSource per run: WaitForCurrentRunAsync
            // callers from the previous run already observed theirs.
            _runEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            // A fresh run re-derives its denominator from the column; a
            // resume continues the same counters (indexed rows stay
            // indexed — their index row already exists).
            var resuming = State == DiaryBulkJobState.Paused;
            if (!resuming)
            {
                _processed = 0;
                _failed = 0;
            }

            _totalAtStart = _processed + await _store.CountLiveEncryptedRowsAsync(cancellationToken).ConfigureAwait(false);
            SetState(DiaryBulkJobState.Running);
            PublishProgress();

            var skippedThisRun = new HashSet<Guid>();
            var rowsSinceYield = 0;
            var finalState = DiaryBulkJobState.Running;

            try
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (PauseRequested())
                    {
                        finalState = DiaryBulkJobState.Paused;
                        break;
                    }

                    if (!_session.IsUnlocked)
                    {
                        // Locked mid-run (auto-lock / manual lock):
                        // pause, do not fail — the user re-unlocks and
                        // the run continues from the index state.
                        finalState = DiaryBulkJobState.Paused;
                        break;
                    }

                    var rows = await _store.ListUnindexedEncryptedRowsAsync(BatchSize, cancellationToken).ConfigureAwait(false);
                    var pending = rows.Where(row => !skippedThisRun.Contains(row.Id)).ToList();
                    if (pending.Count == 0)
                    {
                        finalState = DiaryBulkJobState.Completed;
                        break;
                    }

                    foreach (var row in pending)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (PauseRequested() || !_session.IsUnlocked)
                        {
                            finalState = DiaryBulkJobState.Paused;
                            break;
                        }

                        if (OnRowReadAsync is not null)
                        {
                            await OnRowReadAsync(row).ConfigureAwait(false);
                            if (PauseRequested() || !_session.IsUnlocked)
                            {
                                finalState = DiaryBulkJobState.Paused;
                                break;
                            }
                        }

                        var outcome = await IndexOneRowAsync(row, cancellationToken).ConfigureAwait(false);
                        switch (outcome)
                        {
                            case RowOutcome.Done:
                                _processed++;
                                break;
                            case RowOutcome.Paused:
                                finalState = DiaryBulkJobState.Paused;
                                break;
                            case RowOutcome.Failed:
                                // Decryption failed (tampered / moved /
                                // unknown-key-version ciphertext) or the
                                // store refused the row: count it and
                                // skip it for this run, so a corrupt row
                                // cannot wedge the rebuild in a retry
                                // loop. It stays unindexed — the search
                                // UI's "index rebuilding" state ends
                                // with the run, and the row shows
                                // "无法解密" where it is listed.
                                _failed++;
                                skippedThisRun.Add(row.Id);
                                break;
                        }

                        PublishProgress();
                        if (finalState == DiaryBulkJobState.Paused)
                        {
                            break;
                        }

                        if (++rowsSinceYield >= YieldEveryRows)
                        {
                            rowsSinceYield = 0;
                            await Task.Yield();
                        }
                    }

                    if (finalState == DiaryBulkJobState.Paused)
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                finalState = DiaryBulkJobState.Paused;
            }

            var remaining = await _store.CountUnindexedEncryptedRowsAsync(CancellationToken.None).ConfigureAwait(false);
            SetState(finalState);
            PublishProgress(remaining);
            return new DiarySearchIndexRebuildResult(finalState, _processed, _failed, remaining);
        }
        catch (Exception)
        {
            // Self-heal: a store fault outside the row loop must not
            // wedge the job in Running forever (the search notice
            // would never clear and Resume would never retry).
            // Paused lets the next unlock / page open resume; the
            // index rows already written stay written.
            SetState(DiaryBulkJobState.Paused);
            PublishProgress();
            return SnapshotResult();
        }
        finally
        {
            TaskCompletionSource ended;
            lock (_stateGate)
            {
                ended = _runEnded;
            }

            ended.TrySetResult();
        }
    }

    private enum RowOutcome
    {
        Done,
        Failed,
        Paused,
    }

    private async Task<RowOutcome> IndexOneRowAsync(DiarySearchIndexRow row, CancellationToken cancellationToken)
    {
        string plaintext;
        try
        {
            plaintext = _session.DecryptContent(row.Id, row.StoredContent);
        }
        catch (CryptographicException)
        {
            return RowOutcome.Failed;
        }
        catch (InvalidOperationException)
        {
            // Locked between the check and the call: pause the run —
            // this is not a failed row, it is retried on resume.
            RequestPause();
            return RowOutcome.Paused;
        }

        try
        {
            await _store.UpsertIndexRowAsync(row.Id, plaintext, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return RowOutcome.Failed;
        }

        return RowOutcome.Done;
    }

    private bool PauseRequested()
    {
        lock (_stateGate)
        {
            return _pauseRequested;
        }
    }

    private void SetState(DiaryBulkJobState state)
    {
        lock (_stateGate)
        {
            _state = state;
        }
    }

    private void PublishProgress(int? remainingOverride = null)
    {
        DiarySearchIndexRebuildProgress snapshot;
        lock (_stateGate)
        {
            // The authoritative remaining is the live count the store
            // reports at run end; mid-run publishes use the cheap
            // form (total - processed).
            var remaining = remainingOverride ?? Math.Max(0, _totalAtStart - _processed);
            snapshot = new DiarySearchIndexRebuildProgress(_state, _processed, remaining, _totalAtStart, _failed);
            _progress = snapshot;
        }

        ProgressChanged?.Invoke(this, snapshot);
    }

    private DiarySearchIndexRebuildResult SnapshotResult()
    {
        lock (_stateGate)
        {
            return new DiarySearchIndexRebuildResult(
                _state, _processed, _failed, Math.Max(0, _totalAtStart - _processed));
        }
    }
}
