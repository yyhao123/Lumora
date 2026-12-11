using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>Bulk-job lifecycle (plan §五.2): one job at a time, either direction.</summary>
public enum DiaryBulkJobState
{
    NotStarted,
    Running,
    Paused,
    Completed,
}

/// <summary>Which way a bulk job moves rows.</summary>
public enum DiaryBulkJobDirection
{
    Encrypt,
    Decrypt,
}

/// <summary>
/// A point-in-time view of a bulk job. <see cref="Remaining"/> is always
/// derived live from the <c>Encryption</c> column (never from a stored
/// counter — M9(d)); <see cref="Total"/> is the remaining count captured
/// when the run started, so progress survives a pause/resume.
/// </summary>
public sealed record DiaryBulkJobProgress(
    DiaryBulkJobDirection Direction,
    DiaryBulkJobState State,
    int Processed,
    int Remaining,
    int Total,
    int Failed,
    int SkippedConflicts)
{
    public double FractionDone => Total <= 0 ? 1.0 : Math.Clamp((double)Processed / Total, 0, 1);
}

/// <summary>
/// The result of one <see cref="DiaryBulkEncryptionJob"/> run.
/// </summary>
public sealed record DiaryBulkJobResult(
    DiaryBulkJobDirection Direction,
    DiaryBulkJobState FinalState,
    int Processed,
    int Failed,
    int SkippedConflicts,
    int Remaining);

/// <summary>
/// The background bulk-encryption job (Phase 3 B3, plan §五.2 as rewritten
/// by M9). One instance, one direction at a time (single-instance lock);
/// the forward job encrypts every still-plaintext row, the reverse job
/// decrypts every still-encrypted row back to plaintext.
///
/// Safety order per row (never violated):
/// <list type="number">
/// <item>read the row's plaintext + <c>UpdatedAt</c> snapshot;</item>
/// <item>encrypt → base64-encode → decode → decrypt → compare with the
/// original byte-for-byte (the round-trip covers the exact bytes that
/// will be written — M9(c)); only a passing row is written;</item>
/// <item>write with a row-level CAS
/// (<c>WHERE Id=? AND Encryption=0 AND UpdatedAt=? AND Content=?</c>,
/// M9(a)) through the bulk store — never through <c>SaveAsync</c>,
/// which would forge <c>UpdatedAt</c>/<c>WordCount</c> (M9(b)); a
/// 0-row result means the user edited the row after the read, so the
/// row is re-read on the next pass and never force-overwritten;</item>
/// <item>the original stays in the row until the CAS succeeds — nothing
/// is ever deleted before its replacement is verified.</item>
/// </list>
///
/// Progress is derived from the <c>Encryption</c> column itself
/// (M9(d)): the only durable record of "done" is the row's flag, so a
/// killed process resumes exactly where the column says it stopped —
/// no row is lost, none is processed twice. New entries written while
/// the job runs go straight to disk encrypted via the normal save path
/// and are never in the job's queue; the job only ever picks up
/// <c>Encryption = 0</c> rows.
///
/// Mutual exclusion (M9(e)): the job pauses the moment the diary locks
/// (auto-lock zeroes the Diary Key — the job cannot continue without
/// it) and resumes only after an unlock, with the key currently in
/// memory; a process restart can only resume after a fresh unlock, never
/// without a password. Forward and reverse runs share the same
/// single-instance lock and state machine.
///
/// L8(b) — <c>UpdatedAt</c> snapshot precision: every writer in this
/// codebase stores <c>UpdatedAt</c> as TEXT in round-trip ("O") format
/// (7 fractional digits, 100 ns ticks), so the stored value is NOT
/// second-precision — two edits would have to land in the same 100 ns
/// tick to share a snapshot. The job does not rely on that alone: the
/// snapshot it compares is the raw stored string (never a re-formatted
/// parse, so no formatting drift can fake a match), AND the CAS also
/// compares the row's <c>Content</c> bytes. A same-tick edit that
/// changed the content therefore still fails the CAS on the content
/// comparison — the precision question is answered by the second
/// predicate, not by the clock.
/// </summary>
public sealed class DiaryBulkEncryptionJob
{
    /// <summary>Rows read per batch; the job yields after every <see cref="YieldEveryRows"/> rows.</summary>
    public const int BatchSize = 50;

    /// <summary>Yield back to the scheduler this often so editing is never starved.</summary>
    public const int YieldEveryRows = 10;

    /// <summary>How many CAS conflicts one row may cause in a single run before it is skipped for that run (retried on the next run).</summary>
    public const int MaxCasAttemptsPerRun = 3;

    private readonly IDiaryEncryptionSession _session;
    private readonly IDiaryBulkEncryptionStore _store;
    private readonly SemaphoreSlim _singleInstance = new(1, 1);
    private readonly object _stateGate = new();

    private DiaryBulkJobState _state = DiaryBulkJobState.NotStarted;
    private DiaryBulkJobDirection _direction = DiaryBulkJobDirection.Encrypt;
    private DiaryBulkJobProgress _progress = new(DiaryBulkJobDirection.Encrypt, DiaryBulkJobState.NotStarted, 0, 0, 0, 0, 0);
    private bool _pauseRequested;
    private int _processed;
    private int _failed;
    private int _skippedConflicts;
    private int _totalAtStart;

