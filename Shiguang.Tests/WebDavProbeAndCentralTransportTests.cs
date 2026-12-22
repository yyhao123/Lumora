using Shiguang.Core.Sync;

namespace Shiguang.Tests;

/// <summary>
/// B1 probe + central-tier transport against the fake server
/// (plan §四/§五 B1, sign-off S6). The headline case is the
/// server that ignores If-Match: the probe must catch it via
/// the double assertion (412 AND bytes unchanged) and keep the
/// central tier off it.
/// </summary>
public sealed class WebDavProbeAndCentralTransportTests
{
    private const string Binding = "binding-fingerprint-test";

    [Fact]
    public async Task Probe_HealthyServer_DeterminesCentralAndCleansUp()
    {
        var server = new FakeWebDavServer();

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.True(result.IfMatchEnforced);
        // If-None-Match is no longer measured (perf pass): the
        // bit never decided the tier and cost 3 serial requests.
        Assert.Null(result.IfNoneMatchEnforced);
        Assert.True(server.RequestCount <= 11,
            $"probe spent {server.RequestCount} requests");
        Assert.True(result.PropFindDepth1Works);
        Assert.True(result.DeleteWorks);
        Assert.True(result.StrongETags);
        Assert.True(result.SupportsCentralMode);
        Assert.Equal(SyncMode.Central, result.DeterminedMode);
        Assert.Null(result.FailureStage);
        // Cleanup: no .probe-* collection or scratch file remains.
        var children = await server.ListAsync(SyncLayout.Root);
        Assert.DoesNotContain(children, child => child.Name.StartsWith(".probe-"));
    }

    [Fact]
    public async Task Probe_ServerIgnoringIfMatch_IsInterceptedFromCentralTier()
    {
        var server = new FakeWebDavServer { IgnoreIfMatch = true };

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.False(result.IfMatchEnforced);
        Assert.False(result.SupportsCentralMode);
        Assert.Equal(WebDavProbeStage.StaleIfMatch, result.FailureStage);
        // PROPFIND works, so the sharded tier rescues this server.
        Assert.True(result.SupportsShardedMode);
        Assert.Equal(SyncMode.Sharded, result.DeterminedMode);
        Assert.False(result.RequiresUserDecision);
        var children = await server.ListAsync(SyncLayout.Root);
        Assert.DoesNotContain(children, child => child.Name.StartsWith(".probe-"));
    }

    [Fact]
    public async Task Probe_IfNoneMatchUnsupported_DoesNotForceShardedTier()
    {
        // S6①: tier determination rests only on the If-Match
        // double assertion; If-None-Match is a capability bit.
        var server = new FakeWebDavServer { IgnoreIfNoneMatch = true };

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.True(result.IfMatchEnforced);
        Assert.Null(result.IfNoneMatchEnforced);
        Assert.True(result.SupportsCentralMode);
        Assert.Equal(SyncMode.Central, result.DeterminedMode);
    }

    [Fact]
    public async Task Probe_IfMatchIgnoredAndPropFindBroken_RequiresUserDecision()
    {
        var server = new FakeWebDavServer { IgnoreIfMatch = true, PropFindBroken = true };

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.False(result.SupportsCentralMode);
        Assert.False(result.SupportsShardedMode);
        Assert.True(result.RequiresUserDecision);
        Assert.Null(result.DeterminedMode);
    }

    [Fact]
    public async Task Probe_WeakETags_RecordedAsCapabilityBit()
    {
        var server = new FakeWebDavServer { WeakETags = true };

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.False(result.StrongETags);
        // The double assertion still decides the tier (S6①).
        Assert.True(result.IfMatchEnforced);
    }

