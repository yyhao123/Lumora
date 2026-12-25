using System.Diagnostics;
using System.Text.Json;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;

namespace Shiguang.Tests.DiaryLayoutValidation;

/// <summary>
/// Absolute-deadline virtual clock for S3-B.
/// Unlike S3's per-timer additive clock, all timers scheduled for the
/// same absolute deadline fire together when simulated time advances
/// to that deadline. Also tracks the exact time union during which
/// at least one request is blocked waiting for rolling budget.
/// </summary>
internal sealed class CalibratedVirtualClock : TimeProvider
{
    private readonly object _lock = new();
    private DateTimeOffset _now;
    private readonly SortedDictionary<DateTimeOffset, List<ScheduledTimer>> _queue = new();
    private bool _pumping;

    private int _activeBlockedCount;
    private DateTimeOffset? _unionBlockedStart;
    private long _unionBlockedTicks;
    private long _cumulativeWaitTicks;

    public CalibratedVirtualClock(DateTimeOffset? start = null)
    {
        Start = start ?? new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);
        _now = Start;
    }

    public DateTimeOffset Start { get; }
    public TimeSpan VirtualElapsed { get { lock (_lock) return _now - Start; } }
    public TimeSpan UnionBudgetBlocked { get { lock (_lock) return TimeSpan.FromTicks(_unionBlockedTicks); } }
    public TimeSpan CumulativeTaskWait { get { lock (_lock) return TimeSpan.FromTicks(_cumulativeWaitTicks); } }

    public (TimeSpan Elapsed, TimeSpan UnionBlocked, TimeSpan CumulativeWait) SnapshotCounters()
    {
        lock (_lock)
        {
            return (_now - Start, TimeSpan.FromTicks(_unionBlockedTicks), TimeSpan.FromTicks(_cumulativeWaitTicks));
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
        if (span <= TimeSpan.Zero) return;
        lock (_lock)
        {
            _now += span;
        }
    }

    public void NotifyTaskWaitCompleted(TimeSpan waited)
    {
        if (waited <= TimeSpan.Zero) return;
        lock (_lock)
        {
            _cumulativeWaitTicks += waited.Ticks;
        }
    }

    public override ITimer CreateTimer(
        TimerCallback callback, object? state,
        TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ScheduledTimer(this, callback, state);
        if (dueTime != Timeout.InfiniteTimeSpan)
        {
            Schedule(timer, dueTime);
        }

        return timer;
    }

    private void Schedule(ScheduledTimer timer, TimeSpan dueTime)
    {
        var clamped = dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime;
        lock (_lock)
        {
            if (timer.IsDisposed) return;

            var wasWaiting = timer.IsWaiting;
            timer.IsWaiting = true;
            timer.WaitStart = _now;
            if (!wasWaiting)
            {
                if (_activeBlockedCount == 0)
                {
                    _unionBlockedStart = _now;
                }

                _activeBlockedCount++;
            }

            var deadline = _now + clamped;
            if (!_queue.TryGetValue(deadline, out var list))
            {
                list = [];
                _queue[deadline] = list;
            }

            list.Add(timer);
            timer.Deadline = deadline;

            // Fire on a background pump so concurrent callers that enter
            // CreateTimer within the same burst batch onto the same deadline.
            if (!_pumping)
            {
                _pumping = true;
                _ = Task.Run(PumpLoopAsync);
            }
        }
    }

    private void UnscheduleLocked(ScheduledTimer timer)
    {
        if (timer.IsWaiting)
        {
            timer.IsWaiting = false;
            var waited = _now - timer.WaitStart;
            if (waited > TimeSpan.Zero)
            {
                _cumulativeWaitTicks += waited.Ticks;
            }

            _activeBlockedCount = Math.Max(0, _activeBlockedCount - 1);
            if (_activeBlockedCount == 0 && _unionBlockedStart is { } start)
            {
                var delta = _now - start;
                if (delta > TimeSpan.Zero)
                {
                    _unionBlockedTicks += delta.Ticks;
                }

                _unionBlockedStart = null;
            }
        }

        if (timer.Deadline is { } d && _queue.TryGetValue(d, out var list))
        {
            list.Remove(timer);
            if (list.Count == 0)
            {
                _queue.Remove(d);
            }
        }

        timer.Deadline = null;
    }

    private async Task PumpLoopAsync()
    {
        while (true)
        {
            // Brief real-time coalesce window lets sibling concurrent callers
            // that computed wait at the same virtual instant register their
            // timers before we advance _now (avoids stale now+30m -> 60m jump).
            await Task.Delay(1).ConfigureAwait(false);

            List<ScheduledTimer> toFire = [];
            lock (_lock)
            {
                if (_queue.Count == 0)
                {
                    _pumping = false;
                    return;
                }

                var earliest = _queue.Keys.First();
                if (earliest > _now)
                {
                    if (_activeBlockedCount > 0 && _unionBlockedStart is { } start)
                    {
                        var delta = earliest - _now;
                        // Only count elapsed time once per advance.
                        _unionBlockedTicks += delta.Ticks;
                        _unionBlockedStart = earliest;
                    }

                    _now = earliest;
                }

                while (_queue.Count > 0 && _queue.Keys.First() <= _now)
                {
                    var key = _queue.Keys.First();
                    var batch = _queue[key];
                    _queue.Remove(key);
                    foreach (var t in batch)
                    {
                        t.Deadline = null;
                        if (t.IsWaiting)
                        {
                            t.IsWaiting = false;
                            var waited = _now - t.WaitStart;
                            if (waited > TimeSpan.Zero)
                            {
                                _cumulativeWaitTicks += waited.Ticks;
                            }

                            _activeBlockedCount = Math.Max(0, _activeBlockedCount - 1);
                            if (_activeBlockedCount == 0)
                            {
                                _unionBlockedStart = null;
                            }
                        }

                        if (!t.IsDisposed)
                        {
                            toFire.Add(t);
                        }
                    }
                }
            }

            foreach (var timer in toFire)
            {
                timer.Invoke();
            }
        }
    }

    private sealed class ScheduledTimer(CalibratedVirtualClock owner, TimerCallback callback, object? state) : ITimer
    {
        private int _disposed;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public bool IsWaiting { get; set; }
        public DateTimeOffset WaitStart { get; set; }
        public DateTimeOffset? Deadline { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (IsDisposed || dueTime == Timeout.InfiniteTimeSpan) return false;
            owner.Schedule(this, dueTime);
            return true;
        }

        public void Invoke()
        {
            if (!IsDisposed)
            {
                callback(state);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                lock (owner._lock)
                {
                    owner.UnscheduleLocked(this);
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

internal enum ValidationCategory
{
    Marker,
    Directory,
    BodyPut,
    BodyReadBack,
    BodyGet,
    ManifestPut,
    ManifestReadBack,
    PeerManifestGet,
    SnapshotPut,
    SnapshotReadBack,
    SnapshotGet,
    Attachment,
    Maintenance,
}

internal sealed record ValidationStorageSnapshot(
    int LogicalGroups,
    int ActiveReferencedPacks,
    int HistoricalRetainedPacks,
    int OrphanPacks,
    int SnapshotPacks,
    int ManifestFiles,
    int AttachmentFiles,
    long ActiveEntryCipherBytes,
    long ActiveReferencedPackBytes,
    long HistoricalRetainedBytes,
    long OrphanPackBytes,
    long InPackDeadBytes,
    long SnapshotBytes,
    long ManifestBytes,
    long AttachmentBytes,
    int TotalServerFiles,
    long TotalServerBytes);

internal sealed record ValidationMetrics
{
    public int Seed { get; init; } = BenchmarkDataset.DefaultSeed;
    public required string Scenario { get; init; }
    public required string Strategy { get; init; }
    public required string Coverage { get; init; }
    public required string DeviceId { get; init; }
    public required string Sample { get; init; }
    public required string CacheState { get; init; }
    public required bool Succeeded { get; init; }
    public string? Error { get; init; }
    public int Repetitions { get; init; } = 1;
    public required int TotalRequests { get; init; }
    public int GetCount { get; init; }
    public int PutCount { get; init; }
    public int PropFindCount { get; init; }
    public int MkcolCount { get; init; }
    public int HeadCount { get; init; }
    public int DeleteCount { get; init; }
    public int FailedRequests { get; init; }
    public int RetryRequests { get; init; }
    public long TotalUploadBytes { get; init; }
    public long TotalDownloadBytes { get; init; }
    public long ChangedBodyCipherBytes { get; init; }
    public long BodyUploadCipherBytes { get; init; }
    public double? BodyWriteAmplification =>
        ChangedBodyCipherBytes > 0 ? (double)BodyUploadCipherBytes / ChangedBodyCipherBytes : null;
    public long ManifestPutBytes { get; init; }
    public long ManifestReadBackBytes { get; init; }
    public long PeerManifestGetBytes { get; init; }
    public long BodyReadBackBytes { get; init; }
    public long SnapshotBytesTransferred { get; init; }
    public long AttachmentBytesTransferred { get; init; }
    public int PeakConcurrency { get; init; }
    public int AccountRolling30MinPeak { get; init; }
    public double VirtualElapsedMs { get; init; }
    public double UnionBudgetBlockedMs { get; init; }
    public double CumulativeTaskWaitMs { get; init; }
    public double WallClockMs { get; init; }
    public double PeakWorkingSetMb { get; init; }
    public bool Under500NoWait => TotalRequests < 500 && UnionBudgetBlockedMs <= 0.01;
    public int GapTo150Target => TotalRequests - 150;
    public ValidationStorageSnapshot? Storage { get; init; }
    public string? Notes { get; init; }
}

internal sealed class ValidationDavServer
{
    public const int DefaultListingCap = 750;

    public FakeWebDavServer Inner { get; } = new()
    {
        OmitAllETags = true,
        IgnoreIfMatch = true,
        IgnoreIfNoneMatch = true,
    };

    public int ListingCap { get; set; } = DefaultListingCap;
    public AccountQuotaTracker AccountQuota { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, long> _objectSizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<FaultSpec>> _faults = new(StringComparer.Ordinal);

    public ValidationDavServer CloneSnapshot()
    {
        var clone = new ValidationDavServer { ListingCap = ListingCap };
        lock (_lock)
        {
            foreach (var (path, size) in _objectSizes)
            {
                var raw = Inner.ReadRaw(path);
                if (raw is not null)
                {
                    clone.Inner.SeedFile(path, raw.ToArray());
                    clone._objectSizes[path] = size;
                }
            }
        }

        // Seed parent collections present in Inner by inspecting file paths.
        foreach (var path in clone._objectSizes.Keys.ToList())
        {
            var idx = path.LastIndexOf('/');
            while (idx > 0)
            {
                var parent = path[..idx];
                if (!clone.Inner.Exists(parent))
                {
                    clone.Inner.SeedCollection(parent);
                }

                idx = parent.LastIndexOf('/');
            }
        }

        return clone;
    }

    public void EnqueueFault(string key, FaultSpec fault)
    {
        lock (_lock)
        {
            if (!_faults.TryGetValue(key, out var q))
            {
                q = new Queue<FaultSpec>();
                _faults[key] = q;
            }

            q.Enqueue(fault);
        }
    }

    public FaultSpec? TryDequeueFault(string method, string path)
    {
        lock (_lock)
        {
            var exactKey = $"{method} {path}";
            if (_faults.TryGetValue(exactKey, out var eq) && eq.Count > 0)
            {
                return eq.Dequeue();
            }

            if (_faults.TryGetValue(method, out var mq) && mq.Count > 0)
            {
                return mq.Dequeue();
            }

            return null;
        }
    }

    public void RecordStored(string path, long bytes)
    {
        lock (_lock)
        {
            _objectSizes[path.Trim('/')] = bytes;
        }
    }

    public void RemoveStored(string path)
    {
        var key = path.Trim('/');
        lock (_lock)
        {
            _objectSizes.Remove(key);
            foreach (var k in _objectSizes.Keys.Where(k => k.StartsWith(key + "/", StringComparison.Ordinal)).ToList())
            {
                _objectSizes.Remove(k);
            }
        }
    }

    public IReadOnlyDictionary<string, long> SnapshotObjectSizes()
    {
        lock (_lock)
        {
            return new Dictionary<string, long>(_objectSizes, StringComparer.Ordinal);
        }
    }
}

internal sealed class ValidationDavClient : IWebDavClient
{
    private readonly ValidationDavServer _server;
    private readonly CalibratedVirtualClock _clock;
    private readonly WebDavRequestGate _gate;
    private readonly object _statsLock = new();

    private int _get, _put, _propFind, _mkcol, _head, _delete;
    private int _failed, _retries, _active, _peak;
    private long _upBytes, _downBytes;
    private long _manifestPutBytes, _manifestReadBackBytes, _peerManifestGetBytes;
    private long _bodyReadBackBytes, _snapshotBytes, _attachmentBytes;
    private (TimeSpan Elapsed, TimeSpan UnionBlocked, TimeSpan CumulativeWait) _startClock;
    private readonly Stopwatch _wall = new();

    private static readonly AsyncLocal<ValidationCategory?> CategoryOverride = new();

    public string DeviceId { get; }
    public WebDavRequestGate Gate => _gate;
    public CalibratedVirtualClock Clock => _clock;
    public bool EnforceListingCap { get; set; } = true;

    public ValidationDavClient(
        ValidationDavServer server,
        string deviceId,
        CalibratedVirtualClock clock,
        int budget = WebDavRequestGate.FreeTierBudget,
        int maxConcurrency = WebDavRequestGate.DefaultMaxConcurrency)
    {
        _server = server;
        DeviceId = deviceId;
        _clock = clock;
        _gate = new WebDavRequestGate(
            budget: budget,
            window: WebDavRequestGate.DefaultWindow,
            maxConcurrency: maxConcurrency,
            timeProvider: _clock);
        BeginMeasurement();
    }

    public static IDisposable PushCategory(ValidationCategory category)
    {
        var prev = CategoryOverride.Value;
        CategoryOverride.Value = category;
        return new CategoryScope(prev);
    }

    private sealed class CategoryScope(ValidationCategory? prev) : IDisposable
    {
        public void Dispose() => CategoryOverride.Value = prev;
    }

    public void BeginMeasurement()
    {
        lock (_statsLock)
        {
            _get = _put = _propFind = _mkcol = _head = _delete = 0;
            _failed = _retries = _active = _peak = 0;
            _upBytes = _downBytes = 0;
            _manifestPutBytes = _manifestReadBackBytes = _peerManifestGetBytes = 0;
            _bodyReadBackBytes = _snapshotBytes = _attachmentBytes = 0;
        }

        _startClock = _clock.SnapshotCounters();
        _wall.Restart();
    }

    public void RecordRetry()
    {
        lock (_statsLock)
        {
            _retries++;
        }
    }

    public ValidationMetrics CaptureMetrics(
        string scenario,
        string strategy,
        string coverage,
        string sample,
        string cacheState,
        bool succeeded,
        string? error = null,
        int repetitions = 1,
        long changedBodyCipherBytes = 0,
        long bodyUploadCipherBytes = 0,
        ValidationStorageSnapshot? storage = null,
        string? notes = null)
    {
        var endClock = _clock.SnapshotCounters();
        lock (_statsLock)
        {
            var total = _get + _put + _propFind + _mkcol + _head + _delete;
            return new ValidationMetrics
            {
                Scenario = scenario,
                Strategy = strategy,
                Coverage = coverage,
                DeviceId = DeviceId,
                Sample = sample,
                CacheState = cacheState,
                Succeeded = succeeded,
                Error = error,
                Repetitions = repetitions,
                TotalRequests = total,
                GetCount = _get,
                PutCount = _put,
                PropFindCount = _propFind,
                MkcolCount = _mkcol,
                HeadCount = _head,
                DeleteCount = _delete,
                FailedRequests = _failed,
                RetryRequests = _retries,
                TotalUploadBytes = _upBytes,
                TotalDownloadBytes = _downBytes,
                ChangedBodyCipherBytes = changedBodyCipherBytes,
                BodyUploadCipherBytes = bodyUploadCipherBytes,
                ManifestPutBytes = _manifestPutBytes,
                ManifestReadBackBytes = _manifestReadBackBytes,
                PeerManifestGetBytes = _peerManifestGetBytes,
                BodyReadBackBytes = _bodyReadBackBytes,
                SnapshotBytesTransferred = _snapshotBytes,
                AttachmentBytesTransferred = _attachmentBytes,
                PeakConcurrency = _peak,
                AccountRolling30MinPeak = _server.AccountQuota.Peak,
                VirtualElapsedMs = (endClock.Elapsed - _startClock.Elapsed).TotalMilliseconds,
                UnionBudgetBlockedMs = (endClock.UnionBlocked - _startClock.UnionBlocked).TotalMilliseconds,
                CumulativeTaskWaitMs = (endClock.CumulativeWait - _startClock.CumulativeWait).TotalMilliseconds,
                WallClockMs = _wall.Elapsed.TotalMilliseconds,
                PeakWorkingSetMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0),
                Storage = storage,
                Notes = notes,
            };
        }
    }

    private ValidationCategory Classify(string method, string path)
    {
        if (CategoryOverride.Value is { } explicitCat)
        {
            return explicitCat;
        }

        var p = path.ToLowerInvariant();
        if (p.EndsWith("library.json", StringComparison.Ordinal)) return ValidationCategory.Marker;
        if (method is "PROPFIND" or "MKCOL") return ValidationCategory.Directory;
        if (method == "DELETE") return ValidationCategory.Maintenance;
        if (p.Contains("/attachments/", StringComparison.Ordinal)) return ValidationCategory.Attachment;
        if (p.Contains("/bootstrap/", StringComparison.Ordinal))
        {
            return method == "PUT" ? ValidationCategory.SnapshotPut : ValidationCategory.SnapshotGet;
        }

        if (p.Contains("/manifests/", StringComparison.Ordinal) || p.EndsWith("manifest.json", StringComparison.Ordinal))
        {
            return method == "PUT" ? ValidationCategory.ManifestPut : ValidationCategory.PeerManifestGet;
        }

        return method == "PUT" ? ValidationCategory.BodyPut : ValidationCategory.BodyGet;
    }

    private void AddCategoryBytesLocked(ValidationCategory cat, long up, long down)
    {
        switch (cat)
        {
            case ValidationCategory.ManifestPut: _manifestPutBytes += up; break;
            case ValidationCategory.ManifestReadBack: _manifestReadBackBytes += down; break;
            case ValidationCategory.PeerManifestGet: _peerManifestGetBytes += down; break;
            case ValidationCategory.BodyReadBack: _bodyReadBackBytes += down; break;
            case ValidationCategory.SnapshotPut:
            case ValidationCategory.SnapshotReadBack:
            case ValidationCategory.SnapshotGet:
                _snapshotBytes += up + down;
                break;
            case ValidationCategory.Attachment:
                _attachmentBytes += up + down;
                break;
        }
    }

    private async Task<T> ExecuteAsync<T>(
        string method,
        string path,
        long uploadBytes,
        CancellationToken ct,
        Func<Task<(T Result, long DownloadBytes)>> action)
    {
        var category = Classify(method, path);
        using var lease = await _gate.AcquireAsync(ct).ConfigureAwait(false);
        _server.AccountQuota.Record(_clock.GetUtcNow());

        lock (_statsLock)
        {
            switch (method)
            {
                case "GET": _get++; break;
                case "PUT": _put++; break;
                case "PROPFIND": _propFind++; break;
                case "MKCOL": _mkcol++; break;
                case "HEAD": _head++; break;
                case "DELETE": _delete++; break;
            }

            _active++;
            if (_active > _peak) _peak = _active;
        }

        var faultRecorded = false;
        try
        {
            var fault = _server.TryDequeueFault(method, path);
            if (fault is not null)
            {
                if (fault.Kind == FaultKind.HttpStatus)
                {
                    faultRecorded = true;
                    lock (_statsLock)
                    {
                        _failed++;
                        AddCategoryBytesLocked(category, uploadBytes, 0);
                    }

                    throw new WebDavSyncException(WebDavSyncException.ClassifyStatus(fault.StatusCode), method, fault.StatusCode);
                }

                if (fault.Kind == FaultKind.NetworkDisconnectBeforeWrite)
                {
                    faultRecorded = true;
                    lock (_statsLock)
                    {
                        _failed++;
                    }

                    throw new WebDavSyncException(WebDavErrorKind.NetworkError, method, null);
                }

                if (fault.Kind == FaultKind.WriteSucceededResponseLost)
                {
                    await action().ConfigureAwait(false);
                    faultRecorded = true;
                    lock (_statsLock)
                    {
                        _failed++;
                        _upBytes += uploadBytes;
                        AddCategoryBytesLocked(category, uploadBytes, 0);
                    }

                    throw new WebDavSyncException(WebDavErrorKind.NetworkError, method, null);
                }
            }

            var (result, downloadBytes) = await action().ConfigureAwait(false);
            lock (_statsLock)
            {
                _upBytes += uploadBytes;
                _downBytes += downloadBytes;
                AddCategoryBytesLocked(category, uploadBytes, downloadBytes);
            }

            return result;
        }
        catch (WebDavSyncException)
        {
            if (!faultRecorded)
            {
                lock (_statsLock)
                {
                    _failed++;
                }
            }

            throw;
        }
        finally
        {
            lock (_statsLock)
            {
                _active--;
            }
        }
    }

    public Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("GET", path, 0, cancellationToken, async () =>
        {
            var res = await _server.Inner.GetAsync(path, cancellationToken).ConfigureAwait(false);
            return (res, (long)res.Content.Length);
        });

    public Task<WebDavPutResult> PutAsync(
        string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
        string? contentType = null, CancellationToken cancellationToken = default) =>
        ExecuteAsync("PUT", path, content.Length, cancellationToken, async () =>
        {
            var res = await _server.Inner.PutAsync(path, content, condition, contentType, cancellationToken).ConfigureAwait(false);
            _server.RecordStored(path, content.Length);
            return (res, 0L);
        });

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("DELETE", path, 0, cancellationToken, async () =>
        {
            await _server.Inner.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
            _server.RemoveStored(path);
            return (true, 0L);
        });

    public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("MKCOL", path, 0, cancellationToken, async () =>
        {
            await _server.Inner.CreateCollectionAsync(path, cancellationToken).ConfigureAwait(false);
            return (true, 0L);
        });

    public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("PROPFIND", path, 0, cancellationToken, async () =>
        {
            var list = await _server.Inner.ListAsync(path, cancellationToken).ConfigureAwait(false);
            if (EnforceListingCap && list.Count > _server.ListingCap)
            {
                list = list.OrderBy(e => e.Name, StringComparer.Ordinal).Take(_server.ListingCap).ToList();
            }

            return (list, list.Sum(e => 120L + e.Name.Length));
        });

    public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("HEAD", path, 0, cancellationToken, async () =>
        {
            var res = await _server.Inner.HeadAsync(path, cancellationToken).ConfigureAwait(false);
            return (res, 0L);
        });
}

internal static class ValidationReporter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string ArtifactsDirectory =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "s3b-diary-layout-validation"));

    public static void WriteResults(string fileBaseName, IReadOnlyList<ValidationMetrics> rows)
    {
        Directory.CreateDirectory(ArtifactsDirectory);
        File.WriteAllText(Path.Combine(ArtifactsDirectory, fileBaseName + ".json"),
            JsonSerializer.Serialize(rows, JsonOptions));

        var lines = new List<string>
        {
            "seed,scenario,strategy,coverage,device,sample,cache,succeeded,reps,total_req,get,put,propfind,mkcol,head,delete,failed,retries,upload_bytes,download_bytes,changed_body_bytes,body_upload_bytes,body_write_amp,manifest_put_bytes,manifest_readback_bytes,peer_manifest_get_bytes,body_readback_bytes,snapshot_bytes,attachment_bytes,peak_conc,acct_30m_peak,virtual_ms,union_blocked_ms,cum_task_wait_ms,wall_ms,peak_ws_mb,under_500_no_wait,gap_to_150,logical_groups,active_ref_packs,hist_retained_packs,orphan_packs,snap_packs,manifest_files,att_files,active_entry_bytes,active_ref_pack_bytes,hist_retained_bytes,orphan_bytes,in_pack_dead_bytes,snap_bytes,manifest_bytes,att_bytes,total_files,total_bytes,error,notes",
        };
        foreach (var r in rows)
        {
            var s = r.Storage;
            lines.Add(string.Join(",",
                r.Seed, Csv(r.Scenario), Csv(r.Strategy), Csv(r.Coverage), Csv(r.DeviceId),
                Csv(r.Sample), Csv(r.CacheState), r.Succeeded, r.Repetitions, r.TotalRequests,
                r.GetCount, r.PutCount, r.PropFindCount, r.MkcolCount, r.HeadCount, r.DeleteCount,
                r.FailedRequests, r.RetryRequests, r.TotalUploadBytes, r.TotalDownloadBytes,
                r.ChangedBodyCipherBytes, r.BodyUploadCipherBytes,
                r.BodyWriteAmplification?.ToString("F2") ?? "",
                r.ManifestPutBytes, r.ManifestReadBackBytes, r.PeerManifestGetBytes,
                r.BodyReadBackBytes, r.SnapshotBytesTransferred, r.AttachmentBytesTransferred,
                r.PeakConcurrency, r.AccountRolling30MinPeak,
                r.VirtualElapsedMs.ToString("F1"), r.UnionBudgetBlockedMs.ToString("F1"),
                r.CumulativeTaskWaitMs.ToString("F1"), r.WallClockMs.ToString("F1"),
                r.PeakWorkingSetMb.ToString("F1"), r.Under500NoWait, r.GapTo150Target,
                s?.LogicalGroups.ToString() ?? "", s?.ActiveReferencedPacks.ToString() ?? "",
                s?.HistoricalRetainedPacks.ToString() ?? "", s?.OrphanPacks.ToString() ?? "",
                s?.SnapshotPacks.ToString() ?? "", s?.ManifestFiles.ToString() ?? "",
                s?.AttachmentFiles.ToString() ?? "", s?.ActiveEntryCipherBytes.ToString() ?? "",
                s?.ActiveReferencedPackBytes.ToString() ?? "", s?.HistoricalRetainedBytes.ToString() ?? "",
                s?.OrphanPackBytes.ToString() ?? "", s?.InPackDeadBytes.ToString() ?? "",
                s?.SnapshotBytes.ToString() ?? "", s?.ManifestBytes.ToString() ?? "",
                s?.AttachmentBytes.ToString() ?? "", s?.TotalServerFiles.ToString() ?? "",
                s?.TotalServerBytes.ToString() ?? "", Csv(r.Error), Csv(r.Notes)));
        }

        File.WriteAllLines(Path.Combine(ArtifactsDirectory, fileBaseName + ".csv"), lines);
    }

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}
