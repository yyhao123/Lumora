using System.Diagnostics;
using Shiguang.Core.Accounting;
using Shiguang.Core.Sync;
using Shiguang.Core.VaultSync;
using Xunit.Abstractions;

namespace Shiguang.Tests;

internal sealed class MeasuredDavClient(FakeWebDavServer server, bool simulateLatency = false) : IWebDavClient
{
    private readonly WebDavRequestGate _gate = new();
    private readonly Stopwatch _timer = new();
    private int _start, _active, _peak, _slow;
    private double _wait;
    public Func<string, string, CancellationToken, Task>? Before { get; set; }

    public int Active => Volatile.Read(ref _active);
    public int Peak => _peak;

    public void Start()
    {
        _start = server.RequestCount;
        _peak = 0;
        _wait = 0;
        _timer.Restart();
    }

    public void Report(string stage, ITestOutputHelper output, bool reset = true)
    {
        Assert.Equal(0, _active);
        Assert.InRange(_peak, 1, 4);
        var requests = server.RequestLog.Skip(_start).ToArray();
        var counts = requests.GroupBy(r =>
            (r.Contains(AccountingSyncLayout.Root) ? "A" : r.Contains(VaultSyncLayout.Root) ? "V" : "D")
            + r.Split(' ')[0]).OrderBy(g => g.Key).Select(g => g.Key + "=" + g.Count());
        output.WriteLine($"{stage} {_timer.ElapsedMilliseconds}ms n={requests.Length} peak={_peak} " +
            $"wait={_wait:F1} repeats={requests.Length - requests.Distinct().Count()} {string.Join(" ", counts)}");
        if (reset) Start();
    }

    private async Task<T> Run<T>(string method, string path, CancellationToken token, Func<Task<T>> send)
    {
        var start = Stopwatch.GetTimestamp();
        using var lease = await _gate.AcquireAsync(token);
        lock (server)
        {
            _wait += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _peak = Math.Max(_peak, ++_active);
        }
        try
        {
            if (Before is { } hook) await hook(method, path, token);
            var slow = method == "GET" && path.StartsWith(SyncLayout.EntriesDirectory)
                && Interlocked.Exchange(ref _slow, 1) == 0;
            if (simulateLatency) await Task.Delay(slow ? 160 : 16, token);
            Task<T> response;
            lock (server) response = send();
            return await response;
        }
        finally
        {
            lock (server) _active--;
        }
    }

    public Task<WebDavGetResult> GetAsync(string p, CancellationToken t = default) =>
        Run("GET", p, t, () => server.GetAsync(p, t));
    public Task<WebDavPutResult> PutAsync(string p, ReadOnlyMemory<byte> bytes,
        WebDavWriteCondition condition, string? contentType = null, CancellationToken t = default) =>
        Run("PUT", p, t, () => server.PutAsync(p, bytes, condition, contentType, t));
    public Task DeleteAsync(string p, CancellationToken t = default) =>
        Run("DELETE", p, t, async () => { await server.DeleteAsync(p, t); return true; });
    public Task CreateCollectionAsync(string p, CancellationToken t = default) =>
        Run("MKCOL", p, t, async () => { await server.CreateCollectionAsync(p, t); return true; });
    public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(string p, CancellationToken t = default) =>
        Run("PROPFIND", p, t, () => server.ListAsync(p, t));
    public Task<WebDavHeadResult> HeadAsync(string p, CancellationToken t = default) =>
        Run("HEAD", p, t, () => server.HeadAsync(p, t));
}