    [Fact]
    public async Task Probe_AuthFailure_ReportsStageAndKind()
    {
        var server = new FakeWebDavServer();
        server.ForcedStatusByMethod["MKCOL"] = 401;
        WebDavProbeFailure? seen = null;

        var result = await WebDavCapabilityProbe.RunAsync(
            server, Binding, errorSink: failure => seen = failure);

        Assert.False(result.SupportsCentralMode);
        Assert.Equal(WebDavProbeStage.CreateProbeDirectory, result.FailureStage);
        Assert.Equal(WebDavErrorKind.Unauthorized, seen?.Kind);
        Assert.Equal(401, seen?.StatusCode);
        // Setup failure: nothing was measured, no tier verdict.
        Assert.NotNull(result.SetupFailure);
        Assert.Null(result.IfMatchEnforced);
        Assert.Null(result.PropFindDepth1Works);
        Assert.False(result.RequiresUserDecision);
    }

    [Fact]
    public async Task Probe_ReadOnlyRoot_IsSetupFailureNotNeitherTier()
    {
        // 2026-12-14 device report: 坚果云 /dav/ root refuses
        // MKCOL; the probe must report a configuration/path
        // failure with stage + status, never "neither tier".
        var server = new FakeWebDavServer { ReadOnlyRoot = true };
        var log = new List<string>();

        var result = await WebDavCapabilityProbe.RunAsync(
            server, Binding, diagnosticSink: log.Add);

        Assert.NotNull(result.SetupFailure);
        Assert.True(result.SetupFailure!.IsSetupFailure);
        Assert.Equal(
            WebDavProbeStage.CreateProbeDirectory, result.SetupFailure.Stage);
        Assert.Equal(WebDavErrorKind.Forbidden, result.SetupFailure.Kind);
        Assert.Equal(403, result.SetupFailure.StatusCode);
        // Capability bits stay unmeasured, not default-false.
        Assert.Null(result.IfMatchEnforced);
        Assert.Null(result.IfNoneMatchEnforced);
        Assert.Null(result.PropFindDepth1Works);
        Assert.Null(result.StrongETags);
        Assert.False(result.RequiresUserDecision);
        Assert.Null(result.DeterminedMode);
        // The diagnostic trail names the exact failing step.
        Assert.Contains(log, line =>
            line.Contains("stage=create-probe-directory")
            && line.Contains("result=failed")
            && line.Contains("status=403"));
        Assert.Contains(log, line => line.Contains("unmeasured"));
    }

    [Fact]
    public async Task Probe_ReadOnlyRootWithSeededFolder_MeasuresNormally()
    {
        // User created the sync folder in the drive and the
        // endpoint points into it: root collection exists,
        // probe proceeds to real capability measurement.
        var server = new FakeWebDavServer { ReadOnlyRoot = true };
        server.SeedCollection(SyncLayout.Root);

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.Null(result.SetupFailure);
        Assert.True(result.IfMatchEnforced);
        Assert.True(result.PropFindDepth1Works);
        Assert.Equal(SyncMode.Central, result.DeterminedMode);
    }

    [Fact]
    public async Task Probe_InitialPutFailure_IsSetupFailure()
    {
        var server = new FakeWebDavServer();
        server.ForcedStatusByMethod["PUT"] = 507;

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.NotNull(result.SetupFailure);
        Assert.Equal(WebDavProbeStage.InitialPut, result.SetupFailure!.Stage);
        Assert.Equal(507, result.SetupFailure.StatusCode);
        Assert.Null(result.IfMatchEnforced);
        Assert.Null(result.PropFindDepth1Works);
        Assert.False(result.RequiresUserDecision);
    }

    [Fact]
    public async Task Probe_GetETagMissing_PropFindETagDeterminesCentral()
    {
        // 2026-12-15 device report: 坚果云 GET omits ETag.
        // PROPFIND getetag is the second channel; the double
        // assertion then measures If-Match for real.
        var server = new FakeWebDavServer { OmitGetETag = true };
        var log = new List<string>();

        var result = await WebDavCapabilityProbe.RunAsync(
            server, Binding, diagnosticSink: log.Add);

        Assert.Null(result.SetupFailure);
        Assert.True(result.IfMatchEnforced);
        Assert.True(result.PropFindDepth1Works);
        Assert.Equal(SyncMode.Central, result.DeterminedMode);
        Assert.Contains(log, line => line.Contains("etagSource=propfind"));
    }

