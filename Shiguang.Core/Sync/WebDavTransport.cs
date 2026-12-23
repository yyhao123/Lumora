namespace Shiguang.Core.Sync;

/// <summary>
/// Error taxonomy for the WebDAV sync transport (plan §五 B1).
/// Every transport failure is classified into exactly one kind so
/// the sync engine (B2) and the settings wizard (B3) can branch on
/// semantics instead of raw status codes: 401 goes to the wizard
/// (app-password hint), 412 is a write conflict to re-read and
/// re-merge, 429/403-rate-limit backs off, and so on. The mapping
/// from HTTP status to kind is frozen here; adapters must not
/// invent their own.
/// </summary>
public enum WebDavErrorKind
{
    /// <summary>401 — credentials missing/wrong; never retried automatically (plan B2).</summary>
    Unauthorized,

    /// <summary>403 — authenticated but refused (quota, permissions, or a rate-limit face).</summary>
    Forbidden,

    /// <summary>404 — the addressed resource does not exist.</summary>
    NotFound,

    /// <summary>
    /// 412 — a conditional write's precondition failed. For the
    /// central manifest this is THE conflict signal: another device
    /// committed first; re-read, re-merge, retry (bounded, B2).
    /// </summary>
    PreconditionFailed,

    /// <summary>423 — WebDAV locked by another client.</summary>
    Locked,

    /// <summary>429 — server rate limit; <see cref="WebDavSyncException.RetryAfter"/> may carry the server's hint.</summary>
    TooManyRequests,

    /// <summary>Any 5xx from the server.</summary>
    ServerError,

    /// <summary>Any other 4xx (400/405/409/413/…); the status code is preserved on the exception.</summary>
    ClientError,

    /// <summary>
    /// TLS certificate validation failed. Never auto-retried,
    /// never bypassed. This is also the explicit
    /// "self-signed server certificate unsupported" path (B1
    /// review deviation 1): Android 7+ does not trust
    /// user-installed CAs by default and the app ships no
    /// networkSecurityConfig, so a self-signed LAN NAS lands
    /// here until a product decision says otherwise; the
    /// engine stops and surfaces it, the B3 wizard copy states
    /// it plainly.
    /// </summary>
    CertificateError,

    /// <summary>DNS/connect/reset/timeout — no HTTP response was received.</summary>
    NetworkError,

    /// <summary>The server answered but not in a form the protocol allows (malformed DAV XML, …).</summary>
    ProtocolError,

    /// <summary>
    /// A conditional write reported success but the read-back bytes
    /// differ from what was written: the server (or a proxy in
    /// front of it) is ignoring If-Match (plan §四 runtime check).
    /// Sync must stop and prompt migration; blind writing on a
    /// central manifest without CAS loses updates silently.
    /// </summary>
    ConditionalWriteIgnored,

    /// <summary>Refused locally before any request: plain http to a non-local host, or http without the explicit risk acknowledgement.</summary>
    InsecureTransportRefused,

    /// <summary>Refused locally by the client-side request budget (plan M12 transport side).</summary>
    LocalBudgetExceeded,
}

/// <summary>
/// The single exception type crossing the <see cref="IWebDavClient"/>
/// boundary. Messages are constructed from the operation name and
/// the error kind only — never the server URL (its path may embed
/// the account name), never credentials, never an Authorization
/// header (plan M13 log hygiene). The relative sync path
/// (<c>shiguang-sync/…</c>, our own layout) is safe to carry.
/// </summary>
public sealed class WebDavSyncException : Exception
{
    public WebDavSyncException(
        WebDavErrorKind kind,
        string operation,
        int? statusCode = null,
        TimeSpan? retryAfter = null,
        Exception? innerException = null,
        string? diagnosticDetail = null)
        : base(BuildMessage(kind, operation, statusCode), innerException)
    {
        Kind = kind;
        Operation = operation;
        StatusCode = statusCode;
        RetryAfter = retryAfter;
        DiagnosticDetail = diagnosticDetail;
    }

    public WebDavErrorKind Kind { get; }

    /// <summary>HTTP method / logical operation that failed (e.g. <c>PUT</c>).</summary>
    public string Operation { get; }

