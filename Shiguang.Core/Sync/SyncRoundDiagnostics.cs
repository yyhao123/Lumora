namespace Shiguang.Core.Sync;

/// <summary>
/// High-level purpose of an HTTP request inside a single sync
/// round. Used purely for counts-only diagnostics (never logs
/// paths, titles, content, credentials, or server URLs).
/// </summary>
public enum SyncRequestCategory
{
    Other,
    ManifestRead,
    ManifestWrite,
    ManifestReadBack,
    ObjectUpload,
    ObjectDownload,
    Attachment,
    Gc,
    Snapshot,
    Housekeeping,
    Collection,
    Marker,
}

/// <summary>
/// Counts-only telemetry for ONE sync round, completely
/// isolated from the shared 30-minute rolling window in
/// <see cref="IWebDavRequestGate"/>. Historical window restores,
/// rolling-window expirations, and concurrent sync lines cannot
/// distort these numbers.
/// </summary>
public sealed record SyncRoundMetrics(
    string RoundId,
    string Line,
    string Trigger,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset EndedAtUtc,
    int TotalRequests,
    int Get,
    int Put,
    int Head,
    int PropFind,
    int Mkcol,
    int Delete,
    int ManifestReads,
    int ManifestWrites,
    int ManifestReadBacks,
    int ObjectUploads,
    int ObjectDownloads,
    int AttachmentRequests,
    int GcRequests,
    int SnapshotRequests,
    int HousekeepingRequests,
    int Retries,
    int PendingBefore,
    int PendingAfter,
    int Pushed,
    int Pulled,
    int GcDeleted,
    string? SkipReason = null,
    string? ManifestWriteReason = null)
{
    public long DurationMs => Math.Max(0, (long)(EndedAtUtc - StartedAtUtc).TotalMilliseconds);

    public string ToLogLine(string outcome, int gateUsed, int gateBudget) =>
        $"sync-round: id={RoundId} line={Line} trigger={Trigger} outcome={outcome} "
        + $"durationMs={DurationMs} requests={TotalRequests} "
        + $"gateUsed={gateUsed}/{gateBudget} "
        + $"get={Get} put={Put} head={Head} propfind={PropFind} mkcol={Mkcol} delete={Delete} "
        + $"manifestR={ManifestReads} manifestW={ManifestWrites} manifestRb={ManifestReadBacks} "
        + $"objUp={ObjectUploads} objDown={ObjectDownloads} att={AttachmentRequests} "
        + $"gc={GcRequests} snap={SnapshotRequests} hk={HousekeepingRequests} "
        + $"retries={Retries} pushed={Pushed} pulled={Pulled} gcDeleted={GcDeleted} "
        + $"pendingBefore={PendingBefore} pending={PendingAfter}"
        + (string.IsNullOrEmpty(ManifestWriteReason) ? "" : $" manifestReason={ManifestWriteReason}")
        + (string.IsNullOrEmpty(SkipReason) ? "" : $" skipped={SkipReason}");
}

