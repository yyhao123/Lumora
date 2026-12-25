using System.Collections.Concurrent;
using System.Text.Json;
using Shiguang.Core.Sync;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// Disk-backed simulated WebDAV client for S4-D-50k scale tests.
/// Stores all uploaded objects on disk inside an isolated temp directory so
/// server storage never inflates client managed/working-set memory measurements.
/// Optionally enforces a <see cref="WebDavRequestGate"/> (500 req / 30 min rolling window).
/// </summary>
internal sealed class DiskBackedV4WebDavClient : IWebDavClient, IDisposable
{
    private readonly string _rootDir;
    private readonly bool _ownsRoot;
    private readonly IWebDavRequestGate? _gate;
    private readonly ConcurrentDictionary<string, int> _filesMeta = new(StringComparer.Ordinal);

    public long GetCount;
    public long PutCount;
    public long ListCount;
    public long MkcolCount;
    public long HeadCount;
    public long BytesUploaded;
    public long BytesDownloaded;
    public long VirtualWaitCount;
    public ConcurrentDictionary<string, long> GetCountsByCategory { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, long> PutCountsByCategory { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, long> BytesUpByCategory { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, long> BytesDownByCategory { get; } = new(StringComparer.Ordinal);

    public Func<string, WebDavSyncException?>? OnBeforeGet { get; set; }
    public Func<string, byte[], WebDavSyncException?>? OnBeforePut { get; set; }
    public Action<string>? OnVirtualBudgetWait { get; set; }
    public bool StoreBeforeThrowingOnPut { get; set; }

    public string RootDirectory => _rootDir;
    public string ServerBindingFingerprint => "disk-v4-binding-fp";

    public DiskBackedV4WebDavClient(string? rootDir = null, IWebDavRequestGate? gate = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
        {
            _rootDir = Path.Combine(Path.GetTempPath(), "Shiguang.S4D.Dav", Guid.NewGuid().ToString("N"));
            _ownsRoot = true;
        }
        else
        {
            _rootDir = rootDir;
            _ownsRoot = false;
        }

        Directory.CreateDirectory(_rootDir);
        _gate = gate;
    }

    public static string Categorize(string path)
    {
        if (path.EndsWith("/library.json", StringComparison.Ordinal)) return "marker";
        if (path.Contains("/manifests/roots/", StringComparison.Ordinal)) return "root";
        if (path.Contains("/manifests/base/", StringComparison.Ordinal)) return "base";
        if (path.Contains("/manifests/deltas/", StringComparison.Ordinal)) return "delta";
        if (path.Contains("/body/packs/", StringComparison.Ordinal)) return "body_pack";
        if (path.Contains("/body/entries/", StringComparison.Ordinal)) return "body_entry";
        if (path.Contains("/bootstrap/heads/", StringComparison.Ordinal)) return "snap_head";
        if (path.Contains("/bootstrap/indexes/", StringComparison.Ordinal)) return "snap_index";
        if (path.Contains("/bootstrap/packs/", StringComparison.Ordinal)) return "snap_pack";
        if (path.Contains("/attachments/", StringComparison.Ordinal)) return "attachment";
        return "other";
    }

    public void ResetCounters()
    {
        Interlocked.Exchange(ref GetCount, 0);
        Interlocked.Exchange(ref PutCount, 0);
        Interlocked.Exchange(ref ListCount, 0);
        Interlocked.Exchange(ref MkcolCount, 0);
        Interlocked.Exchange(ref HeadCount, 0);
        Interlocked.Exchange(ref BytesUploaded, 0);
        Interlocked.Exchange(ref BytesDownloaded, 0);
        Interlocked.Exchange(ref VirtualWaitCount, 0);
        GetCountsByCategory.Clear();
        PutCountsByCategory.Clear();
        BytesUpByCategory.Clear();
        BytesDownByCategory.Clear();
    }

    public long TotalRequests =>
        Interlocked.Read(ref GetCount)
        + Interlocked.Read(ref PutCount)
        + Interlocked.Read(ref ListCount)
        + Interlocked.Read(ref MkcolCount)
        + Interlocked.Read(ref HeadCount);

    public long ComputeTotalStoredBytes()
    {
        long total = 0;
        if (!Directory.Exists(_rootDir)) return 0;
        foreach (var file in Directory.EnumerateFiles(_rootDir, "*", SearchOption.AllDirectories))
        {
            total += new FileInfo(file).Length;
        }

        return total;
    }

    public Dictionary<string, long> ComputeStoredBytesByCategory()
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!Directory.Exists(_rootDir)) return map;
        foreach (var file in Directory.EnumerateFiles(_rootDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(_rootDir, file).Replace('\\', '/');
            var cat = Categorize(rel);
            map[cat] = map.GetValueOrDefault(cat) + new FileInfo(file).Length;
        }

        return map;
    }

    public bool ContainsFile(string path) => File.Exists(ToDiskPath(path));

    private string ToDiskPath(string remotePath)
    {
        var safe = remotePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return Path.Combine(_rootDir, safe);
    }

    private async Task<IDisposable?> AcquireGateAsync(string path, CancellationToken ct)
    {
        if (_gate is null) return null;
        if (_gate.TryAcquire(out var lease, out _))
        {
            return lease;
        }

        Interlocked.Increment(ref VirtualWaitCount);
        OnVirtualBudgetWait?.Invoke(path);
        return await _gate.AcquireAsync(ct).ConfigureAwait(false);
    }

    public async Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireGateAsync(path, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref GetCount);
        var cat = Categorize(path);
        GetCountsByCategory.AddOrUpdate(cat, 1, static (_, c) => c + 1);

        var injected = OnBeforeGet?.Invoke(path);
        if (injected is not null) throw injected;

        var disk = ToDiskPath(path);
        if (!File.Exists(disk))
        {
            throw new WebDavSyncException(WebDavErrorKind.NotFound, "GET", 404);
        }

        var len = new FileInfo(disk).Length;
        if (len > maxBytes)
        {
            throw new WebDavSizeLimitException();
        }

        var bytes = await File.ReadAllBytesAsync(disk, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref BytesDownloaded, bytes.Length);
        BytesDownByCategory.AddOrUpdate(cat, bytes.Length, (_, v) => v + bytes.Length);
        return new WebDavGetResult(bytes, null);
    }

    public async Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireGateAsync(path, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref GetCount);
        var cat = Categorize(path);
        GetCountsByCategory.AddOrUpdate(cat, 1, static (_, c) => c + 1);

        var injected = OnBeforeGet?.Invoke(path);
        if (injected is not null) throw injected;

        var disk = ToDiskPath(path);
        if (!File.Exists(disk))
        {
            throw new WebDavSyncException(WebDavErrorKind.NotFound, "GET", 404);
        }

        var bytes = await File.ReadAllBytesAsync(disk, cancellationToken).ConfigureAwait(false);
        Interlocked.Add(ref BytesDownloaded, bytes.Length);
        BytesDownByCategory.AddOrUpdate(cat, bytes.Length, (_, v) => v + bytes.Length);
        return new WebDavGetResult(bytes, null);
    }

