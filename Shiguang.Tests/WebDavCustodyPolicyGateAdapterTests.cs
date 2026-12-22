using System.Net;
using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Sync;

namespace Shiguang.Tests;

/// <summary>
/// B1 credential custody (M13), transport-security policy,
/// request gate (M12) and the WebDAVClient adapter shim —
/// headers, pre-auth and status taxonomy against a fake HTTP
/// handler, no network.
/// </summary>
public sealed class WebDavCustodyPolicyGateAdapterTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "shiguang-webdav-b1-" + Guid.NewGuid().ToString("N"));

    public WebDavCustodyPolicyGateAdapterTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort test cleanup.
        }
    }

    private string StatePath => Path.Combine(_directory, "webdav-credentials.v1.bin");

    private static readonly WebDavCredentials Credentials = new(
        "https://dav.example.com/dav/", "alice", "app-password-123");

    // Entropy-bound fake DPAPI: XOR with a keystream derived
    // from the entropy; wrong entropy produces garbage that the
    // JSON layer rejects, and a marker check throws like DPAPI.
    private static byte[] FakeProtect(byte[] plaintext, byte[] entropy)
    {
        var marker = SHA256.HashData(entropy)[..8];
        var cipher = Xor(plaintext, entropy);
        return [.. marker, .. cipher];
    }

    private static byte[] FakeUnprotect(byte[] protectedData, byte[] entropy)
    {
        var marker = SHA256.HashData(entropy)[..8];
        if (protectedData.Length < 8
            || !CryptographicOperations.FixedTimeEquals(protectedData[..8], marker))
        {
            throw new CryptographicException("entropy mismatch");
        }

        return Xor(protectedData[8..], entropy);
    }

    private static byte[] Xor(byte[] data, byte[] entropy)
    {
        var keystream = SHA256.HashData(entropy);
        var result = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            result[i] = (byte)(data[i] ^ keystream[i % keystream.Length]);
        }

        return result;
    }

    private WindowsWebDavCredentialCustodyService WindowsCustody(
        Func<byte[], byte[], byte[]>? protect = null,
        Func<byte[], byte[], byte[]>? unprotect = null,
        bool isWindows = true) =>
        new(StatePath, isWindows, protect ?? FakeProtect, unprotect ?? FakeUnprotect);

    [Fact]
    public async Task Custody_StoreRetrieveClear_RoundTripAndNoPlaintextOnDisk()
    {
        var custody = WindowsCustody();
        Assert.Equal(
            WebDavCredentialRetrieveOutcome.NotStored,
            (await custody.TryRetrieveAsync()).Outcome);

        Assert.Equal(
            WebDavCredentialStoreResult.Stored,
            await custody.StoreAsync(Credentials));

        // The state file must not contain the password, username
        // or URL in plaintext (M13).
        var onDisk = await File.ReadAllBytesAsync(StatePath);
        var onDiskText = Encoding.UTF8.GetString(onDisk);
        Assert.DoesNotContain("app-password-123", onDiskText);
        Assert.DoesNotContain("alice", onDiskText);
        Assert.DoesNotContain("dav.example.com", onDiskText);

        var retrieved = await custody.TryRetrieveAsync();
        Assert.Equal(WebDavCredentialRetrieveOutcome.Retrieved, retrieved.Outcome);
        Assert.Equal(Credentials, retrieved.Credentials);

        Assert.True(await custody.ClearAsync());
        Assert.False(File.Exists(StatePath));
        Assert.Equal(
            WebDavCredentialRetrieveOutcome.NotStored,
            (await custody.TryRetrieveAsync()).Outcome);
    }

    [Fact]
    public async Task Custody_PlatformUnwrapFailure_IsTransientAndRetains()
    {
        var custody = WindowsCustody();
        await custody.StoreAsync(Credentials);

        var broken = WindowsCustody(
            unprotect: (_, _) => throw new CryptographicException("dpapi refused"));
        var result = await broken.TryRetrieveAsync();

        Assert.Equal(WebDavCredentialRetrieveOutcome.TransientFailure, result.Outcome);
        Assert.True(File.Exists(StatePath)); // nothing cleared (H1)
    }

    [Fact]
    public async Task Custody_CorruptStateFile_ReportsCorruptAndRetains()
    {
        await File.WriteAllBytesAsync(StatePath, [0x7F, 1, 2, 3]);
        var custody = WindowsCustody();

        var result = await custody.TryRetrieveAsync();

        Assert.Equal(WebDavCredentialRetrieveOutcome.Corrupt, result.Outcome);
        Assert.True(File.Exists(StatePath));
    }

    [Fact]
    public async Task Custody_SelfTestFailure_PersistsNothing()
    {
        // Wrap succeeds but unwrap returns garbage: the store-time
        // self-test must catch it before persisting (1.0.26 lesson).
        var custody = WindowsCustody(
            unprotect: (_, _) => "garbage"u8.ToArray());

        var result = await custody.StoreAsync(Credentials);

        Assert.Equal(WebDavCredentialStoreResult.TransientFailure, result);
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public async Task Custody_UnsupportedPlatform_RefusesWithoutPlaintextFallback()
    {
        var unsupported = new UnsupportedWebDavCredentialCustodyService();
        Assert.False(unsupported.IsSupported);
        Assert.Equal(
            WebDavCredentialStoreResult.Unsupported,
            await unsupported.StoreAsync(Credentials));
        Assert.Equal(
            WebDavCredentialRetrieveOutcome.Unsupported,
            (await unsupported.TryRetrieveAsync()).Outcome);

        var notWindows = WindowsCustody(isWindows: false);
        Assert.Equal(
            WebDavCredentialStoreResult.Unsupported,
            await notWindows.StoreAsync(Credentials));
        Assert.False(File.Exists(StatePath));
    }

    [Fact]
    public void Credentials_ToStringIsRedacted()
    {
        var text = Credentials.ToString();
        Assert.DoesNotContain("app-password-123", text);
        Assert.DoesNotContain("alice", text);
    }

    [Fact]
    public void Policy_HttpsAcceptedAndNormalized()
    {
        var assessment = WebDavEndpointPolicy.Assess(
            "https://dav.example.com/dav", "alice", allowInsecureLocalNetwork: false);
        Assert.True(assessment.IsHttps);
        Assert.False(assessment.RequiresInsecureRiskAcknowledgement);
        Assert.Equal("https://dav.example.com/dav/", assessment.Endpoint.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://dav.example.com/dav/", true)]   // public http: refused even with ack
    [InlineData("http://192.168.1.10:5005/dav/", false)] // LAN http without ack: refused
    [InlineData("http://10.0.0.5/dav/", false)]
    public void Policy_InsecureHttpRefused(string url, bool ack)
    {
        var ex = Assert.Throws<WebDavSyncException>(
            () => WebDavEndpointPolicy.Assess(url, "alice", ack));
        Assert.Equal(WebDavErrorKind.InsecureTransportRefused, ex.Kind);
    }

    [Theory]
    [InlineData("http://192.168.1.10:5005/dav/")]
    [InlineData("http://localhost:8080/dav/")]
    [InlineData("http://nas.local/dav/")]
    [InlineData("http://[::1]/dav/")]
    public void Policy_LanHttpWithAcknowledgement_RequiresRiskFlag(string url)
    {
        var assessment = WebDavEndpointPolicy.Assess(url, "alice", allowInsecureLocalNetwork: true);
        Assert.False(assessment.IsHttps);
        Assert.True(assessment.IsLocalNetwork);
        Assert.True(assessment.RequiresInsecureRiskAcknowledgement);
    }

    [Theory]
    [InlineData("https://alice:secret@dav.example.com/dav/")]
    [InlineData("https://dav.example.com/dav/?token=abc")]
    [InlineData("ftp://dav.example.com/dav/")]
    [InlineData("not-a-url")]
    public void Policy_MalformedUrlsRejected(string url) =>
        Assert.Throws<ArgumentException>(
            () => WebDavEndpointPolicy.Assess(url, "alice", allowInsecureLocalNetwork: true));

    [Fact]
    public void Policy_BindingFingerprintBindsUrlAndAccount()
    {
        var a = WebDavEndpointPolicy.Assess("https://dav.example.com/dav", "alice", false);
        var aSlash = WebDavEndpointPolicy.Assess("https://dav.example.com/dav/", "alice", false);
        var otherUser = WebDavEndpointPolicy.Assess("https://dav.example.com/dav/", "bob", false);
        var otherHost = WebDavEndpointPolicy.Assess("https://other.example.com/dav/", "alice", false);

        Assert.Equal(a.ServerBindingFingerprint, aSlash.ServerBindingFingerprint);
        Assert.NotEqual(a.ServerBindingFingerprint, otherUser.ServerBindingFingerprint);
        Assert.NotEqual(a.ServerBindingFingerprint, otherHost.ServerBindingFingerprint);

        var binding = new SyncServerBinding(a.ServerBindingFingerprint, "lib", "fp", SyncMode.Central);
        Assert.Equal(SyncBindingCheck.Match, binding.Check(a.ServerBindingFingerprint));
        Assert.Equal(
            SyncBindingCheck.ServerChanged, binding.Check(otherUser.ServerBindingFingerprint));
        Assert.Equal(
            SyncBindingCheck.Unbound,
            ((SyncServerBinding?)null).Check(a.ServerBindingFingerprint));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public void Gate_RollingWindowBudgetAndRetryAfter()
    {
        var clock = new ManualTimeProvider();
        var gate = new WebDavRequestGate(
            budget: 3, window: TimeSpan.FromMinutes(30),
            maxConcurrency: 4, timeProvider: clock);

        for (var i = 0; i < 3; i++)
        {
            Assert.True(gate.TryAcquire(out var lease, out _));
            lease!.Dispose();
        }

        Assert.Equal(3, gate.RequestsInWindow);
        Assert.False(gate.TryAcquire(out _, out var retryAfter));
        Assert.Equal(TimeSpan.FromMinutes(30), retryAfter);

        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(0, gate.RequestsInWindow);
        Assert.True(gate.TryAcquire(out var lease2, out _));
        lease2!.Dispose();
    }

    [Fact]
    public void Gate_ConcurrencyCapAndValidation()
    {
        var gate = new WebDavRequestGate(budget: 100, maxConcurrency: 2);
        Assert.True(gate.TryAcquire(out var first, out _));
        Assert.True(gate.TryAcquire(out var second, out _));
        Assert.False(gate.TryAcquire(out _, out _)); // both slots held

        first!.Dispose();
        Assert.True(gate.TryAcquire(out var third, out _));
        second!.Dispose();
        third!.Dispose();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => new WebDavRequestGate(maxConcurrency: 5));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new WebDavRequestGate(budget: 0));
    }

    [Fact]
    public async Task Gate_AcquireWaitsForWindow()
    {
        var clock = new ManualTimeProvider();
        var gate = new WebDavRequestGate(
            budget: 1, window: TimeSpan.FromMinutes(30),
            maxConcurrency: 2, timeProvider: clock);
        using var first = await gate.AcquireAsync();

        using var cts = new CancellationTokenSource();
        var pending = gate.AcquireAsync(cts.Token);
        Assert.False(pending.IsCompleted);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    // ---- Adapter over a fake HTTP handler ----

    private sealed class FakeHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Method, string Uri, string? IfMatch, string? IfNoneMatch,
            string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Method.Method,
                request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("If-Match", out var ifMatch)
                    ? string.Join(",", ifMatch)
                    : null,
                request.Headers.TryGetValues("If-None-Match", out var ifNoneMatch)
                    ? string.Join(",", ifNoneMatch)
                    : null,
                request.Headers.Authorization?.ToString()));
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Response(
        HttpStatusCode status, string body = "", string? etag = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8),
        };
        if (etag is not null)
        {
            response.Headers.TryAddWithoutValidation("ETag", etag);
        }

        return response;
    }

    [Fact]
    public async Task Adapter_PutSendsPreAuthAndExactConditionHeaders()
    {
        var handler = new FakeHandler(_ => Response(HttpStatusCode.Created, etag: "\"v2\""));
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var result = await adapter.PutAsync(
            SyncLayout.ManifestPath, "{}"u8.ToArray(),
            WebDavWriteCondition.Match("\"v1\""), "application/json");
        await adapter.PutAsync(
            "shiguang-sync/entries/id/hash.json", "{}"u8.ToArray(),
            WebDavWriteCondition.CreateOnly, "application/json");

        Assert.Equal("\"v2\"", result.ETag);
        Assert.Equal(2, handler.Requests.Count);
        // Pre-authenticated Basic on the FIRST request (no 401
        // challenge round trip), exact If-Match value.
        var expectedAuth = "Basic " + Convert.ToBase64String(
            Encoding.UTF8.GetBytes("alice:app-password-123"));
        Assert.Equal(expectedAuth, handler.Requests[0].Authorization);
        Assert.Equal("\"v1\"", handler.Requests[0].IfMatch);
        Assert.Null(handler.Requests[0].IfNoneMatch);
        Assert.Equal("*", handler.Requests[1].IfNoneMatch);
        Assert.Null(handler.Requests[1].IfMatch);
        Assert.EndsWith("shiguang-sync/manifest.json", handler.Requests[0].Uri);
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Total { get; private set; }
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            var count = Math.Min(1000000 - Total, destination.Length);
            Total += count;
            return ValueTask.FromResult(count);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(10L)]
    public async Task BoundedGet_StopsAtFirstExcessByte(long? declared)
    {
        var stream = new CountingStream();
        var handler = new FakeHandler(_ =>
        {
            var content = new StreamContent(stream);
            content.Headers.ContentLength = declared;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var adapter = new WebDavClientAdapter(Credentials, handlerOverride: handler);
        await Assert.ThrowsAsync<WebDavSizeLimitException>(() => adapter.GetBoundedAsync("test.bin", 70000));
        Assert.Equal(70001, stream.Total);
    }

    [Fact]
    public async Task Adapter_GetReturnsBytesAndETag()
    {
        var handler = new FakeHandler(_ =>
            Response(HttpStatusCode.OK, "hello", etag: "\"v9\""));
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var result = await adapter.GetAsync(SyncLayout.ManifestPath);

        Assert.Equal("hello", Encoding.UTF8.GetString(result.Content));
        Assert.Equal("\"v9\"", result.ETag);
    }

    [Theory]
    [InlineData(401, WebDavErrorKind.Unauthorized)]
    [InlineData(403, WebDavErrorKind.Forbidden)]
    [InlineData(404, WebDavErrorKind.NotFound)]
    [InlineData(412, WebDavErrorKind.PreconditionFailed)]
    [InlineData(423, WebDavErrorKind.Locked)]
    [InlineData(429, WebDavErrorKind.TooManyRequests)]
    [InlineData(500, WebDavErrorKind.ServerError)]
    [InlineData(507, WebDavErrorKind.ServerError)]
    [InlineData(400, WebDavErrorKind.ClientError)]
    public async Task Adapter_StatusTaxonomy(int status, WebDavErrorKind expected)
    {
        var handler = new FakeHandler(_ =>
        {
            var response = Response((HttpStatusCode)status);
            if (status == 429)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", "120");
            }

            return response;
        });
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => adapter.GetAsync(SyncLayout.ManifestPath));

        Assert.Equal(expected, ex.Kind);
        Assert.Equal(status, ex.StatusCode);
        if (status == 429)
        {
            Assert.Equal(TimeSpan.FromSeconds(120), ex.RetryAfter);
            Assert.True(ex.IsRetryable);
        }

        // No credential or URL leakage in the message (M13).
        Assert.DoesNotContain("app-password-123", ex.Message);
        Assert.DoesNotContain("dav.example.com", ex.Message);
    }

    [Fact]
    public async Task Adapter_CertificateFailureClassified()
    {
        var handler = new ThrowingHandler(new HttpRequestException(
            HttpRequestError.SecureConnectionError, "ssl"));
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => adapter.GetAsync(SyncLayout.ManifestPath));
        Assert.Equal(WebDavErrorKind.CertificateError, ex.Kind);
        Assert.False(ex.IsRetryable);
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw exception;
    }

    [Fact]
    public async Task Adapter_PropFindDepth1ParsesChildren()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/shiguang-sync/.probe-abc/</d:href>
                <d:propstat><d:prop>
                  <d:displayname>.probe-abc</d:displayname>
                  <d:resourcetype><d:collection/></d:resourcetype>
                </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/shiguang-sync/.probe-abc/probe.txt</d:href>
                <d:propstat><d:prop>
                  <d:displayname>probe.txt</d:displayname>
                  <d:getetag>"etag-1"</d:getetag>
                  <d:getcontentlength>15</d:getcontentlength>
                  <d:resourcetype/>
                </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var handler = new FakeHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
            };
            return response;
        });
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var children = await adapter.ListAsync("shiguang-sync/.probe-abc");

        var child = Assert.Single(children);
        Assert.Equal("probe.txt", child.Name);
        Assert.False(child.IsCollection);
        Assert.Equal("\"etag-1\"", child.ETag);
        Assert.Equal(15, child.ContentLength);
    }

    [Fact]
    public async Task Adapter_CollectionHrefWithoutTrailingSlash_StillCollection()
    {
        // Regression 2026-12-19: collection detection relied on
        // the href trailing slash alone; a server that omits it
        // made accounting device directories look like files and
        // dual-device ledger sync silently downloaded nothing.
        // DAV:resourcetype is the authoritative signal.
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <d:multistatus xmlns:d="DAV:">
              <d:response>
                <d:href>/dav/shiguang-sync/accounting/v1/devices/</d:href>
                <d:propstat><d:prop>
                  <d:resourcetype><d:collection/></d:resourcetype>
                </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
              </d:response>
              <d:response>
                <d:href>/dav/shiguang-sync/accounting/v1/devices/0123456789abcdef0123456789abcdef</d:href>
                <d:propstat><d:prop>
                  <d:resourcetype><d:collection/></d:resourcetype>
                </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
              </d:response>
            </d:multistatus>
            """;
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
        });
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var children = await adapter.ListAsync("shiguang-sync/accounting/v1/devices");

        var child = Assert.Single(children);
        Assert.Equal("0123456789abcdef0123456789abcdef", child.Name);
        Assert.True(child.IsCollection);
    }

    [Fact]
    public async Task Adapter_SubpathBase_JoinsLayoutWithoutDoubleSlash()
    {
        // 坚果云 shape: endpoint points INTO a user folder
        // (/dav/shiguang/). Layout paths must resolve under it
        // exactly once — no double slash, no dropped segment,
        // auth on every request.
        var handler = new FakeHandler(request =>
            request.Method.Method == "PROPFIND"
                ? new HttpResponseMessage(HttpStatusCode.MultiStatus)
                {
                    Content = new StringContent(
                        "<?xml version=\"1.0\"?><d:multistatus xmlns:d=\"DAV:\"/>",
                        Encoding.UTF8, "application/xml"),
                }
                : Response(HttpStatusCode.Created, etag: "\"v1\""));
        using var adapter = new WebDavClientAdapter(
            new WebDavCredentials(
                "https://dav.jianguoyun.com/dav/shiguang/",
                "alice@example.com", "app-password-123"),
            gate: new WebDavRequestGate(), handlerOverride: handler);

        await adapter.CreateCollectionAsync(SyncLayout.Root);
        await adapter.CreateCollectionAsync("shiguang-sync/.probe-abc");
        await adapter.PutAsync(
            "shiguang-sync/.probe-abc/probe.txt", "x"u8.ToArray(),
            WebDavWriteCondition.CreateOnly, "text/plain");
        await adapter.ListAsync("shiguang-sync/.probe-abc");

        Assert.Equal(4, handler.Requests.Count);
        foreach (var request in handler.Requests)
        {
            Assert.StartsWith(
                "https://dav.jianguoyun.com/dav/shiguang/shiguang-sync",
                request.Uri);
            Assert.DoesNotContain("//", new Uri(request.Uri).AbsolutePath);
            Assert.NotNull(request.Authorization);
        }

        Assert.Equal(
            "https://dav.jianguoyun.com/dav/shiguang/shiguang-sync/.probe-abc/probe.txt",
            handler.Requests[2].Uri);
        // Collection requests carry the trailing slash, so a
        // server that 301-redirects slash-less collections is
        // never given the chance (redirects are not followed).
        Assert.Equal(
            "https://dav.jianguoyun.com/dav/shiguang/shiguang-sync/",
            handler.Requests[0].Uri);
        Assert.Equal(
            "https://dav.jianguoyun.com/dav/shiguang/shiguang-sync/.probe-abc/",
            handler.Requests[1].Uri);
        Assert.Equal(
            "https://dav.jianguoyun.com/dav/shiguang/shiguang-sync/.probe-abc/",
            handler.Requests[3].Uri);
    }

    [Fact]
    public async Task Adapter_RedirectResponse_SurfacesStatusNotFollowed()
    {
        // Production handler has AllowAutoRedirect=false: a
        // 301 (e.g. missing trailing slash on a collection)
        // must surface as a classified failure carrying the
        // status, never a silent follow that could drop the
        // Authorization header or move the sync directory.
        var handler = new FakeHandler(_ =>
        {
            var response = Response(HttpStatusCode.MovedPermanently);
            response.Headers.Location =
                new Uri("https://dav.jianguoyun.com/dav/shiguang/shiguang-sync/");
            return response;
        });
        using var adapter = new WebDavClientAdapter(
            new WebDavCredentials(
                "https://dav.jianguoyun.com/dav/shiguang/",
                "alice@example.com", "app-password-123"),
            gate: new WebDavRequestGate(), handlerOverride: handler);

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => adapter.CreateCollectionAsync(SyncLayout.Root));

        Assert.Equal(WebDavErrorKind.ClientError, ex.Kind);
        Assert.Equal(301, ex.StatusCode);
        Assert.Single(handler.Requests);
        Assert.NotNull(handler.Requests[0].Authorization);
    }

    // ---- MKCOL response-signature matrix (2026-12-15 device
    // report: probe died at create-probe-directory with
    // kind=ProtocolError status=none against 坚果云). Every
    // candidate server response must carry its real status;
    // only a locally-thrown exception (no response at all)
    // may produce ProtocolError with no status.

    [Theory]
    [InlineData(201)] // MKCOL created (nginx/坚果云 normal)
    [InlineData(200)] // some servers answer 200 + body
    [InlineData(204)]
    [InlineData(405)] // already exists — idempotent success
    public async Task Adapter_MkcolSuccessStatuses(int status)
    {
        var handler = new FakeHandler(_ => Response((HttpStatusCode)status, "<html/>"));
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        await adapter.CreateCollectionAsync(SyncLayout.Root);

        Assert.Single(handler.Requests);
        Assert.Equal("MKCOL", handler.Requests[0].Method);
    }

    [Theory]
    [InlineData(301, WebDavErrorKind.ClientError)]
    [InlineData(401, WebDavErrorKind.Unauthorized)]
    [InlineData(403, WebDavErrorKind.Forbidden)]
    [InlineData(409, WebDavErrorKind.ClientError)]
    public async Task Adapter_MkcolFailureStatusesCarryStatus(
        int status, WebDavErrorKind expected)
    {
        var handler = new FakeHandler(_ =>
        {
            var response = Response((HttpStatusCode)status, "<html>error</html>");
            response.Content.Headers.ContentType =
                new System.Net.Http.Headers.MediaTypeHeaderValue("text/html");
            if (status == 301)
            {
                response.Headers.Location =
                    new Uri("https://dav.example.com/dav/shiguang-sync/");
            }

            return response;
        });
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => adapter.CreateCollectionAsync(SyncLayout.Root));

        Assert.Equal(expected, ex.Kind);
        Assert.Equal(status, ex.StatusCode);
        // Diagnostic detail names the response shape without
        // leaking the URL or credentials.
        Assert.NotNull(ex.DiagnosticDetail);
        Assert.Contains("contentType=text/html", ex.DiagnosticDetail);
        Assert.DoesNotContain("dav.example.com", ex.DiagnosticDetail);
        if (status == 301)
        {
            Assert.Contains("location=present", ex.DiagnosticDetail);
        }
    }

    [Fact]
    public async Task Adapter_HandlerThrowsBeforeResponse_ProtocolErrorNoStatus()
    {
        // The device signature: AndroidMessageHandler's
        // HttpURLConnection rejects MKCOL locally
        // (java.net.ProtocolException "Invalid HTTP method")
        // before any bytes leave the phone, so there is no
        // HTTP status to report. The inner exception must be
        // preserved so the probe log can name it.
        var handler = new ThrowingHandler(
            new ProtocolViolationException("Invalid HTTP method: MKCOL"));
        using var adapter = new WebDavClientAdapter(
            Credentials, gate: new WebDavRequestGate(), handlerOverride: handler);

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => adapter.CreateCollectionAsync(SyncLayout.Root));

        Assert.Equal(WebDavErrorKind.ProtocolError, ex.Kind);
        Assert.Null(ex.StatusCode);
        Assert.IsType<ProtocolViolationException>(ex.InnerException);
    }

    [Fact]
    public void Adapter_InsecureEndpointRefusedAtConstruction()
    {
        var ex = Assert.Throws<WebDavSyncException>(() => new WebDavClientAdapter(
            new WebDavCredentials("http://dav.example.com/dav/", "alice", "pw"),
            allowInsecureLocalNetwork: true,
            handlerOverride: new FakeHandler(_ => Response(HttpStatusCode.OK))));
        Assert.Equal(WebDavErrorKind.InsecureTransportRefused, ex.Kind);
    }
}
