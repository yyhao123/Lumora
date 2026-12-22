using Shiguang.Core.Sync;

namespace Shiguang.Tests;

/// <summary>
/// In-memory WebDAV server for sync tests (plan §五 B1: 单测对假
/// 传输）. Faithful where it matters: ETags rotate on every PUT,
/// conditional writes are enforced — unless a test flips
/// <see cref="IgnoreIfMatch"/> / <see cref="IgnoreIfNoneMatch"/>
/// to simulate the server behaviour the probe exists to catch
/// （坚果云忽略 If-Match 的未测传闻）. Every request is counted and
/// logged so budget assertions can see probe/read-back traffic.
/// </summary>
internal sealed class FakeWebDavServer : IWebDavClient
{
    private sealed record Entry(byte[] Content, string ETag, bool IsCollection);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private int _etagCounter;
    private int _inFlightGets;
    private int _maxInFlightGets;

    public bool IgnoreIfMatch { get; set; }
    public bool IgnoreIfNoneMatch { get; set; }
    public bool PropFindBroken { get; set; }
    public bool WeakETags { get; set; }

    /// <summary>
    /// 坚果云 behaviour (device-proven 2026-12-15): GET answers
    /// without an ETag header; PROPFIND getetag still carries
    /// it. Conditional writes enforce against the internal
    /// token as usual.
    /// </summary>
    public bool OmitGetETag { get; set; }

    /// <summary>No ETag on any channel (GET/PUT/HEAD/PROPFIND).</summary>
    public bool OmitAllETags { get; set; }

    /// <summary>
    /// 坚果云 /dav/ root behaviour: creating a top-level
    /// collection at the endpoint root is refused (403);
    /// collections that already exist (user created the sync
    /// folder in the drive, endpoint points into it) and
    /// anything below them work normally.
    /// </summary>
    public bool ReadOnlyRoot { get; set; }

    /// <summary>
    /// PROPFIND listings report every child as a non-collection
    /// (collection hrefs without trailing slash and no readable
    /// resourcetype — the shape that hid accounting device
    /// directories on 坚果云， 2026-12-19). Internal structure is
    /// unaffected; only the listing flag lies.
    /// </summary>
    public bool HideCollectionFlag { get; set; }

    /// <summary>Pre-creates a collection, as if the user made it in the drive UI.</summary>
    public void SeedCollection(string path)
    {
        var key = Normalize(path);
        _entries[key] = new Entry([], NextETag(), IsCollection: true);
    }

    /// <summary>Hook run after a successful PUT (read-back corruption tests).</summary>
    public Action<string>? AfterPut { get; set; }

    /// <summary>
    /// Hook awaited inside GET (concurrent-pull tests delay or
    /// fail selected paths); in-flight GETs are counted so a
    /// test can assert downloads actually overlap.
    /// </summary>
    public Func<string, CancellationToken, Task>? BeforeGetAsync { get; set; }

    public int MaxInFlightGets => Volatile.Read(ref _maxInFlightGets);

    /// <summary>Forced failure per HTTP method, e.g. ("GET", 401).</summary>
    public Dictionary<string, int> ForcedStatusByMethod { get; } = new();

    public int RequestCount { get; private set; }
    public List<string> RequestLog { get; } = [];

    /// <summary>Paths omitted from PROPFIND listings (stale enumeration simulation).</summary>
    public HashSet<string> HiddenFromListing { get; } = new(StringComparer.Ordinal);

    /// <summary>Seeds a raw file (malformed shard / hand-copied content tests).</summary>
    public void SeedFile(string path, byte[] content)
    {
        _entries[Normalize(path)] = new Entry(content, NextETag(), IsCollection: false);
    }

    public bool Exists(string path) => _entries.ContainsKey(Normalize(path));

    public byte[]? ReadRaw(string path) =>
        _entries.TryGetValue(Normalize(path), out var entry) ? entry.Content : null;

    public void Corrupt(string path, byte[] content)
    {
        var key = Normalize(path);
        if (_entries.TryGetValue(key, out var entry))
        {
            _entries[key] = entry with { Content = content };
        }
    }

    public async Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        Log("GET", path);
        ThrowIfForced("GET");
        var inFlight = Interlocked.Increment(ref _inFlightGets);
        int observed;
        while (inFlight > (observed = Volatile.Read(ref _maxInFlightGets)))
        {
            Interlocked.CompareExchange(ref _maxInFlightGets, inFlight, observed);
        }

