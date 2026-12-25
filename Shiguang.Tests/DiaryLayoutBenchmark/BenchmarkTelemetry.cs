using System.Diagnostics;
using System.Text.Json;
using Shiguang.Core.Sync;

namespace Shiguang.Tests.DiaryLayoutBenchmark;

internal enum RequestCategory
{
    Marker,
    Manifest,
    Directory,
    Body,
    Attachment,
    Snapshot,
    Maintenance,
}

internal sealed record MethodBreakdown(
    int Get,
    int Put,
    int PropFind,
    int Mkcol,
    int Head,
    int Delete)
{
    public int Total => Get + Put + PropFind + Mkcol + Head + Delete;
}

internal sealed record CategoryBreakdown(
    long UploadBytes,
    long DownloadBytes,
    int Requests);

internal sealed record StorageSnapshot(
    int LogicalGroups,
    int ReferencedPacks,
    int UnreferencedPacks,
    long ReferencedBytes,
    long UnreferencedBytes,
    int TotalServerFiles,
    long TotalServerBytes,
    int ManifestFiles,
    long ManifestBytes);

internal sealed record ScenarioMetrics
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
    public required MethodBreakdown Methods { get; init; }
    public int FailedRequests { get; init; }
    public int RetryRequests { get; init; }
    public long TotalUploadBytes { get; init; }
    public long TotalDownloadBytes { get; init; }
    public long ChangedBodyCipherBytes { get; init; }
    public long BodyUploadCipherBytes { get; init; }
    public double? WriteAmplification =>
        ChangedBodyCipherBytes > 0
            ? (double)BodyUploadCipherBytes / ChangedBodyCipherBytes
            : null;
    public int PeakConcurrency { get; init; }
    public int AccountRolling30MinPeak { get; init; }
    public double VirtualBudgetWaitMs { get; init; }
    public double VirtualElapsedMs { get; init; }
    public double WallClockMs { get; init; }
    public double PeakWorkingSetMb { get; init; }
    public bool InProcessServer { get; init; } = true;
    public int Under500Budget => Methods.Total < 500 && VirtualBudgetWaitMs <= 0 ? 1 : 0;
    public int GapTo150Target => Methods.Total - 150;
    public Dictionary<string, CategoryBreakdown> Categories { get; init; } = new();
    public StorageSnapshot? Storage { get; init; }
    public string? Notes { get; init; }
}

/// <summary>
/// Tracks aggregate request counts across all simulated devices sharing
/// one cloud account inside any rolling 30-minute window.
/// </summary>
internal sealed class AccountQuotaTracker
{
    private readonly TimeSpan _window = WebDavRequestGate.DefaultWindow;
    private readonly object _lock = new();
    private readonly List<DateTimeOffset> _timestamps = [];
    private int _peak;

    public void Record(DateTimeOffset now)
    {
        lock (_lock)
        {
            _timestamps.Add(now);
            var cutoff = now - _window;
            var removeCount = 0;
            while (removeCount < _timestamps.Count && _timestamps[removeCount] <= cutoff)
            {
                removeCount++;
            }

            if (removeCount > 0)
            {
                _timestamps.RemoveRange(0, removeCount);
            }

            if (_timestamps.Count > _peak)
            {
                _peak = _timestamps.Count;
            }
        }
    }

    public int Peak
    {
        get
        {
            lock (_lock)
            {
                return _peak;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _timestamps.Clear();
            _peak = 0;
        }
    }
}

/// <summary>
/// Wraps <see cref="FakeWebDavServer"/> with thread-safe telemetry,
/// 750-item listing cap, path omission simulation, fault injection,
/// and per-account rolling 30-minute peak tracking.
/// </summary>
internal sealed class BenchmarkDavServer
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
    private readonly Dictionary<string, (long Bytes, string Category)> _storedObjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<FaultSpec>> _faults = new(StringComparer.Ordinal);

    public void EnqueueFault(string key, FaultSpec fault)
    {
        lock (_lock)
        {
            if (!_faults.TryGetValue(key, out var queue))
            {
                queue = new Queue<FaultSpec>();
                _faults[key] = queue;
            }

            queue.Enqueue(fault);
        }
    }

    public FaultSpec? TryDequeueFault(string method, string path)
    {
        lock (_lock)
        {
            var exactKey = $"{method} {path}";
            if (_faults.TryGetValue(exactKey, out var exactQ) && exactQ.Count > 0)
            {
                return exactQ.Dequeue();
            }

            if (_faults.TryGetValue(method, out var methodQ) && methodQ.Count > 0)
            {
                return methodQ.Dequeue();
            }

            return null;
        }
    }