    [Fact]
    public async Task Probe_NoETagAnywhere_IsCapabilityVerdictSharded()
    {
        // No ETag token on either channel: central unavailable
        // as a measured capability verdict, NOT a setup
        // failure; enumeration still rescues the sharded tier.
        var server = new FakeWebDavServer { OmitAllETags = true };
        var log = new List<string>();

        var result = await WebDavCapabilityProbe.RunAsync(
            server, Binding, diagnosticSink: log.Add);

        Assert.Null(result.SetupFailure);
        Assert.False(result.IfMatchEnforced);
        Assert.True(result.PropFindDepth1Works);
        Assert.Equal(SyncMode.Sharded, result.DeterminedMode);
        Assert.False(result.RequiresUserDecision);
        Assert.Contains(log, line => line.Contains("etagSource=none"));
    }

    [Fact]
    public async Task Probe_NoETagAndPropFindBroken_RequiresUserDecision()
    {
        var server = new FakeWebDavServer
        {
            OmitAllETags = true,
            PropFindBroken = true,
        };

        var result = await WebDavCapabilityProbe.RunAsync(server, Binding);

        Assert.Null(result.SetupFailure);
        Assert.False(result.IfMatchEnforced);
        Assert.False(result.PropFindDepth1Works);
        Assert.True(result.RequiresUserDecision);
        Assert.Null(result.DeterminedMode);
    }

    [Fact]
    public async Task CentralTransport_GetETagMissing_PropFindTokenAdvances()
    {
        // Engine side of the same server shape: manifest reads
        // carry no GET ETag, so the If-Match token must come
        // from PROPFIND getetag or the second commit dead-ends.
        var server = new FakeWebDavServer { OmitGetETag = true };
        await server.CreateCollectionAsync(SyncLayout.Root);
        var transport = new CentralManifestTransport(server);
        var syncKey = SyncKey();

        var committed1 = await transport.WriteAsync(
            SyncManifestCodec.Seal(Manifest(1, null), syncKey), null);
        Assert.NotNull(committed1.ETag);

        var committed2 = await transport.WriteAsync(
            SyncManifestCodec.Seal(
                Manifest(2, committed1.FileSha256Hex), syncKey),
            committed1);
        Assert.Equal(2, committed2.Manifest.ManifestRevision);

        var read = await transport.ReadAsync();
        Assert.NotNull(read!.ETag);
        Assert.Equal(committed2.FileSha256Hex, read.FileSha256Hex);
    }

    [Fact]
    public async Task ProbeResultStore_RoundTripsByBinding()
    {
        var store = new InMemoryProbeResultStore();
        var result = new WebDavProbeResult(
            Binding, true, true, true, true, true, null, DateTimeOffset.UtcNow);

        await store.SaveAsync(result);

        Assert.Equal(result, await store.LoadAsync(Binding));
        Assert.Null(await store.LoadAsync("other-binding"));
    }

