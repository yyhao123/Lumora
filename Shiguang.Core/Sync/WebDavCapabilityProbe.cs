using System.Text;

namespace Shiguang.Core.Sync;

/// <summary>
/// One probe step failure, with the stage that actually failed
/// and the HTTP status when the server answered. Setup-stage
/// failures (create directory / initial PUT / initial GET) are
/// configuration/path problems — e.g. 坚果云's read-only
/// <c>/dav/</c> root refusing MKCOL — NOT capability verdicts:
/// the probe never reached the If-Match/PROPFIND measurements,
/// so no tier conclusion may be drawn from them (2026-12-14
/// device report: a root MKCOL refusal was masked as
/// "neither tier works").
/// </summary>
public sealed record WebDavProbeFailure(
    string Stage,
    WebDavErrorKind? Kind,
    int? StatusCode)
{
    /// <summary>True when the probe died before any capability measurement.</summary>
    public bool IsSetupFailure => Stage is WebDavProbeStage.CreateProbeDirectory
        or WebDavProbeStage.InitialPut
        or WebDavProbeStage.InitialGet;
}

/// <summary>
/// Conditional-write probe outcome (plan §四, sign-off S6①).
/// Mode determination rests ONLY on the If-Match double
/// assertion (<see cref="IfMatchEnforced"/>): a stale If-Match
/// PUT is rejected with 412 AND the read-back bytes are
/// unchanged, and a current If-Match PUT succeeds with a changed
/// ETag. If-None-Match and PROPFIND results are recorded as
/// separate capability bits — If-None-Match being unsupported
/// does not force the sharded tier (immutable version files are
/// safe under a plain PUT, freeze 2), but If-Match failing while
/// PROPFIND is also unavailable means the sharded tier cannot
/// work either: configuration stops and the user decides
/// (<see cref="RequiresUserDecision"/>), never a silent
/// downgrade of the sync promise.
///
/// Capability bits are tri-state: <c>null</c> means NOT
/// MEASURED (the probe stopped at a setup stage, see
/// <see cref="SetupFailure"/>). A bit may only become
/// <c>false</c> after its measurement actually ran and failed —
/// default-false bits on an early return once misreported a
/// read-only root as a capability verdict.
/// </summary>
public sealed record WebDavProbeResult(
    string ServerBindingFingerprint,
    bool? IfMatchEnforced,
    bool? IfNoneMatchEnforced,
    bool? PropFindDepth1Works,
    bool DeleteWorks,
    bool? StrongETags,
    string? FailureStage,
    DateTimeOffset CheckedAtUtc,
    WebDavProbeFailure? SetupFailure = null)
{
    /// <summary>Central-manifest tier is safe on this server (measured).</summary>
    public bool SupportsCentralMode => IfMatchEnforced == true;

    /// <summary>Sharded tier is viable (readers can enumerate shards, measured).</summary>
    public bool SupportsShardedMode => PropFindDepth1Works == true;

    /// <summary>
    /// Neither tier works — only when both were actually
    /// measured and failed. A setup failure is a
    /// configuration/path error, never this verdict.
    /// </summary>
    public bool RequiresUserDecision => SetupFailure is null
        && IfMatchEnforced == false
        && PropFindDepth1Works == false;

    /// <summary>The mode a first initialization would record in library.json; null when neither tier works.</summary>
    public string? DeterminedMode => SupportsCentralMode
        ? SyncMode.Central
        : SupportsShardedMode
            ? SyncMode.Sharded
            : null;
}

/// <summary>Probe stage names, recorded in <see cref="WebDavProbeResult.FailureStage"/> for diagnostics.</summary>
public static class WebDavProbeStage
{
    public const string CreateProbeDirectory = "create-probe-directory";
    public const string InitialPut = "initial-put";
    public const string InitialGet = "initial-get";
    public const string StaleIfMatch = "stale-if-match";
    public const string CurrentIfMatch = "current-if-match";
    public const string IfNoneMatchStar = "if-none-match-star";
    public const string PropFind = "propfind";
    public const string Delete = "delete";
}