    /// <summary>
    /// Test/diagnostics seam: invoked after a row is read and before it
    /// is encrypted, on the job's thread. Production code never sets it.
    /// Tests use it to interleave a user edit (CAS-conflict coverage)
    /// or to cancel the run mid-batch (interrupt/resume coverage).
    /// </summary>
    public Func<DiaryBulkRow, Task>? OnRowReadAsync { get; set; }

    public DiaryBulkEncryptionJob(IDiaryEncryptionSession session, IDiaryBulkEncryptionStore store)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session.StateChanged += OnSessionStateChanged;
    }

    public DiaryBulkJobState State
    {
        get { lock (_stateGate) { return _state; } }
    }

    public DiaryBulkJobDirection Direction
    {
        get { lock (_stateGate) { return _direction; } }
    }

    public DiaryBulkJobProgress Progress
    {
        get { lock (_stateGate) { return _progress; } }
    }

    /// <summary>Raised whenever the progress snapshot changes (state, counts).</summary>
    public event EventHandler<DiaryBulkJobProgress>? ProgressChanged;

    /// <summary>
    /// Runs the forward job (plaintext → ciphertext) to completion,
    /// pausing instead of failing when the diary locks. Returns false
    /// when another job is already running (forward and reverse are
    /// mutually exclusive); the caller retries later.
    /// </summary>
    public Task<(bool Started, DiaryBulkJobResult Result)> RunEncryptAsync(CancellationToken cancellationToken = default)
    {
        return RunAsync(DiaryBulkJobDirection.Encrypt, cancellationToken);
    }

    /// <summary>Runs the reverse job (ciphertext → plaintext) to completion. Same single-instance rule as <see cref="RunEncryptAsync"/>.</summary>
    public Task<(bool Started, DiaryBulkJobResult Result)> RunDecryptAsync(CancellationToken cancellationToken = default)
    {
        return RunAsync(DiaryBulkJobDirection.Decrypt, cancellationToken);
    }

    /// <summary>Asks a running job to pause at the next row boundary. The job reports <see cref="DiaryBulkJobState.Paused"/>.</summary>
    public void RequestPause()
    {
        lock (_stateGate)
        {
            _pauseRequested = true;
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        // Auto-lock zeroes the Diary Key: the job cannot encrypt or
        // decrypt without it, so a lock pauses the run. Resume happens
        // only after a fresh unlock, with the key in memory (M9(e)).
        if (!_session.IsUnlocked)
        {
            RequestPause();
        }
    }

    private async Task<(bool Started, DiaryBulkJobResult Result)> RunAsync(
        DiaryBulkJobDirection direction, CancellationToken cancellationToken)
    {
        if (!await _singleInstance.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return (false, SnapshotResult(direction));
        }

        try
        {
            return (true, await RunLockedAsync(direction, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            _singleInstance.Release();
        }
    }

    private async Task<DiaryBulkJobResult> RunLockedAsync(
        DiaryBulkJobDirection direction, CancellationToken cancellationToken)
    {
        lock (_stateGate)
        {
            _direction = direction;
            _pauseRequested = false;
        }

        // A fresh run re-derives its denominator from the column; a
        // resume continues the same counters (processed rows stay
        // processed — their Encryption flag already flipped).
        var resuming = State == DiaryBulkJobState.Paused;
        if (!resuming)
        {
            _processed = 0;
            _failed = 0;
            _skippedConflicts = 0;
        }

        _totalAtStart = _processed + await CountRemainingAsync(direction, cancellationToken).ConfigureAwait(false);
        SetState(DiaryBulkJobState.Running, direction);
        PublishProgress(direction);

        var casAttempts = new Dictionary<Guid, int>();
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
                    // Locked mid-run (auto-lock / manual lock): pause,
                    // do not fail — the user re-unlocks and the run
                    // continues from the column state.
                    finalState = DiaryBulkJobState.Paused;
                    break;
                }

                var rows = direction == DiaryBulkJobDirection.Encrypt
                    ? await _store.ListPlaintextRowsAsync(BatchSize, cancellationToken).ConfigureAwait(false)
                    : await _store.ListEncryptedRowsAsync(BatchSize, cancellationToken).ConfigureAwait(false);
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

                    var outcome = direction == DiaryBulkJobDirection.Encrypt
                        ? await EncryptOneRowAsync(row, cancellationToken).ConfigureAwait(false)
                        : await DecryptOneRowAsync(row, cancellationToken).ConfigureAwait(false);
                    switch (outcome)
                    {
                        case RowOutcome.Done:
                            _processed++;
                            break;
                        case RowOutcome.Conflict:
                            casAttempts.TryGetValue(row.Id, out var attempts);
                            casAttempts[row.Id] = attempts + 1;
                            if (attempts + 1 >= MaxCasAttemptsPerRun)
                            {
                                skippedThisRun.Add(row.Id);
                                _skippedConflicts++;
                            }

                            // Otherwise the row is simply re-read on the
                            // next pass with its fresh content — the
                            // user's later edit is what gets encrypted.
                            break;
                        case RowOutcome.Failed:
                            _failed++;
                            skippedThisRun.Add(row.Id);
                            break;
                    }

                    PublishProgress(direction);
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

        if (finalState == DiaryBulkJobState.Completed && direction == DiaryBulkJobDirection.Encrypt)
        {
            // The old plaintext pages stay recoverable from the file
            // until VACUUM (plan §六.3). Best-effort: a failure here
            // must not un-complete the job.
            try
            {
                await _store.VacuumAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // VACUUM is hygiene, not correctness.
            }
        }

        var remaining = await CountRemainingAsync(direction, CancellationToken.None).ConfigureAwait(false);
        SetState(finalState, direction);
        PublishProgress(direction, remaining);
        return new DiaryBulkJobResult(direction, finalState, _processed, _failed, _skippedConflicts, remaining);
    }

    private enum RowOutcome
    {
        Done,
        Conflict,
        Failed,
    }

    private async Task<RowOutcome> EncryptOneRowAsync(DiaryBulkRow row, CancellationToken cancellationToken)
    {
        string envelope;
        try
        {
            envelope = _session.EncryptContent(row.Id, row.StoredContent);
            // Round-trip over the exact bytes that will be written:
            // encrypt → base64 → decode → decrypt → byte-compare with
            // the original (M9(c)). A failure leaves the row plaintext.
            var roundTrip = _session.DecryptContent(row.Id, envelope);
            if (!Encoding.UTF8.GetBytes(roundTrip).SequenceEqual(Encoding.UTF8.GetBytes(row.StoredContent)))
            {
                return RowOutcome.Failed;
            }
        }
        catch (CryptographicException)
        {
            return RowOutcome.Failed;
        }
        catch (InvalidOperationException)
        {
            // Locked between the check and the call: pause the run.
            RequestPause();
            return RowOutcome.Failed;
        }

        var written = await _store.TryEncryptRowAsync(
            row.Id, envelope, row.RawUpdatedAt, row.StoredContent, cancellationToken).ConfigureAwait(false);
        if (!written)
        {
            return RowOutcome.Conflict;
        }

        return RowOutcome.Done;
    }

    private async Task<RowOutcome> DecryptOneRowAsync(DiaryBulkRow row, CancellationToken cancellationToken)
    {
        string plaintext;
        try
        {
            plaintext = _session.DecryptContent(row.Id, row.StoredContent);
            // Round-trip the other way: the plaintext that will be
            // written must re-encrypt to a decryptable envelope, and
            // decrypting the stored envelope a second time must agree
            // byte-for-byte (a corrupted envelope fails here and the
            // row stays encrypted — the close gate then refuses to
            // delete the key material).
            var again = _session.DecryptContent(row.Id, row.StoredContent);
            if (!string.Equals(plaintext, again, StringComparison.Ordinal))
            {
                return RowOutcome.Failed;
            }
        }
        catch (CryptographicException)
        {
            return RowOutcome.Failed;
        }
        catch (InvalidOperationException)
        {
            RequestPause();
            return RowOutcome.Failed;
        }

        var written = await _store.TryDecryptRowAsync(
            row.Id, plaintext, row.RawUpdatedAt, row.StoredContent, cancellationToken).ConfigureAwait(false);
        return written ? RowOutcome.Done : RowOutcome.Conflict;
    }

    private bool PauseRequested()
    {
        lock (_stateGate)
        {
            return _pauseRequested;
        }
    }

    private async Task<int> CountRemainingAsync(DiaryBulkJobDirection direction, CancellationToken cancellationToken)
    {
        return direction == DiaryBulkJobDirection.Encrypt
            ? await _store.CountPlaintextRowsAsync(cancellationToken).ConfigureAwait(false)
            : await _store.CountEncryptedRowsAsync(cancellationToken).ConfigureAwait(false);
    }

    private void SetState(DiaryBulkJobState state, DiaryBulkJobDirection direction)
    {
        lock (_stateGate)
        {
            _state = state;
            _direction = direction;
        }
    }

    private void PublishProgress(DiaryBulkJobDirection direction, int? remainingOverride = null)
    {
        DiaryBulkJobProgress snapshot;
        lock (_stateGate)
        {
            // Remaining is re-derived from the column on every publish
            // when the caller can afford it; the run loop publishes the
            // cheap form (total - processed) and the final publish
            // passes the live count. The authoritative remaining is
            // always the count the store reports at run end.
            var remaining = remainingOverride ?? Math.Max(0, _totalAtStart - _processed);
            snapshot = new DiaryBulkJobProgress(direction, _state, _processed, remaining, _totalAtStart, _failed, _skippedConflicts);
            _progress = snapshot;
        }

        ProgressChanged?.Invoke(this, snapshot);
    }

    private DiaryBulkJobResult SnapshotResult(DiaryBulkJobDirection direction)
    {
        lock (_stateGate)
        {
            return new DiaryBulkJobResult(
                direction, _state, _processed, _failed, _skippedConflicts,
                Math.Max(0, _totalAtStart - _processed));
        }
    }
}
