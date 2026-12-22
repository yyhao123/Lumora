using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Text;
using Shiguang.Core.Sync;
using WebDAVClient;
using WebDAVClient.Helpers;
using WebDAVClient.Protocol;

namespace Shiguang.Infrastructure.Sync;

/// <summary>
/// Production <see cref="IWebDavClient"/> over WebDAVClient
/// 3.3.0's <c>DavClient</c> (plan §五 B1) — the If-Match shim.
/// The library already speaks conditional requests
/// (<c>DavRequestOptions.IfMatch / IfNoneMatch</c>); the shim is
/// the enforcement layer around it:
///
/// - every PUT carries exactly the precondition the caller
///   named in <see cref="WebDavWriteCondition"/> — the manifest
///   commit point can never degrade to an unconditional write
///   because the API has no default;
/// - 412 maps to <see cref="WebDavErrorKind.PreconditionFailed"/>,
///   the conflict signal the engine re-merges on;
/// - credentials are pre-authenticated Basic on every request
///   (no 401-challenge round trip per file, plan M12) and never
///   appear in exception messages or logs;
/// - redirects and decompression are disabled (the library
///   requires it, and a redirect would silently move the sync
///   directory — and the Authorization header — elsewhere);
/// - every request passes the client-side budget/concurrency
///   gate, probe and read-back traffic included (S6②);
/// - the endpoint is assessed by
///   <see cref="WebDavEndpointPolicy"/> before construction:
///   https, or acknowledged http on the local network only.
///
/// Handler: an explicit <see cref="SocketsHttpHandler"/>,
/// never the platform default. On Android the default is
/// <c>AndroidMessageHandler</c> over Java's
/// <c>HttpURLConnection</c>, whose <c>setRequestMethod</c>
/// whitelist (GET/POST/HEAD/OPTIONS/PUT/DELETE/TRACE) rejects
/// MKCOL and PROPFIND locally with
/// <c>java.net.ProtocolException: Invalid HTTP method</c>
/// before any bytes leave the phone — device-proven
/// 2026-12-15 against 坚果云： the probe died at directory
/// creation with ProtocolError and no HTTP status, on every
/// address shape, because the request never existed.
/// WebDAV is impossible over that handler, so this adapter
/// pins SocketsHttpHandler (arbitrary methods, same handler
/// on every platform, TLS validated against the system trust
/// store). This supersedes the plan §二.4 handler pin for
/// the sync transport; the csproj pin remains for any future
/// plain-HTTP use. Honest scope (B1 review, deviation 1):
/// Android 7+ apps do not trust user-installed CAs by
/// default and this app ships no networkSecurityConfig, so a
/// LAN NAS presenting a self-signed certificate fails
/// validation with
/// <see cref="WebDavErrorKind.CertificateError"/> — explicitly
/// unsupported until a product decision (trust user CAs /
/// certificate pinning / stay unsupported) is taken.
/// Nothing here bypasses or retries past a certificate
/// failure.
/// </summary>
public sealed class WebDavClientAdapter : IWebDavClient, IDisposable
{
    private readonly DavClient _client;
    private readonly HttpClient _http;
    private readonly IWebDavRequestGate _gate;
    private readonly bool _ownsGate;

    public WebDavClientAdapter(
        WebDavCredentials credentials,
        bool allowInsecureLocalNetwork = false,
        IWebDavRequestGate? gate = null,
        HttpMessageHandler? handlerOverride = null)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var assessment = WebDavEndpointPolicy.Assess(
            credentials.ServerUrl, credentials.Username, allowInsecureLocalNetwork);
        Endpoint = assessment.Endpoint;
        ServerBindingFingerprint = assessment.ServerBindingFingerprint;