        try
        {
            if (BeforeGetAsync is { } hook)
            {
                await hook(path, cancellationToken);
            }

            lock (_lock)
            {
                if (!_entries.TryGetValue(Normalize(path), out var entry) || entry.IsCollection)
                {
                    throw Error(404, "GET");
                }

                return new WebDavGetResult(
                    entry.Content.ToArray(),
                    OmitGetETag || OmitAllETags ? null : entry.ETag);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightGets);
        }
    }

    public Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        Log("PUT", path);
        ThrowIfForced("PUT");
        var key = Normalize(path);
        string etag;
        lock (_lock)
        {
            var exists = _entries.TryGetValue(key, out var existing) && !existing.IsCollection;
            switch (condition)
            {
                case WebDavWriteCondition.IfMatch match
                    when !IgnoreIfMatch
                         && (!exists || !string.Equals(existing!.ETag, match.ETag, StringComparison.Ordinal)):
                    throw Error(412, "PUT");
                case WebDavWriteCondition.IfNoneMatchStar
                    when !IgnoreIfNoneMatch && exists:
                    throw Error(412, "PUT");
            }

            etag = NextETag();
            _entries[key] = new Entry(content.ToArray(), etag, IsCollection: false);
        }
        AfterPut?.Invoke(key);
        return Task.FromResult(new WebDavPutResult(OmitAllETags ? null : etag));
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        Log("DELETE", path);
        ThrowIfForced("DELETE");
        var key = Normalize(path);
        if (!_entries.ContainsKey(key))
        {
            throw Error(404, "DELETE");
        }

        foreach (var victim in _entries.Keys
                     .Where(k => k == key || k.StartsWith(key + "/", StringComparison.Ordinal))
                     .ToList())
        {
            _entries.TryRemove(victim, out _);
        }

        return Task.CompletedTask;
    }

    public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default)
    {
        Log("MKCOL", path);
        ThrowIfForced("MKCOL");
        var key = Normalize(path);
        if (ReadOnlyRoot && !key.Contains('/') && !_entries.ContainsKey(key))
        {
            throw Error(403, "MKCOL");
        }

        if (!_entries.ContainsKey(key))
        {
            _entries[key] = new Entry([], NextETag(), IsCollection: true);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default)
    {
        Log("PROPFIND", path);
        ThrowIfForced("PROPFIND");
        if (PropFindBroken)
        {
            throw new WebDavSyncException(WebDavErrorKind.ProtocolError, "PROPFIND", 405);
        }

        var key = Normalize(path);
        if (!_entries.TryGetValue(key, out var self) || !self.IsCollection)
        {
            throw Error(404, "PROPFIND");
        }

        var prefix = key + "/";
        var children = _entries
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)
                           && !pair.Key[prefix.Length..].Contains('/')
                           && !HiddenFromListing.Contains(pair.Key))
            .Select(pair => new WebDavResourceEntry(
                pair.Key[prefix.Length..],
                pair.Value.IsCollection && !HideCollectionFlag,
                OmitAllETags ? null : pair.Value.ETag,
                pair.Value.IsCollection ? null : pair.Value.Content.Length))
            .ToList();
        return Task.FromResult<IReadOnlyList<WebDavResourceEntry>>(children);
    }

    public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default)
    {
        Log("HEAD", path);
        ThrowIfForced("HEAD");
        if (!_entries.TryGetValue(Normalize(path), out var entry))
        {
            throw Error(404, "HEAD");
        }

        return Task.FromResult(new WebDavHeadResult(
            OmitAllETags ? null : entry.ETag, entry.Content.Length));
    }

    private string NextETag()
    {
        var value = $"\"etag-{Interlocked.Increment(ref _etagCounter)}\"";
        return WeakETags ? "W/" + value : value;
    }

    private void Log(string method, string path)
    {
        lock (_lock)
        {
            RequestCount++;
            RequestLog.Add($"{method} {path}");
        }
    }

    private void ThrowIfForced(string method)
    {
        if (ForcedStatusByMethod.TryGetValue(method, out var status))
        {
            throw Error(status, method);
        }
    }

    private static WebDavSyncException Error(int status, string operation) =>
        new(WebDavSyncException.ClassifyStatus(status), operation, status);

    private static string Normalize(string path) => path.Trim('/');
}
