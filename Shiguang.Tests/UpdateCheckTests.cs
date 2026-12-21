using System.Net;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;
using Shiguang.Core.Updates;

namespace Shiguang.Tests;

/// <summary>
/// Daily update check (user-approved 2026-12-21): once per local day,
/// request carries only platform + current version, off = zero
/// requests, failures stay silent and unmarked, only a strictly
/// newer release surfaces.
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

    [Theory]
    [InlineData("1.0.83", "1.0.82", true)]
    [InlineData("1.1.0", "1.0.99", true)]
    [InlineData("1.0.82", "1.0.82", false)]
    [InlineData("1.0.81", "1.0.82", false)]
    [InlineData("garbage", "1.0.82", false)]
    [InlineData("v2.0", "1.9.9", true)]
    public void IsNewer_ComparesNumerically(string candidate, string current, bool expected) =>
        Assert.Equal(expected, UpdateCheckService.IsNewer(candidate, current));
}