    /// <summary>HTTP status when a response was received; null for local/network failures.</summary>
    public int? StatusCode { get; }

    /// <summary>Server <c>Retry-After</c> hint (429/503), when present and parseable.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// Log-safe response-shape tokens (e.g.
    /// <c>location=present contentType=text/html</c>) so a
    /// device log can name what the server actually answered.
    /// Never the URL, never credentials, never header values
    /// beyond the media type (M13).
    /// </summary>
    public string? DiagnosticDetail { get; }

    /// <summary>
    /// Whether a later retry of the whole sync round can plausibly
    /// succeed without user action. 401/403/412/certificate are
    /// never blind-retried (plan B2); the engine owns backoff.
    /// </summary>
    public bool IsRetryable => Kind is WebDavErrorKind.TooManyRequests
        or WebDavErrorKind.ServerError
        or WebDavErrorKind.NetworkError
        or WebDavErrorKind.Locked;

    /// <summary>Frozen status → kind mapping (plan §五 B1 taxonomy).</summary>
    public static WebDavErrorKind ClassifyStatus(int statusCode) => statusCode switch
    {
        401 => WebDavErrorKind.Unauthorized,
        403 => WebDavErrorKind.Forbidden,
        404 => WebDavErrorKind.NotFound,
        412 => WebDavErrorKind.PreconditionFailed,
        423 => WebDavErrorKind.Locked,
        429 => WebDavErrorKind.TooManyRequests,
        >= 500 and <= 599 => WebDavErrorKind.ServerError,
        _ => WebDavErrorKind.ClientError,
    };

    private static string BuildMessage(WebDavErrorKind kind, string operation, int? statusCode) =>
        statusCode is { } code
            ? $"WebDAV {operation} failed: {kind} (HTTP {code})."
            : $"WebDAV {operation} failed: {kind}.";
}

/// <summary>
/// The write precondition for one PUT — the If-Match shim's core
/// contract (plan §五 B1, review CR必查). There is deliberately no
/// default: every caller must state its precondition explicitly,
/// and <see cref="Unconditional"/> is a named, grep-able opt-out
/// reserved for the capability probe's scratch file and the
/// sharded tier's single-writer shard writes (the tier exists
/// because the server ignores preconditions; read-back
/// verification is its guard). The manifest
/// commit point is always <see cref="IfMatch"/> (update) or
/// <see cref="IfNoneMatchStar"/> (create); immutable version files
/// are <see cref="IfNoneMatchStar"/> so a duplicate push is a
/// harmless 412 the engine treats as already-present.
/// </summary>
public abstract record WebDavWriteCondition
{
    private WebDavWriteCondition()
    {
    }

    /// <summary>No precondition header. Probe scratch + own-shard writes only — never the central manifest.</summary>
    public sealed record Unconditional : WebDavWriteCondition;

    /// <summary><c>If-Match: &lt;etag&gt;</c> — write only if the current ETag still equals <paramref name="ETag"/>.</summary>
    public sealed record IfMatch(string ETag) : WebDavWriteCondition;

    /// <summary><c>If-None-Match: *</c> — create only; 412 when the resource already exists.</summary>
    public sealed record IfNoneMatchStar : WebDavWriteCondition;

    public static WebDavWriteCondition None { get; } = new Unconditional();

    public static WebDavWriteCondition CreateOnly { get; } = new IfNoneMatchStar();

    public static WebDavWriteCondition Match(string etag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(etag);
        return new IfMatch(etag);
    }
}

/// <summary>Result of a GET: full bytes plus the validator the next conditional write needs.</summary>
public sealed record WebDavGetResult(byte[] Content, string? ETag);

/// <summary>Result of a PUT: the new ETag when the server reports one (not all do — then read back).</summary>
public sealed record WebDavPutResult(string? ETag);

/// <summary>Result of a HEAD.</summary>
/// <summary>HEAD outcome; <see cref="ServerDate"/> is the server's Date header when present (clock-skew hint only, never adjudication input — freeze 4).</summary>
public sealed record WebDavHeadResult(
    string? ETag, long? ContentLength, DateTimeOffset? ServerDate = null);

/// <summary>One child of a Depth-1 PROPFIND.</summary>
public sealed record WebDavResourceEntry(string Name, bool IsCollection, string? ETag, long? ContentLength);