/// <summary>
/// The conditional-write probe (plan §四 double assertion,
/// sign-off S6① step order): MKCOL <c>shiguang-sync/</c> and
/// <c>.probe-&lt;guid&gt;/</c>, PUT a scratch file, GET its ETag,
/// stale-If-Match PUT must 412 with bytes unchanged (status code
/// alone is not proof — a server can 412 and still have written,
/// or 200 and silently overwritten), current-If-Match PUT must
/// succeed with a changed ETag, PROPFIND Depth 1 (skipped when
/// enumeration was already measured fetching the ETag), DELETE
/// file and probe collection. Cleanup runs in a finally, best
/// effort, whatever failed. Every request goes through the
/// transport's request gate, so probe traffic counts against
/// the budget like any other (M12).
///
/// The probe never throws for server behaviour: every outcome is
/// data in <see cref="WebDavProbeResult"/>. It throws only for
/// cancellation or a locally-invalid argument. Setup-stage
/// failures (directory creation, initial PUT/GET) land in
/// <see cref="WebDavProbeResult.SetupFailure"/> as
/// configuration/path errors with stage + HTTP status, kept
/// strictly apart from capability verdicts; the wizard shows
/// the real failure point instead of a tier conclusion that was
/// never measured. Each step also emits one diagnostic line
/// (stage, outcome, error kind, HTTP status, exception type —
/// never credentials, never the server URL) via the optional
/// sink so a device log can name the exact step that failed.
/// </summary>
public static class WebDavCapabilityProbe
{
    // PayloadB is the SAME length as PayloadA with different
    // content (B1 review, deviation 4): the current-ETag step's
    // ETag-rotation assertion then proves the server's ETag is
    // content-sensitive, not merely size/mtime-sensitive — an
    // mtime+size ETag written within the same second at the
    // same length would collide and fail this step, which is
    // exactly what the central tier needs to know.
    private static readonly byte[] PayloadA = Encoding.UTF8.GetBytes("shiguang-probe-a");
    private static readonly byte[] PayloadB = Encoding.UTF8.GetBytes("shiguang-probe-b");

    // A syntactically valid strong ETag that cannot equal the
    // scratch file's real one.
    private const string StaleETag = "\"shiguang-probe-stale-etag\"";

    /// <summary>
    /// Light validation for joining an EXISTING library
    /// (2026-12-21 first-sync perf pass): the tier is already
    /// recorded in <c>library.json</c>, so re-measuring
    /// conditional writes with a 13-request scratch probe only
    /// burns the request budget. One GET of the marker proves
    /// the credentials authenticate and the path is right; the
    /// capability bits are derived from the recorded mode
    /// (central ⇒ If-Match was enforced at initialization,
    /// sharded ⇒ enumeration worked), everything else stays
    /// unmeasured (null). Returns null when no marker exists
    /// (fresh server — run the full probe) or the marker is
    /// unreadable; authentication/certificate/network failures
    /// propagate as <see cref="WebDavSyncException"/> so the
    /// wizard reports them instead of probing a dead endpoint.
    /// Write capability is proven by the join round itself,
    /// which surfaces its own error if the account is read-only.
    /// </summary>
    public static async Task<WebDavProbeResult?> TryExistingLibraryAsync(
        IWebDavClient client,
        string serverBindingFingerprint,
        TimeProvider? timeProvider = null,
        Action<string>? diagnosticSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverBindingFingerprint);
        var clock = timeProvider ?? TimeProvider.System;
        WebDavGetResult markerBytes;
        try
        {
            markerBytes = await client.GetAsync(
                SyncLayout.LibraryMarkerPath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.NotFound)
        {
            diagnosticSink?.Invoke(
                "webdav-probe: existing-library result=absent full-probe=1");
            return null;
        }

        SyncLibraryMarker marker;
        try
        {
            marker = SyncManifestCodec.DeserializeLibraryMarker(markerBytes.Content);
        }
        catch (Exception ex) when (ex is SyncManifestFormatException
                                   or System.Text.Json.JsonException)
        {
            diagnosticSink?.Invoke(
                "webdav-probe: existing-library result=unreadable full-probe=1");
            return null;
        }

        if (marker.Mode is not (SyncMode.Central or SyncMode.Sharded)
            || string.IsNullOrWhiteSpace(marker.LibraryId))
        {
            diagnosticSink?.Invoke(
                "webdav-probe: existing-library result=invalid full-probe=1");
            return null;
        }

        diagnosticSink?.Invoke(
            $"webdav-probe: existing-library result=ok mode={marker.Mode}");
        return new WebDavProbeResult(
            serverBindingFingerprint,
            IfMatchEnforced: marker.Mode == SyncMode.Central,
            IfNoneMatchEnforced: null,
            PropFindDepth1Works: marker.Mode == SyncMode.Sharded ? true : null,
            DeleteWorks: false,
            StrongETags: null,
            FailureStage: null,
            CheckedAtUtc: clock.GetUtcNow());
    }