    public void ClearFaults()
    {
        lock (_lock)
        {
            _faults.Clear();
        }
    }

    public void RecordStoredObject(string path, long bytes, RequestCategory category)
    {
        lock (_lock)
        {
            _storedObjects[path.Trim('/')] = (bytes, category.ToString());
        }
    }

    public void RemoveStoredObject(string path)
    {
        var key = path.Trim('/');
        lock (_lock)
        {
            _storedObjects.Remove(key);
            foreach (var k in _storedObjects.Keys.Where(k => k.StartsWith(key + "/", StringComparison.Ordinal)).ToList())
            {
                _storedObjects.Remove(k);
            }
        }
    }

    public StorageSnapshot SnapshotStorage(
        int logicalGroups,
        IReadOnlySet<string> referencedPackPaths,
        string manifestPrefix,
        string packPrefix)
    {
        var normManifest = manifestPrefix.Trim('/') + "/";
        var normPack = packPrefix.Trim('/') + "/";
        var normRef = referencedPackPaths.Select(p => p.Trim('/')).ToHashSet(StringComparer.Ordinal);

        int refPacks = 0, unrefPacks = 0, totalFiles = 0, manifestFiles = 0;
        long refBytes = 0, unrefBytes = 0, totalBytes = 0, manifestBytes = 0;

        lock (_lock)
        {
            foreach (var (path, (bytes, _)) in _storedObjects)
            {
                totalFiles++;
                totalBytes += bytes;

                if (path.StartsWith(normManifest, StringComparison.Ordinal))
                {
                    manifestFiles++;
                    manifestBytes += bytes;
                }
                else if (path.StartsWith(normPack, StringComparison.Ordinal))
                {
                    if (normRef.Contains(path))
                    {
                        refPacks++;
                        refBytes += bytes;
                    }
                    else
                    {
                        unrefPacks++;
                        unrefBytes += bytes;
                    }
                }
            }
        }

        return new StorageSnapshot(
            LogicalGroups: logicalGroups,
            ReferencedPacks: refPacks,
            UnreferencedPacks: unrefPacks,
            ReferencedBytes: refBytes,
            UnreferencedBytes: unrefBytes,
            TotalServerFiles: totalFiles,
            TotalServerBytes: totalBytes,
            ManifestFiles: manifestFiles,
            ManifestBytes: manifestBytes);
    }

    public static RequestCategory ClassifyPath(string method, string path)
    {
        var p = path.ToLowerInvariant();
        if (p.EndsWith("library.json", StringComparison.Ordinal))
        {
            return RequestCategory.Marker;
        }

        if (p.Contains("/bootstrap/", StringComparison.Ordinal))
        {
            return RequestCategory.Snapshot;
        }

        if (p.Contains("/attachments/", StringComparison.Ordinal))
        {
            return RequestCategory.Attachment;
        }

        if (method is "PROPFIND" or "MKCOL")
        {
            return RequestCategory.Directory;
        }

        if (method == "DELETE")
        {
            return RequestCategory.Maintenance;
        }

        if (p.Contains("/manifests/", StringComparison.Ordinal) || p.EndsWith("manifest.json", StringComparison.Ordinal))
        {
            return RequestCategory.Manifest;
        }

        return RequestCategory.Body;
    }
}

internal enum FaultKind
{
    HttpStatus,
    NetworkDisconnectBeforeWrite,
    WriteSucceededResponseLost,
}

internal sealed record FaultSpec(FaultKind Kind, int StatusCode = 503, string Message = "Injected benchmark fault");

/// <summary>
/// Per-device instrumented <see cref="IWebDavClient"/> enforcing
/// max concurrency 4, rolling 30-min 500-request budget via
/// <see cref="VirtualTimeProvider"/>, byte counting, method counting,
/// category breakdown, and failure/retry tracking.
/// </summary>
internal sealed class BenchmarkDavClient : IWebDavClient
{
    private readonly BenchmarkDavServer _server;
    private readonly VirtualTimeProvider _clock;
    private readonly WebDavRequestGate _gate;
    private readonly object _statsLock = new();

    private int _get, _put, _propFind, _mkcol, _head, _delete;
    private int _failed, _retries;
    private long _uploadBytes, _downloadBytes;
    private int _active, _peak;
    private TimeSpan _startBudgetWait;
    private DateTimeOffset _startVirtual;
    private readonly Stopwatch _wall = new();
    private readonly Dictionary<RequestCategory, (long Up, long Down, int Count)> _byCategory = new();