/// <summary>
/// The transport abstraction the whole sync layer is written
/// against (plan §五 B1). Paths are endpoint-relative, slash-joined
/// segments from our own layout (<see cref="SyncLayout"/>) — never
/// absolute URLs, never user input — so implementations may log
/// them safely. All failures throw <see cref="WebDavSyncException"/>;
/// cancellation propagates as <see cref="OperationCanceledException"/>.
///
/// Implementations must: send pre-authenticated Basic credentials
/// (no 401-challenge round trip per file, plan M12), pass through
/// the client-side request gate, and emit the exact precondition
/// headers <see cref="WebDavWriteCondition"/> names. The production
/// implementation is the WebDAVClient 3.3.0 adapter in
/// Shiguang.Infrastructure; tests drive a fake in-memory server,
/// including one that ignores If-Match.
/// </summary>
public interface IWebDavClient
{
    string ServerBindingFingerprint => "";

    async Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        var result = await GetAsync(path, cancellationToken).ConfigureAwait(false);
        if (result.Content.Length > maxBytes) throw new WebDavSizeLimitException();
        return result;
    }

    Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default);

    Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default);

    Task DeleteAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>MKCOL, idempotent: an already-existing collection is success.</summary>
    Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>PROPFIND Depth 1: the collection's immediate children (the collection itself excluded).</summary>
    Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default);

    Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>
/// Server-side layout (plan §一, frozen M1): immutable version
/// files addressed by semantic hash, the manifest as the single
/// commit point, attachment ciphertext objects under random
/// ids (stage 2). Central mode
/// writes <see cref="ManifestPath"/>; the sharded fallback writes
/// one <see cref="ShardPath"/> per device, single-writer (§四).
/// </summary>
public static class SyncLayout
{
    public const string Root = "shiguang-sync";
    public const string LibraryMarkerPath = Root + "/library.json";
    public const string ManifestPath = Root + "/manifest.json";
    public const string ShardsDirectory = Root + "/manifests";
    public const string EntriesDirectory = Root + "/entries";
    public const string TemplatesDirectory = Root + "/templates";
    public const string AttachmentsDirectory = Root + "/attachments";

    public static string ShardPath(string deviceId) =>
        $"{ShardsDirectory}/{deviceId}.json";

    public static string EntryVersionPath(Guid entryId, string semanticHash) =>
        $"{EntriesDirectory}/{entryId:D}/{semanticHash}.json";

    public static string TemplateVersionPath(Guid templateId, string semanticHash) =>
        $"{TemplatesDirectory}/{templateId:D}/{semanticHash}.json";

    /// <summary>
    /// Stage 2: attachment ciphertext objects live under a random
    /// object id, never the plaintext content hash (a hash name
    /// would let the server confirm a known file). The same
    /// directory also held the pre-stage-2 plaintext objects named
    /// by content hash; those are deleted by GC once the encrypted
    /// replacement is committed (see the legacy GC candidates).
    /// </summary>
    public static string AttachmentPath(string objectId) =>
        $"{AttachmentsDirectory}/{objectId}";

    /// <summary>
    /// P2-C diary bootstrap snapshot cache. Deliberately
    /// outside every directory older clients scan (manifests,
    /// entries, templates, attachments), so old clients ignore
    /// it entirely. Each device single-writes only its own
    /// subdirectory; there is no shared pointer file.
    /// </summary>
    public const string BootstrapDirectory = Root + "/bootstrap";

    public static string BootstrapDeviceDirectory(string deviceId) =>
        $"{BootstrapDirectory}/{deviceId}";

    public static string BootstrapHeadPath(string deviceId) =>
        $"{BootstrapDeviceDirectory(deviceId)}/head.json";

    public static string BootstrapPackPath(string deviceId, string packFile) =>
        $"{BootstrapDeviceDirectory(deviceId)}/{packFile}";

    /// <summary>Probe scratch directory (plan §四): created per probe run, always cleaned up.</summary>
    public static string ProbeDirectory(Guid probeId) =>
        $"{Root}/.probe-{probeId:N}";
}

public sealed class WebDavSizeLimitException() : IOException("WebDAV download exceeds size limit.");