    public static async Task<WebDavProbeResult> RunAsync(
        IWebDavClient client,
        string serverBindingFingerprint,
        TimeProvider? timeProvider = null,
        Action<WebDavProbeFailure>? errorSink = null,
        Action<string>? diagnosticSink = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverBindingFingerprint);
        var clock = timeProvider ?? TimeProvider.System;
        var probeDirectory = SyncLayout.ProbeDirectory(Guid.NewGuid());
        var probeFile = probeDirectory + "/probe.txt";

        var state = new ProbeState();
        // Tri-state capability bits: null = not measured yet.
        // They may only turn false after their measurement ran.
        bool? ifMatchEnforced = null;
        bool? ifNoneMatchEnforced = null;
        bool? propFindWorks = null;
        bool? strongETags = null;
        string? failureStage = null;
        WebDavProbeFailure? setupFailure = null;
        var createdDirectory = false;
        var createdFile = false;

        void Log(string line) => diagnosticSink?.Invoke("webdav-probe: " + line);

        void LogFailure(string stage, WebDavSyncException ex)
        {
            // status=none is only honest when no response was
            // received; then the inner exception chain is the
            // diagnosis (2026-12-15: Android's handler rejected
            // MKCOL locally — the log named neither status nor
            // inner type, costing a round trip). Type names
            // only, never messages (M13).
            var inner = new List<string>();
            for (var current = ex.InnerException; current is not null;
                 current = current.InnerException)
            {
                inner.Add(current.GetType().Name);
            }

            Log($"stage={stage} result=failed kind={ex.Kind} "
                + $"status={(ex.StatusCode?.ToString() ?? "none")} "
                + $"exception={ex.GetType().Name} "
                + $"inner={(inner.Count == 0 ? "none" : string.Join(">", inner))} "
                + $"detail={ex.DiagnosticDetail ?? "none"}");
        }

        WebDavProbeFailure SetupFailed(string stage, WebDavSyncException ex)
        {
            LogFailure(stage, ex);
            var failure = new WebDavProbeFailure(stage, ex.Kind, ex.StatusCode);
            errorSink?.Invoke(failure);
            failureStage = stage;
            setupFailure = failure;
            return failure;
        }