    private static byte[] SyncKey() =>
        SyncKeyDerivation.DeriveSyncKey(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    private static SyncManifest Manifest(long revision, string? prevHash) => new()
    {
        LibraryId = "library-1",
        Mode = SyncMode.Central,
        KeyFingerprint = "fingerprint",
        ManifestRevision = revision,
        PrevManifestHash = prevHash,
    };

    [Fact]
    public async Task CentralTransport_WriteReadAndConditionalAdvance()
    {
        var server = new FakeWebDavServer();
        await server.CreateCollectionAsync(SyncLayout.Root);
        var transport = new CentralManifestTransport(server);
        var syncKey = SyncKey();

        Assert.Null(await transport.ReadAsync());

        var first = SyncManifestCodec.Seal(Manifest(1, null), syncKey);
        var committed1 = await transport.WriteAsync(first, predecessor: null);
        Assert.Equal(1, committed1.Manifest.ManifestRevision);

        var second = SyncManifestCodec.Seal(
            Manifest(2, committed1.FileSha256Hex), syncKey);
        var committed2 = await transport.WriteAsync(second, committed1);
        Assert.Equal(2, committed2.Manifest.ManifestRevision);

        var read = await transport.ReadAsync();
        Assert.NotNull(read);
        Assert.Equal(committed2.FileSha256Hex, read!.FileSha256Hex);
        Assert.True(SyncManifestCodec.VerifyHmac(read.Manifest, syncKey));
    }

    [Fact]
    public async Task CentralTransport_StalePredecessor_Maps412ToConflict()
    {
        var server = new FakeWebDavServer();
        await server.CreateCollectionAsync(SyncLayout.Root);
        var transport = new CentralManifestTransport(server);
        var syncKey = SyncKey();

        var committed1 = await transport.WriteAsync(
            SyncManifestCodec.Seal(Manifest(1, null), syncKey), null);
        var committed2 = await transport.WriteAsync(
            SyncManifestCodec.Seal(Manifest(2, committed1.FileSha256Hex), syncKey),
            committed1);

        // A second device still holding revision 1 tries to commit
        // its own revision 2: the server CAS rejects it.
        var rival = SyncManifestCodec.Seal(
            Manifest(2, committed1.FileSha256Hex) with { LibraryId = "library-1" },
            syncKey);
        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => transport.WriteAsync(rival, committed1));
        Assert.Equal(WebDavErrorKind.PreconditionFailed, ex.Kind);
        Assert.Equal(412, ex.StatusCode);
        _ = committed2;
    }

    [Fact]
    public async Task CentralTransport_ReadBackMismatch_StopsAsConditionalWriteIgnored()
    {
        var server = new FakeWebDavServer();
        await server.CreateCollectionAsync(SyncLayout.Root);
        var transport = new CentralManifestTransport(server);
        var syncKey = SyncKey();
        // Simulate a proxy/server that accepts the PUT but stores
        // something else: read-back hash will not match (S6②).
        server.AfterPut = path =>
        {
            if (path == SyncLayout.ManifestPath)
            {
                server.Corrupt(path, "tampered"u8.ToArray());
            }
        };

        var ex = await Assert.ThrowsAsync<WebDavSyncException>(() =>
            transport.WriteAsync(
                SyncManifestCodec.Seal(Manifest(1, null), syncKey), null));
        Assert.Equal(WebDavErrorKind.ConditionalWriteIgnored, ex.Kind);
    }

    [Fact]
    public async Task CentralTransport_LinkageGuards_FailBeforeSpendingRequests()
    {
        var server = new FakeWebDavServer();
        var transport = new CentralManifestTransport(server);
        var syncKey = SyncKey();
        var before = server.RequestCount;

        // Revision does not advance by one.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.WriteAsync(
                SyncManifestCodec.Seal(Manifest(3, "abc"), syncKey), null));
        // Unsealed manifest.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            transport.WriteAsync(Manifest(1, null), null));

        Assert.Equal(before, server.RequestCount);
    }

    [Fact]
    public async Task LibraryMarker_CreateOnly_SecondInitConflicts()
    {
        var server = new FakeWebDavServer();
        var transport = new CentralManifestTransport(server);
        var marker = new SyncLibraryMarker
        {
            LibraryId = "library-1",
            KeyFingerprint = "fp",
            Mode = SyncMode.Central,
        };

        Assert.Null(await transport.ReadLibraryMarkerAsync());
        await transport.WriteLibraryMarkerAsync(marker);
        var read = await transport.ReadLibraryMarkerAsync();
        Assert.Equal("library-1", read!.LibraryId);

        // S5: initialization is a create-only race; the loser
        // re-reads into the join decision.
        var ex = await Assert.ThrowsAsync<WebDavSyncException>(
            () => transport.WriteLibraryMarkerAsync(marker with { LibraryId = "library-2" }));
        Assert.Equal(WebDavErrorKind.PreconditionFailed, ex.Kind);
    }
}