    public string DeviceId { get; }
    public WebDavRequestGate Gate => _gate;
    public VirtualTimeProvider Clock => _clock;
    public bool EnforceListingCap { get; set; } = true;

    public BenchmarkDavClient(
        BenchmarkDavServer server,
        string deviceId,
        VirtualTimeProvider? clock = null,
        int budget = WebDavRequestGate.FreeTierBudget,
        int maxConcurrency = WebDavRequestGate.DefaultMaxConcurrency)
    {
        _server = server;
        DeviceId = deviceId;
        _clock = clock ?? new VirtualTimeProvider();
        _gate = new WebDavRequestGate(
            budget: budget,
            window: WebDavRequestGate.DefaultWindow,
            maxConcurrency: maxConcurrency,
            timeProvider: _clock);
        BeginMeasurement();
    }

    public void BeginMeasurement()
    {
        lock (_statsLock)
        {
            _get = _put = _propFind = _mkcol = _head = _delete = 0;
            _failed = _retries = 0;
            _uploadBytes = _downloadBytes = 0;
            _active = _peak = 0;
            _byCategory.Clear();
        }

        _startBudgetWait = _clock.TotalBudgetWait;
        _startVirtual = _clock.GetUtcNow();
        _wall.Restart();
    }

    public void RecordRetry()
    {
        lock (_statsLock)
        {
            _retries++;
        }
    }

    public ScenarioMetrics CaptureMetrics(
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
        StorageSnapshot? storage = null,
        string? notes = null)
    {
        lock (_statsLock)
        {
            var methods = new MethodBreakdown(_get, _put, _propFind, _mkcol, _head, _delete);
            var cats = _byCategory.ToDictionary(
                kv => kv.Key.ToString(),
                kv => new CategoryBreakdown(kv.Value.Up, kv.Value.Down, kv.Value.Count),
                StringComparer.Ordinal);
            return new ScenarioMetrics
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
                Methods = methods,
                FailedRequests = _failed,
                RetryRequests = _retries,
                TotalUploadBytes = _uploadBytes,
                TotalDownloadBytes = _downloadBytes,
                ChangedBodyCipherBytes = changedBodyCipherBytes,
                BodyUploadCipherBytes = bodyUploadCipherBytes,
                PeakConcurrency = _peak,
                AccountRolling30MinPeak = _server.AccountQuota.Peak,
                VirtualBudgetWaitMs = (_clock.TotalBudgetWait - _startBudgetWait).TotalMilliseconds,
                VirtualElapsedMs = (_clock.GetUtcNow() - _startVirtual).TotalMilliseconds,
                WallClockMs = _wall.Elapsed.TotalMilliseconds,
                PeakWorkingSetMb = Process.GetCurrentProcess().PeakWorkingSet64 / (1024.0 * 1024.0),
                Categories = cats,
                Storage = storage,
                Notes = notes,
            };
        }
    }

    private async Task<T> ExecuteAsync<T>(
        string method,
        string path,
        long uploadBytes,
        CancellationToken ct,
        Func<Task<(T Result, long DownloadBytes)>> action)
    {
        using var lease = await _gate.AcquireAsync(ct).ConfigureAwait(false);
        _server.AccountQuota.Record(_clock.GetUtcNow());
        var category = BenchmarkDavServer.ClassifyPath(method, path);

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
            if (_active > _peak)
            {
                _peak = _active;
            }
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
                        RecordCategoryLocked(category, uploadBytes, 0);
                    }

                    throw new WebDavSyncException(
                        WebDavSyncException.ClassifyStatus(fault.StatusCode),
                        method,
                        fault.StatusCode);
                }

                if (fault.Kind == FaultKind.NetworkDisconnectBeforeWrite)
                {
                    faultRecorded = true;
                    lock (_statsLock)
                    {
                        _failed++;
                        RecordCategoryLocked(category, 0, 0);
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
                        _uploadBytes += uploadBytes;
                        RecordCategoryLocked(category, uploadBytes, 0);
                    }

                    throw new WebDavSyncException(WebDavErrorKind.NetworkError, method, null);
                }
            }

            var (result, downloadBytes) = await action().ConfigureAwait(false);
            lock (_statsLock)
            {
                _uploadBytes += uploadBytes;
                _downloadBytes += downloadBytes;
                RecordCategoryLocked(category, uploadBytes, downloadBytes);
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
                    RecordCategoryLocked(category, 0, 0);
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

    private void RecordCategoryLocked(RequestCategory category, long up, long down)
    {
        if (_byCategory.TryGetValue(category, out var cur))
        {
            _byCategory[category] = (cur.Up + up, cur.Down + down, cur.Count + 1);
        }
        else
        {
            _byCategory[category] = (up, down, 1);
        }
    }

    public Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("GET", path, 0, cancellationToken, async () =>
        {
            var res = await _server.Inner.GetAsync(path, cancellationToken).ConfigureAwait(false);
            return (res, (long)res.Content.Length);
        });

    public Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync("PUT", path, content.Length, cancellationToken, async () =>
        {
            var res = await _server.Inner.PutAsync(path, content, condition, contentType, cancellationToken).ConfigureAwait(false);
            _server.RecordStoredObject(path, content.Length, BenchmarkDavServer.ClassifyPath("PUT", path));
            return (res, 0L);
        });

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("DELETE", path, 0, cancellationToken, async () =>
        {
            await _server.Inner.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
            _server.RemoveStoredObject(path);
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

            // Approximate XML entry bytes (not counting HTTP headers).
            var approxBytes = list.Sum(e => 120L + e.Name.Length);
            return (list, approxBytes);
        });

    public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default) =>
        ExecuteAsync("HEAD", path, 0, cancellationToken, async () =>
        {
            var res = await _server.Inner.HeadAsync(path, cancellationToken).ConfigureAwait(false);
            return (res, 0L);
        });
}