        Func<WebDavProbeResult>? pending = null;
        try
        {
            try
            {
                await client.CreateCollectionAsync(SyncLayout.Root, cancellationToken)
                    .ConfigureAwait(false);
                await client.CreateCollectionAsync(probeDirectory, cancellationToken)
                    .ConfigureAwait(false);
                createdDirectory = true;
                Log($"stage={WebDavProbeStage.CreateProbeDirectory} result=ok");
            }
            catch (WebDavSyncException ex)
            {
                // Configuration/path failure (e.g. read-only
                // server root): no capability was measured.
                SetupFailed(WebDavProbeStage.CreateProbeDirectory, ex);
                pending = Result; return await FinishAsync().ConfigureAwait(false);
            }

            string? etag;
            try
            {
                await client.PutAsync(
                    probeFile, PayloadA, WebDavWriteCondition.CreateOnly,
                    "text/plain", cancellationToken).ConfigureAwait(false);
                createdFile = true;
                Log($"stage={WebDavProbeStage.InitialPut} result=ok");
            }
            catch (WebDavSyncException ex)
            {
                SetupFailed(WebDavProbeStage.InitialPut, ex);
                pending = Result; return await FinishAsync().ConfigureAwait(false);
            }

            // ETag acquisition is dual-channel (2026-12-15
            // device report: 坚果云 GET answers 2xx with correct
            // bytes but NO ETag header; the probe died as a
            // setup failure and never measured anything).
            // Channel 1: GET ETag header. Channel 2: PROPFIND
            // Depth 1 on the probe directory, getetag of
            // probe.txt. No ETag on either channel is a
            // CAPABILITY verdict (central tier unavailable —
            // there is no token a conditional write could
            // match), never a setup failure: probing continues
            // to the enumeration measurement that decides the
            // sharded tier.
            var etagSource = "none";

            async Task<string?> FetchETagViaPropFindAsync()
            {
                try
                {
                    var children = await client.ListAsync(
                        probeDirectory, cancellationToken).ConfigureAwait(false);
                    var entry = children.FirstOrDefault(child =>
                        string.Equals(child.Name, "probe.txt", StringComparison.Ordinal));
                    // Enumeration itself was just measured.
                    propFindWorks = entry is not null;
                    return entry?.ETag;
                }
                catch (WebDavSyncException ex)
                {
                    LogFailure(WebDavProbeStage.PropFind, ex);
                    errorSink?.Invoke(new WebDavProbeFailure(
                        WebDavProbeStage.PropFind, ex.Kind, ex.StatusCode));
                    propFindWorks = false;
                    return null;
                }
            }

            try
            {
                var initial = await client.GetAsync(probeFile, cancellationToken)
                    .ConfigureAwait(false);
                if (!initial.Content.AsSpan().SequenceEqual(PayloadA))
                {
                    // Answered with wrong bytes: setup failure,
                    // not a capability verdict.
                    Log($"stage={WebDavProbeStage.InitialGet} result=failed "
                        + $"kind={WebDavErrorKind.ProtocolError} status=2xx "
                        + "exception=none detail=content-mismatch");
                    var failure = new WebDavProbeFailure(
                        WebDavProbeStage.InitialGet,
                        WebDavErrorKind.ProtocolError, null);
                    errorSink?.Invoke(failure);
                    failureStage = WebDavProbeStage.InitialGet;
                    setupFailure = failure;
                    pending = Result; return await FinishAsync().ConfigureAwait(false);
                }

                etag = initial.ETag;
                if (etag is not null)
                {
                    etagSource = "get-header";
                }
                else
                {
                    etag = await FetchETagViaPropFindAsync().ConfigureAwait(false);
                    etagSource = etag is not null ? "propfind" : "none";
                }

                strongETags = IsStrongETag(etag);
                Log($"stage={WebDavProbeStage.InitialGet} "
                    + $"result={(etag is not null ? "ok" : "failed")} "
                    + $"etagSource={etagSource} strongETags={strongETags}");
                if (etag is null)
                {
                    // Measured: no ETag token exists for a
                    // conditional write to match, so the central
                    // tier is unavailable on this server. Not a
                    // setup failure — If-None-Match and PROPFIND
                    // enumeration below still decide the sharded
                    // tier / NeitherTier verdict.
                    ifMatchEnforced = false;
                    failureStage = WebDavProbeStage.InitialGet;
                }
            }
            catch (WebDavSyncException ex)
            {
                SetupFailed(WebDavProbeStage.InitialGet, ex);
                pending = Result; return await FinishAsync().ConfigureAwait(false);
            }

            if (etag is not null)
            {
                // Double assertion, part 1: stale If-Match must be
                // rejected AND leave the bytes untouched. A server
                // that ignores If-Match accepts the write here — that
                // is the exact failure the central tier cannot survive.
                var staleRejected = false;
                try
                {
                    await client.PutAsync(
                        probeFile, PayloadB, WebDavWriteCondition.Match(StaleETag),
                        "text/plain", cancellationToken).ConfigureAwait(false);
                    // Accepted: condition ignored (or not compared).
                }
                catch (WebDavSyncException ex) when (ex.Kind == WebDavErrorKind.PreconditionFailed)
                {
                    staleRejected = true;
                }
                catch (WebDavSyncException ex)
                {
                    LogFailure(WebDavProbeStage.StaleIfMatch, ex);
                    errorSink?.Invoke(new WebDavProbeFailure(
                        WebDavProbeStage.StaleIfMatch, ex.Kind, ex.StatusCode));
                }

                var bytesUnchanged = false;
                try
                {
                    var afterStale = await client.GetAsync(probeFile, cancellationToken)
                        .ConfigureAwait(false);
                    bytesUnchanged = afterStale.Content.AsSpan().SequenceEqual(PayloadA);
                    etag = afterStale.ETag ?? etag;
                }
                catch (WebDavSyncException ex)
                {
                    LogFailure(WebDavProbeStage.StaleIfMatch, ex);
                    errorSink?.Invoke(new WebDavProbeFailure(
                        WebDavProbeStage.StaleIfMatch, ex.Kind, ex.StatusCode));
                }

                Log($"stage={WebDavProbeStage.StaleIfMatch} "
                    + $"result={(staleRejected && bytesUnchanged ? "ok" : "failed")} "
                    + $"staleRejected={staleRejected} bytesUnchanged={bytesUnchanged}");
                if (!staleRejected || !bytesUnchanged)
                {
                    // Measured and failed: only now may the bit
                    // become false.
                    ifMatchEnforced = false;
                    failureStage = WebDavProbeStage.StaleIfMatch;
                    // Keep probing the capability bits: PROPFIND
                    // decides whether the sharded tier can rescue
                    // this server (S6①), so do not return early.
                }
                else
                {
                    // Double assertion, part 2: the current ETag must
                    // write successfully and rotate the ETag.
                    try
                    {
                        await client.PutAsync(
                            probeFile, PayloadB, WebDavWriteCondition.Match(etag!),
                            "text/plain", cancellationToken).ConfigureAwait(false);
                        var afterCurrent = await client.GetAsync(probeFile, cancellationToken)
                            .ConfigureAwait(false);
                        // Rotation check uses the same dual
                        // channel: on a GET-ETag-less server the
                        // new token comes from PROPFIND getetag.
                        var currentETag = afterCurrent.ETag
                            ?? await FetchETagViaPropFindAsync().ConfigureAwait(false);
                        if (afterCurrent.Content.AsSpan().SequenceEqual(PayloadB)
                            && currentETag is not null
                            && !string.Equals(currentETag, etag, StringComparison.Ordinal))
                        {
                            ifMatchEnforced = true;
                            etag = currentETag;
                        }
                        else
                        {
                            ifMatchEnforced = false;
                            failureStage = WebDavProbeStage.CurrentIfMatch;
                        }
                    }
                    catch (WebDavSyncException ex)
                    {
                        LogFailure(WebDavProbeStage.CurrentIfMatch, ex);
                        errorSink?.Invoke(new WebDavProbeFailure(
                            WebDavProbeStage.CurrentIfMatch, ex.Kind, ex.StatusCode));
                        ifMatchEnforced = false;
                        failureStage = WebDavProbeStage.CurrentIfMatch;
                    }

                    Log($"stage={WebDavProbeStage.CurrentIfMatch} "
                        + $"result={(ifMatchEnforced == true ? "ok" : "failed")} "
                        + $"ifMatchEnforced={ifMatchEnforced}");
                }
            }

            // If-None-Match is no longer measured (2026-12-21
            // perf pass): the bit never decided the tier
            // (S6① — immutable version files are safe under a
            // plain PUT), and measuring it cost three serial
            // requests per configure. It stays unmeasured
            // (null), never a fabricated verdict.

            // Enumeration may already have been measured while
            // fetching the ETag via PROPFIND (坚果云 path);
            // listing again would spend a request to re-prove
            // the same bit (2026-12-21 perf pass).
            if (propFindWorks is null)
            {
                try
                {
                    var children = await client.ListAsync(probeDirectory, cancellationToken)
                        .ConfigureAwait(false);
                    propFindWorks = children.Any(
                        child => string.Equals(child.Name, "probe.txt", StringComparison.Ordinal));
                    if (propFindWorks == false)
                    {
                        failureStage ??= WebDavProbeStage.PropFind;
                    }
                }
                catch (WebDavSyncException ex)
                {
                    LogFailure(WebDavProbeStage.PropFind, ex);
                    errorSink?.Invoke(new WebDavProbeFailure(
                        WebDavProbeStage.PropFind, ex.Kind, ex.StatusCode));
                    propFindWorks = false;
                    failureStage ??= WebDavProbeStage.PropFind;
                }
            }

            Log($"stage={WebDavProbeStage.PropFind} "
                + $"result={(propFindWorks == true ? "ok" : "failed")} "
                + $"propFindWorks={propFindWorks}");

            pending = Result; return await FinishAsync().ConfigureAwait(false);
        }
        finally
        {
            // Safety net for cancellation/exception paths that
            // bypass FinishAsync; the created flags make the
            // second pass a no-op on the normal path.
            await CleanupAsync().ConfigureAwait(false);
        }