        // SocketsHttpHandler explicitly (see class remarks):
        // the Android default handler cannot emit MKCOL /
        // PROPFIND at all.
        var handler = handlerOverride ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(5),
        };
        // Pre-authenticated Basic (M12): set once, sent on every
        // request, no challenge round trip. The header value is
        // derived from the custody blob and lives only in this
        // HttpClient instance.
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(
                credentials.Username + ":" + credentials.Password)));
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Shiguang/1.0 WebDAV-Sync");

        _client = new DavClient(assessment.Endpoint, _http);
        _gate = gate ?? new WebDavRequestGate();
        _ownsGate = gate is null;
    }

    public Uri Endpoint { get; }

    public string ServerBindingFingerprint { get; }

    // Request headers only so HttpClient cannot buffer a chunked response before the cap.
    public async Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_http.Timeout);
        try
        {
            var relative = string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            using var response = await _http.GetAsync(new Uri(Endpoint, relative),
                HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                throw new WebDavSyncException(WebDavSyncException.ClassifyStatus(status),
                    "GET", status, ParseRetryAfter(response.Headers.RetryAfter?.ToString()));
            }

            if (response.Content.Headers.ContentLength > maxBytes) throw new WebDavSizeLimitException();
            using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[65536];
            while (true)
            {
                int limit = (int)Math.Min(chunk.Length, maxBytes - buffer.Length + 1);
                int count = await stream.ReadAsync(chunk.AsMemory(0, limit), timeout.Token).ConfigureAwait(false);
                if (count == 0) break;
                if (buffer.Length + count > maxBytes) throw new WebDavSizeLimitException();
                buffer.Write(chunk, 0, count);
            }

            return new WebDavGetResult(buffer.ToArray(), response.Headers.ETag?.ToString());
        }
        catch (Exception ex) when (ex is not (WebDavSyncException or WebDavSizeLimitException)
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "GET");
        }
    }

    public async Task<WebDavGetResult> GetAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var result = await _client.DownloadAsync(
                ToDavPath(path), cancellationToken: cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "GET");
            if (result.Content is null)
            {
                throw new WebDavSyncException(WebDavErrorKind.ProtocolError, "GET", result.StatusCode);
            }

            using var buffer = new MemoryStream();
            await result.Content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            // ETag透出双读: library property first, raw header
            // fallback (header name matching is case-insensitive
            // in HttpHeaders; weak W/ values pass through
            // verbatim — the probe measures, we do not rewrite).
            // 坚果云 GET omits ETag entirely (device-proven
            // 2026-12-15); callers fall back to PROPFIND getetag.
            return new WebDavGetResult(
                buffer.ToArray(), result.ETag ?? result.GetHeader("ETag"));
        }
        catch (Exception ex) when (ex is not WebDavSyncException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "GET");
        }
    }

    public async Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(condition);
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (ifMatch, ifNoneMatch) = condition switch
            {
                WebDavWriteCondition.IfMatch match => (match.ETag, (string?)null),
                WebDavWriteCondition.IfNoneMatchStar => (null, "*"),
                WebDavWriteCondition.Unconditional => (null, null),
                _ => throw new ArgumentOutOfRangeException(
                    nameof(condition), condition, "Unknown write condition."),
            };
            var options = new UploadOptions
            {
                ContentType = contentType ?? "application/octet-stream",
                IfMatch = ifMatch,
                IfNoneMatch = ifNoneMatch,
            };
            using var stream = new MemoryStream(content.ToArray(), writable: false);
            var result = await _client.UploadAsync(
                ToDavPath(path), stream, options, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "PUT");
            return new WebDavPutResult(result.GetHeader("ETag"));
        }
        catch (Exception ex) when (ex is not WebDavSyncException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "PUT");
        }
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _client.DeleteAsync(
                ToDavPath(path), cancellationToken: cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "DELETE");
        }
        catch (Exception ex) when (ex is not WebDavSyncException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "DELETE");
        }
    }

    public async Task CreateCollectionAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _client.CreateCollectionAsync(
                ToCollectionDavPath(path), cancellationToken: cancellationToken).ConfigureAwait(false);
            // 405 on MKCOL means the collection already exists —
            // idempotent success by contract. (A file in the way
            // also yields 405 on some servers; the subsequent PUT
            // then fails loudly, which is the honest outcome.)
            if (result.StatusCode == 405)
            {
                return;
            }

            EnsureSuccess(result, "MKCOL");
        }
        catch (Exception ex) when (ex is not WebDavSyncException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "MKCOL");
        }
    }

    public async Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _client.PropFindAsync(
                ToCollectionDavPath(path),
                new PropFindOptions { Depth = DavDepth.One },
                cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "PROPFIND");

            var entries = new List<WebDavResourceEntry>();
            foreach (var resource in result.Resources)
            {
                if (resource.Hrefs.Count == 0)
                {
                    continue;
                }

                var href = resource.Hrefs[0];
                // Collection detection must not rely on the href
                // trailing slash alone: servers are not required
                // to slash-terminate collection hrefs in
                // multistatus responses, and 坚果云's shape left
                // accounting device directories looking like
                // files — the engine filtered every other device
                // out and reported a successful 0-download round
                // forever (device-proven 2026-12-19, dual-end
                // ledger never converged). The authoritative
                // signal is DAV:resourcetype; the slash stays
                // as a fallback hint.
                var isCollection = href.EndsWith('/')
                    || DavProperties.ResourceTypes.Read(resource)
                        .Any(decoded => decoded.HasValue
                            && decoded.Value is not null
                            && decoded.Value.Any(type =>
                                type.LocalName == "collection"
                                && type.Namespace == "DAV:"));
                var name = Uri.UnescapeDataString(
                    href.TrimEnd('/').Split('/')[^1]);
                // Skip the addressed collection itself: Depth-1
                // includes it, the contract returns children only.
                if (IsSelfHref(href, path))
                {
                    continue;
                }

                string? etag = null;
                foreach (var decoded in DavProperties.ETag.Read(resource))
                {
                    if (decoded.HasValue)
                    {
                        etag = decoded.Value;
                        break;
                    }
                }

                long? length = null;
                foreach (var decoded in DavProperties.ContentLength.Read(resource))
                {
                    if (decoded.HasValue)
                    {
                        length = decoded.Value;
                        break;
                    }
                }

                entries.Add(new WebDavResourceEntry(name, isCollection, etag, length));
            }

            return entries;
        }
        catch (Exception ex) when (ex is not WebDavSyncException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "PROPFIND");
        }
    }

    public async Task<WebDavHeadResult> HeadAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await _client.HeadAsync(
                ToDavPath(path), cancellationToken: cancellationToken).ConfigureAwait(false);
            EnsureSuccess(result, "HEAD");
            long? length = long.TryParse(
                result.GetHeader("Content-Length"),
                System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsed)
                ? parsed
                : null;
            // Server Date feeds only the clock-skew hint on the
            // status page (freeze 4: never an adjudication input).
            DateTimeOffset? serverDate = DateTimeOffset.TryParse(
                result.GetHeader("Date"),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal
                    | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsedDate)
                ? parsedDate
                : null;
            return new WebDavHeadResult(result.GetHeader("ETag"), length, serverDate);
        }
        catch (Exception ex) when (ex is not WebDavSyncException
                                   && !cancellationToken.IsCancellationRequested)
        {
            throw MapException(ex, "HEAD");
        }
    }

    public void Dispose()
    {
        _client.Dispose();
        _http.Dispose();
        _ = _ownsGate; // gate holds no disposable resources
    }

    private bool IsSelfHref(string href, string requestedPath)
    {
        // The collection's own href ends with the requested
        // path's last segment (plus optional slash); children
        // carry one more segment. Compare resolved paths.
        var hrefPath = Uri.TryCreate(href, UriKind.Absolute, out var absolute)
            ? absolute.AbsolutePath
            : href;
        var endpointPath = Endpoint.AbsolutePath;
        var expected = endpointPath + requestedPath.Trim('/');
        return string.Equals(
            hrefPath.TrimEnd('/'), expected.TrimEnd('/'), StringComparison.Ordinal);
    }

    private static DavPath ToDavPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return DavPath.FromSegments(segments);
    }

    /// <summary>
    /// Collection-addressed requests (MKCOL/PROPFIND) carry the
    /// trailing slash. Without it, nginx-fronted servers
    /// （坚果云） answer 301 to the slashed URL; redirects are
    /// deliberately not followed (Authorization must never ride
    /// a redirect), so a slash-less collection request would
    /// fail the probe at directory creation on exactly the
    /// servers the preset targets. Segments are escaped once,
    /// matching <see cref="DavPath.FromSegments"/> semantics.
    /// </summary>
    private static DavPath ToCollectionDavPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var reference = string.Join(
            "/", segments.Select(Uri.EscapeDataString)) + "/";
        return DavPath.Parse(reference);
    }

    private static void EnsureSuccess(DavResponse response, string operation)
    {
        if (response.StatusCode is >= 200 and <= 299)
        {
            return;
        }

        throw new WebDavSyncException(
            WebDavSyncException.ClassifyStatus(response.StatusCode),
            operation,
            response.StatusCode,
            ParseRetryAfter(response.GetHeader("Retry-After")),
            diagnosticDetail: DescribeResponse(response));
    }

    /// <summary>
    /// Log-safe response shape: whether a redirect target was
    /// offered and the media type — never the Location value
    /// itself (it embeds the server URL/account path, M13).
    /// A failure with a status must always be diagnosable
    /// from the log line alone (2026-12-15 device report:
    /// status=none with no inner type named).
    /// </summary>
    private static string DescribeResponse(DavResponse response)
    {
        var location = string.IsNullOrWhiteSpace(response.GetHeader("Location"))
            ? "absent"
            : "present";
        var contentType = response.GetHeader("Content-Type")
            ?.Split(';')[0].Trim();
        return $"location={location} "
            + $"contentType={(string.IsNullOrWhiteSpace(contentType) ? "none" : contentType)}";
    }

    private static TimeSpan? ParseRetryAfter(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return null;
        }

        if (long.TryParse(
                header, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(
                header, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var when))
        {
            var delta = when - DateTimeOffset.UtcNow;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        return null;
    }

    private static WebDavSyncException MapException(Exception exception, string operation)
    {
        switch (exception)
        {
            case WebDAVException dav:
            {
                var status = dav.ResponseStatusCode ?? dav.FailedStatusCode;
                return status is { } code
                    ? new WebDavSyncException(
                        WebDavSyncException.ClassifyStatus(code), operation, code,
                        innerException: dav)
                    : new WebDavSyncException(
                        WebDavErrorKind.ProtocolError, operation, innerException: dav);
            }
            case HttpRequestException http:
            {
                // Certificate failures surface as an
                // AuthenticationException in the inner chain
                // (SocketsHttpHandler) or an HttpRequestError
                // classification; both are terminal, never
                // bypassed or retried blind.
                var kind = http.HttpRequestError == HttpRequestError.SecureConnectionError
                    || HasInner<AuthenticationException>(http)
                    ? WebDavErrorKind.CertificateError
                    : WebDavErrorKind.NetworkError;
                return new WebDavSyncException(kind, operation, innerException: http);
            }
            case TaskCanceledException:
                // HttpClient.Timeout, not caller cancellation
                // (the catch filters check the caller's token, so
                // a genuine cancel propagates untouched).
                return new WebDavSyncException(
                    WebDavErrorKind.NetworkError, operation, innerException: exception);
            default:
                return new WebDavSyncException(
                    WebDavErrorKind.ProtocolError, operation, innerException: exception);
        }
    }

    private static bool HasInner<T>(Exception exception) where T : Exception
    {
        for (var current = exception.InnerException; current is not null;
             current = current.InnerException)
        {
            if (current is T)
            {
                return true;
            }
        }

        return false;
    }
}