internal static class BenchmarkReporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    public static string ArtifactsDirectory =>
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "artifacts", "s3-diary-layout-benchmark"));

    public static void WriteResults(string fileBaseName, IReadOnlyList<ScenarioMetrics> rows)
    {
        Directory.CreateDirectory(ArtifactsDirectory);
        var jsonPath = Path.Combine(ArtifactsDirectory, fileBaseName + ".json");
        var csvPath = Path.Combine(ArtifactsDirectory, fileBaseName + ".csv");

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(rows, JsonOptions));

        var lines = new List<string>
        {
            "seed,scenario,strategy,coverage,device,sample,cache,succeeded,reps,total_req,get,put,propfind,mkcol,head,delete,failed,retries,upload_bytes,download_bytes,changed_body_bytes,body_upload_bytes,write_amp,peak_conc,acct_30m_peak,budget_wait_ms,virtual_ms,wall_ms,peak_ws_mb,under_500,gap_to_150,logical_groups,ref_packs,unref_packs,ref_bytes,unref_bytes,total_files,total_bytes,manifest_files,manifest_bytes,error,notes",
        };
        foreach (var r in rows)
        {
            var s = r.Storage;
            lines.Add(string.Join(",",
                r.Seed,
                Csv(r.Scenario),
                Csv(r.Strategy),
                Csv(r.Coverage),
                Csv(r.DeviceId),
                Csv(r.Sample),
                Csv(r.CacheState),
                r.Succeeded,
                r.Repetitions,
                r.Methods.Total,
                r.Methods.Get,
                r.Methods.Put,
                r.Methods.PropFind,
                r.Methods.Mkcol,
                r.Methods.Head,
                r.Methods.Delete,
                r.FailedRequests,
                r.RetryRequests,
                r.TotalUploadBytes,
                r.TotalDownloadBytes,
                r.ChangedBodyCipherBytes,
                r.BodyUploadCipherBytes,
                r.WriteAmplification?.ToString("F2") ?? "",
                r.PeakConcurrency,
                r.AccountRolling30MinPeak,
                r.VirtualBudgetWaitMs.ToString("F1"),
                r.VirtualElapsedMs.ToString("F1"),
                r.WallClockMs.ToString("F1"),
                r.PeakWorkingSetMb.ToString("F1"),
                r.Under500Budget,
                r.GapTo150Target,
                s?.LogicalGroups.ToString() ?? "",
                s?.ReferencedPacks.ToString() ?? "",
                s?.UnreferencedPacks.ToString() ?? "",
                s?.ReferencedBytes.ToString() ?? "",
                s?.UnreferencedBytes.ToString() ?? "",
                s?.TotalServerFiles.ToString() ?? "",
                s?.TotalServerBytes.ToString() ?? "",
                s?.ManifestFiles.ToString() ?? "",
                s?.ManifestBytes.ToString() ?? "",
                Csv(r.Error),
                Csv(r.Notes)));
        }

        File.WriteAllLines(csvPath, lines);
    }

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        return value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}