        async Task<WebDavProbeResult> FinishAsync()
        {
            // Cleanup first, then materialize the result, so
            // DeleteWorks reflects the actual deletion. The
            // finally safety net below becomes a no-op second
            // pass (created flags cleared).
            await CleanupAsync().ConfigureAwait(false);
            var result = pending!();
            Log($"done setupFailure={(result.SetupFailure is { } f ? $"{f.Stage}/{f.Kind}/{(f.StatusCode?.ToString() ?? "none")}" : "none")} "
                + $"ifMatch={result.IfMatchEnforced?.ToString() ?? "unmeasured"} "
                + $"ifNoneMatch={result.IfNoneMatchEnforced?.ToString() ?? "unmeasured"} "
                + $"propFind={result.PropFindDepth1Works?.ToString() ?? "unmeasured"} "
                + $"delete={result.DeleteWorks} "
                + $"mode={result.DeterminedMode ?? "none"}");
            return result;
        }

        async Task CleanupAsync()
        {
            if (createdFile)
            {
                createdFile = false;
                try
                {
                    await client.DeleteAsync(probeFile, CancellationToken.None)
                        .ConfigureAwait(false);
                    state.DeleteWorks = true;
                    Log($"stage={WebDavProbeStage.Delete} result=ok");
                }
                catch (WebDavSyncException ex)
                {
                    // Recorded via DeleteWorks staying false.
                    LogFailure(WebDavProbeStage.Delete, ex);
                }
            }

            if (createdDirectory)
            {
                createdDirectory = false;
                try
                {
                    await client.DeleteAsync(probeDirectory, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (WebDavSyncException)
                {
                    // Best effort: a leftover .probe-<guid> is inert.
                }
            }
        }

        WebDavProbeResult Result() => new(
            serverBindingFingerprint,
            ifMatchEnforced,
            ifNoneMatchEnforced,
            propFindWorks,
            state.DeleteWorks,
            strongETags,
            failureStage,
            clock.GetUtcNow(),
            setupFailure);
    }

    /// <summary>
    /// Strong ETag判定 (plan §四): quoted and not weak-prefixed.
    /// Recorded as a capability bit; per S6① the tier decision
    /// itself rests on the If-Match double assertion.
    /// </summary>
    public static bool IsStrongETag(string? etag) =>
        etag is { Length: >= 3 }
        && etag[0] == '"'
        && etag[^1] == '"'
        && etag[1..^1].All(c => c is '!' or (>= '#' and <= '~') or (>= '\u0080' and <= '\u00ff'));
}

/// <summary>Mutable cleanup outcome shared between the probe steps and the finally path.</summary>
internal sealed class ProbeState
{
    public bool DeleteWorks { get; set; }
}

/// <summary>
/// Persistence seam for probe results (plan §四: stored per
/// server binding in SyncMeta; changing server re-probes). B2
/// backs this with SyncMeta.
/// </summary>
public interface IProbeResultStore
{
    Task<WebDavProbeResult?> LoadAsync(
        string serverBindingFingerprint, CancellationToken cancellationToken = default);

    Task SaveAsync(WebDavProbeResult result, CancellationToken cancellationToken = default);
}

/// <summary>In-memory probe-result store for tests; B2 replaces it with SyncMeta.</summary>
public sealed class InMemoryProbeResultStore : IProbeResultStore
{
    private readonly Dictionary<string, WebDavProbeResult> _results = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public Task<WebDavProbeResult?> LoadAsync(
        string serverBindingFingerprint, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_results.GetValueOrDefault(serverBindingFingerprint));
        }
    }

    public Task SaveAsync(WebDavProbeResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        lock (_lock)
        {
            _results[result.ServerBindingFingerprint] = result;
        }

        return Task.CompletedTask;
    }
}
