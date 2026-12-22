using System.Net;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Updates;

namespace Shiguang.Tests;

/// <summary>
/// Daily update check (user-approved 2026-12-21): once per local day,
/// request carries only platform + current version, off = zero
/// requests, failures stay silent and unmarked, only a strictly
/// newer release surfaces, and its prompt claims one slot per day.
/// </summary>
public sealed class UpdateCheckTests
{
    private sealed class FakeSettings : ISettingsService
    {
        public Dictionary<string, object> Values { get; } = [];

        public event EventHandler<string>? SettingsChanged;

        public Task<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default) =>
            Task.FromResult(Values.TryGetValue(key, out var value) ? (T)value : defaultValue);

        public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
        {
            Values[key] = value!;
            SettingsChanged?.Invoke(this, key);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeVersion(string version) : IAppVersionService
    {
        public string DisplayVersion => version;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
    };

    private static UpdateCheckService Create(
        FakeSettings settings, StubHandler handler, string current = "1.0.82") =>
        new(settings, new FakeVersion(current), handler,
            today: () => new DateOnly(2026, 12, 21), platform: "android");

    [Fact]
    public async Task NewerRelease_SurfacesAndMarksDay_SecondCheckSameDayMakesNoRequest()
    {
        var settings = new FakeSettings();
        var handler = new StubHandler(_ => Json(
            """{"version":"1.0.83","downloadUrl":"/api/releases/7/download"}"""));
        var service = Create(settings, handler);

        var update = await service.CheckAsync();
        Assert.NotNull(update);
        Assert.Equal("1.0.83", update.Version);
        Assert.Equal("https://20250128.top/api/releases/7/download", update.DownloadUrl);
        Assert.Single(handler.Urls);
        Assert.Contains("app=shiguang&platform=android&current=1.0.82", handler.Urls[0]);

        var again = await service.CheckAsync();
        Assert.Equal("1.0.83", again?.Version);
        Assert.Single(handler.Urls);
    }

    [Fact]
    public async Task FourSegmentVersion_ReportedAsIs_AndNewerFourSegmentSurfaces()
    {
        // Formal line is four-segment everywhere (user decision
        // 2026-12-21): current reports 1.0.0.0 verbatim and a
        // 1.0.0.1 release counts as newer.
        var settings = new FakeSettings();
        var handler = new StubHandler(_ => Json(
            """{"version":"1.0.0.1","downloadUrl":"/api/releases/8/download"}"""));
        var service = Create(settings, handler, current: "1.0.0.0");

        var update = await service.CheckAsync();
        Assert.NotNull(update);
        Assert.Equal("1.0.0.1", update.Version);
        Assert.Contains("app=shiguang&platform=android&current=1.0.0.0", handler.Urls[0]);
    }

    [Fact]
    public async Task Disabled_MakesZeroRequests()
    {
        var settings = new FakeSettings();
        settings.Values[SettingKeys.UpdateCheckEnabled] = false;
        var handler = new StubHandler(_ => Json("""{"version":"9.9.9"}"""));

        Assert.Null(await Create(settings, handler).CheckAsync());
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task NotFound_MarksDayAndShowsNothing()
    {
        var settings = new FakeSettings();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var service = Create(settings, handler);

        Assert.Null(await service.CheckAsync());
        Assert.Null(await service.CheckAsync());
        Assert.Single(handler.Urls);
        Assert.Equal("2026-12-21", settings.Values[SettingKeys.UpdateCheckLastDate]);
    }

    [Fact]
    public async Task NetworkFailure_StaysSilentAndUnmarked()
    {
        var settings = new FakeSettings();
        var handler = new StubHandler(_ => throw new HttpRequestException("offline"));

        Assert.Null(await Create(settings, handler).CheckAsync());
        Assert.False(settings.Values.ContainsKey(SettingKeys.UpdateCheckLastDate));
    }

    [Fact]
    public async Task SameOrOlderVersion_ShowsNothing()
    {
        var settings = new FakeSettings();
        var handler = new StubHandler(_ => Json("""{"version":"1.0.82","downloadUrl":"/x"}"""));

        Assert.Null(await Create(settings, handler).CheckAsync());
    }


    [Fact]
    public async Task Notes_AreParsedCachedAndPromptClaimsOncePerDay()
    {
        var settings = new FakeSettings();
        var handler = new StubHandler(_ => Json(
            """{"version":"1.1.0","downloadUrl":"/x","notes":["修复同步","新增弹窗"]}"""));
        var service = Create(settings, handler);

        var update = await service.CheckAsync();
        Assert.Equal("修复同步\n新增弹窗", update?.Notes);
        Assert.Equal("修复同步\n新增弹窗",
            (await service.GetCachedUpdateAsync())?.Notes);

        Assert.True(await service.TryClaimPromptAsync());
        Assert.False(await service.TryClaimPromptAsync());
        Assert.Equal("2026-12-21", settings.Values[SettingKeys.UpdatePromptLastDate]);
    }

    [Theory]
    [InlineData("""{"version":"1.1.0","releaseNotes":"第一行\n第二行"}""", "第一行\n第二行")]
    [InlineData("""{"version":"1.1.0","changelog":"单行说明"}""", "单行说明")]
    [InlineData("""{"version":"1.1.0"}""", null)]
    [InlineData("""{"version":"1.1.0","notes":"  "}""", null)]
    public void ParseLatest_NotesOnlyWhenBackendSuppliesThem(
        string json, string? expected) =>
        Assert.Equal(expected,
            UpdateCheckService.ParseLatest(json, "1.0.82")?.Notes);

    [Theory]
    [InlineData("1.0.0.1", "1.0.0.0", true)]
    [InlineData("1.0.0.0", "1.0.0.0", false)]
    [InlineData("1.0.0.0", "1.0.0.1", false)]
    [InlineData("1.0.1.0", "1.0.0.9", true)]
    [InlineData("1.0.83", "1.0.82", true)]
    [InlineData("1.1.0", "1.0.99", true)]
    [InlineData("1.0.82", "1.0.82", false)]
    [InlineData("1.0.81", "1.0.82", false)]
    [InlineData("garbage", "1.0.82", false)]
    [InlineData("v2.0", "1.9.9", true)]
    public void IsNewer_ComparesNumerically(string candidate, string current, bool expected) =>
        Assert.Equal(expected, UpdateCheckService.IsNewer(candidate, current));
}