/// <summary>
/// Thread-safe mutable accumulator owned by a single sync round.
/// Uses <see cref="AsyncLocal{T}"/> for the active category so
/// concurrent upload/download windows still attribute requests
/// to the phase that launched them.
/// </summary>
public sealed class SyncRoundRequestCounter(
    string line, string trigger, DateTimeOffset startedAtUtc)
{
    private static readonly AsyncLocal<SyncRequestCategory> CurrentCategory = new();

    private int _total;
    private int _get;
    private int _put;
    private int _head;
    private int _propFind;
    private int _mkcol;
    private int _delete;
    private int _manifestReads;
    private int _manifestWrites;
    private int _manifestReadBacks;
    private int _objectUploads;
    private int _objectDownloads;
    private int _attachmentRequests;
    private int _gcRequests;
    private int _snapshotRequests;
    private int _housekeepingRequests;
    private int _retries;

    public string RoundId { get; } = Guid.NewGuid().ToString("N")[..8];
    public string Line { get; } = line;
    public string Trigger { get; } = trigger;
    public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
    public int TotalRequests => Volatile.Read(ref _total);
    public string? ManifestWriteReason { get; set; }

    public IDisposable Scope(SyncRequestCategory category)
    {
        var previous = CurrentCategory.Value;
        CurrentCategory.Value = category;
        return new CategoryRestore(previous);
    }

    public void RecordRetry() => Interlocked.Increment(ref _retries);

    public void RecordRequest(string method, SyncRequestCategory? explicitCategory = null)
    {
        Interlocked.Increment(ref _total);
        switch (method)
        {
            case "GET": Interlocked.Increment(ref _get); break;
            case "PUT": Interlocked.Increment(ref _put); break;
            case "HEAD": Interlocked.Increment(ref _head); break;
            case "PROPFIND": Interlocked.Increment(ref _propFind); break;
            case "MKCOL": Interlocked.Increment(ref _mkcol); break;
            case "DELETE": Interlocked.Increment(ref _delete); break;
        }

        var category = explicitCategory ?? CurrentCategory.Value;
        switch (category)
        {
            case SyncRequestCategory.ManifestRead:
                Interlocked.Increment(ref _manifestReads);
                break;
            case SyncRequestCategory.ManifestWrite:
                Interlocked.Increment(ref _manifestWrites);
                break;
            case SyncRequestCategory.ManifestReadBack:
                Interlocked.Increment(ref _manifestReadBacks);
                break;
            case SyncRequestCategory.ObjectUpload:
                Interlocked.Increment(ref _objectUploads);
                break;
            case SyncRequestCategory.ObjectDownload:
                Interlocked.Increment(ref _objectDownloads);
                break;
            case SyncRequestCategory.Attachment:
                Interlocked.Increment(ref _attachmentRequests);
                break;
            case SyncRequestCategory.Gc:
                Interlocked.Increment(ref _gcRequests);
                break;
            case SyncRequestCategory.Snapshot:
                Interlocked.Increment(ref _snapshotRequests);
                break;
            case SyncRequestCategory.Housekeeping:
                Interlocked.Increment(ref _housekeepingRequests);
                break;
        }
    }

    public SyncRoundMetrics Snapshot(
        DateTimeOffset endedAtUtc,
        int pendingBefore,
        int pendingAfter,
        int pushed,
        int pulled,
        int gcDeleted,
        string? skipReason = null) =>
        new(
            RoundId,
            Line,
            Trigger,
            StartedAtUtc,
            endedAtUtc,
            Volatile.Read(ref _total),
            Volatile.Read(ref _get),
            Volatile.Read(ref _put),
            Volatile.Read(ref _head),
            Volatile.Read(ref _propFind),
            Volatile.Read(ref _mkcol),
            Volatile.Read(ref _delete),
            Volatile.Read(ref _manifestReads),
            Volatile.Read(ref _manifestWrites),
            Volatile.Read(ref _manifestReadBacks),
            Volatile.Read(ref _objectUploads),
            Volatile.Read(ref _objectDownloads),
            Volatile.Read(ref _attachmentRequests),
            Volatile.Read(ref _gcRequests),
            Volatile.Read(ref _snapshotRequests),
            Volatile.Read(ref _housekeepingRequests),
            Volatile.Read(ref _retries),
            pendingBefore,
            pendingAfter,
            pushed,
            pulled,
            gcDeleted,
            skipReason,
            ManifestWriteReason);

    private sealed class CategoryRestore(SyncRequestCategory previous) : IDisposable
    {
        public void Dispose() => CurrentCategory.Value = previous;
    }
}

/// <summary>
/// Thin delegating <see cref="IWebDavClient"/> that counts
/// every HTTP request issued through it into the active
/// <see cref="SyncRoundRequestCounter"/> (if any). Lives on
/// top of the gating adapter so failed and retried requests
/// are counted accurately without altering gate behaviour.
/// </summary>
public sealed class RoundCountingWebDavClient(IWebDavClient inner) : IWebDavClient
{
    private static readonly AsyncLocal<SyncRoundRequestCounter?> ActiveCounter = new();

    public string ServerBindingFingerprint => inner.ServerBindingFingerprint;

    public static IDisposable Attach(SyncRoundRequestCounter counter)
    {
        var previous = ActiveCounter.Value;
        ActiveCounter.Value = counter;
        return new CounterRestore(previous);
    }

    public static IDisposable Scope(SyncRequestCategory category)
    {
        var counter = ActiveCounter.Value;
        return counter is null ? NullDisposable.Instance : counter.Scope(category);
    }

    public static void RecordRetry() => ActiveCounter.Value?.RecordRetry();

    public static SyncRoundRequestCounter? Current => ActiveCounter.Value;

    public Task<WebDavGetResult> GetAsync(
        string path, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("GET");
        return inner.GetAsync(path, cancellationToken);
    }

    public Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("GET");
        return inner.GetBoundedAsync(path, maxBytes, cancellationToken);
    }

    public Task<WebDavPutResult> PutAsync(
        string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
        string? contentType = null, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("PUT");
        return inner.PutAsync(path, content, condition, contentType, cancellationToken);
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("DELETE");
        return inner.DeleteAsync(path, cancellationToken);
    }

    public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("MKCOL", SyncRequestCategory.Collection);
        return inner.CreateCollectionAsync(path, cancellationToken);
    }

    public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("PROPFIND");
        return inner.ListAsync(path, cancellationToken);
    }

    public Task<WebDavHeadResult> HeadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        ActiveCounter.Value?.RecordRequest("HEAD");
        return inner.HeadAsync(path, cancellationToken);
    }

    private sealed class CounterRestore(SyncRoundRequestCounter? previous) : IDisposable
    {
        public void Dispose() => ActiveCounter.Value = previous;
    }

    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }
}