    public async Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireGateAsync(path, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref PutCount);
        var cat = Categorize(path);
        PutCountsByCategory.AddOrUpdate(cat, 1, static (_, c) => c + 1);

        var bytes = content.ToArray();
        var disk = ToDiskPath(path);
        var injected = OnBeforePut?.Invoke(path, bytes);
        if (injected is not null)
        {
            if (StoreBeforeThrowingOnPut)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
                await File.WriteAllBytesAsync(disk, bytes, cancellationToken).ConfigureAwait(false);
                _filesMeta[path] = bytes.Length;
                Interlocked.Add(ref BytesUploaded, bytes.Length);
                BytesUpByCategory.AddOrUpdate(cat, bytes.Length, (_, v) => v + bytes.Length);
            }

            throw injected;
        }

        if (condition is WebDavWriteCondition.IfNoneMatchStar && File.Exists(disk))
        {
            throw new WebDavSyncException(WebDavErrorKind.PreconditionFailed, "PUT", 412);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
        var tmp = disk + $".tmp-{Guid.NewGuid():N}";
        await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
        File.Move(tmp, disk, overwrite: true);
        _filesMeta[path] = bytes.Length;
        Interlocked.Add(ref BytesUploaded, bytes.Length);
        BytesUpByCategory.AddOrUpdate(cat, bytes.Length, (_, v) => v + bytes.Length);
        return new WebDavPutResult(null);
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("V4 tests forbid physical cloud deletion.");

    public async Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireGateAsync(path, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref MkcolCount);
        Directory.CreateDirectory(ToDiskPath(path));
    }

    public async Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireGateAsync(path, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref ListCount);
        var disk = ToDiskPath(path);
        if (!Directory.Exists(disk))
        {
            throw new WebDavSyncException(WebDavErrorKind.NotFound, "PROPFIND", 404);
        }

        var entries = new List<WebDavResourceEntry>();
        foreach (var dir in Directory.EnumerateDirectories(disk).OrderBy(d => d, StringComparer.Ordinal))
        {
            entries.Add(new WebDavResourceEntry(Path.GetFileName(dir), true, null, null));
        }

        foreach (var file in Directory.EnumerateFiles(disk).OrderBy(f => f, StringComparer.Ordinal))
        {
            var fi = new FileInfo(file);
            entries.Add(new WebDavResourceEntry(fi.Name, false, null, fi.Length));
        }

        return entries;
    }

    public async Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await AcquireGateAsync(path, cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref HeadCount);
        var disk = ToDiskPath(path);
        if (!File.Exists(disk))
        {
            throw new WebDavSyncException(WebDavErrorKind.NotFound, "HEAD", 404);
        }

        return new WebDavHeadResult(null, new FileInfo(disk).Length, DateTimeOffset.UtcNow);
    }

    public void Dispose()
    {
        if (!_ownsRoot) return;
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
        }
    }
}

/// <summary>Helper for recording progress.jsonl and atomic JSON artifacts under artifacts/s4d-50k/.</summary>
internal static class S4DArtifacts
{
    public static string EnsureArtifactsDir()
    {
        var rel = Environment.GetEnvironmentVariable("SHIGUANG_V4_ARTIFACTS_DIR") ?? Path.Combine("artifacts", "s5a");
        var dir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", rel));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void AppendProgress(string scenario, string phase, long done, long total, long elapsedMs, long requests, long bytesUp, long bytesDown, string? note = null)
    {
        var dir = EnsureArtifactsDir();
        var line = JsonSerializer.Serialize(new
        {
            ts = DateTimeOffset.UtcNow.ToString("O"),
            scenario,
            phase,
            done,
            total,
            elapsedMs,
            requests,
            bytesUp,
            bytesDown,
            workingSetMb = Math.Round(Environment.WorkingSet / (1024.0 * 1024.0), 1),
            managedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 1),
            note,
        });
        File.AppendAllText(Path.Combine(dir, "progress.jsonl"), line + Environment.NewLine);
    }

    public static void WriteJsonAtomic<T>(string fileName, T payload)
    {
        var dir = EnsureArtifactsDir();
        var target = Path.Combine(dir, fileName);
        var tmp = target + $".tmp-{Guid.NewGuid():N}";
        File.WriteAllText(tmp, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, target, overwrite: true);
    }
}
