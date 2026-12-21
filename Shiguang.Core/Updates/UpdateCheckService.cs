using System.Net;
using System.Text.Json;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.Core.Updates;

/// <summary>A newer published release than the running build.</summary>
public sealed record UpdateInfo(string Version, string DownloadUrl);

public interface IUpdateCheckService
{
    /// <summary>
    /// Checks at most once per local day (unless forced). Returns the
    /// newer release when one is known — including the cached result
    /// of today's earlier check — and null when up to date, disabled,
    /// unsupported on this platform, or the check failed. Never throws.
    /// </summary>
    Task<UpdateInfo?> CheckAsync(bool force = false, CancellationToken cancellationToken = default);

    /// <summary>The cached newer release from the last successful check, if any.</summary>
    Task<UpdateInfo?> GetCachedUpdateAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Daily update check against the official release API
/// (user-approved 2026-12-21). The request carries only the platform
/// and the current version — the server aggregates check counts by
/// date + platform + version and stores no device identifier, no IP,
/// no account (there is no account system), and nothing from the
/// diary. The About page switch turns it off completely: disabled
/// means zero requests. No popup, no auto-download: a newer release
/// only surfaces as a quiet row on the About page.
/// </summary>
public sealed class UpdateCheckService : IUpdateCheckService
{
    public const string ApiBaseUrl = "https://20250128.top";

    private readonly ISettingsService _settings;
    private readonly IAppVersionService _version;
    private readonly HttpClient _http;
    private readonly Func<DateOnly> _today;
    private readonly string? _platform;

    public UpdateCheckService(
        ISettingsService settings,
        IAppVersionService version,
        HttpMessageHandler? handler = null,
        Func<DateOnly>? today = null,
        string? platform = null)
    {
        _settings = settings;
        _version = version;
        _http = handler is null
            ? new HttpClient()
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(15);
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
        _platform = platform ?? ResolvePlatform();
    }

    /// <summary>
    /// Release-API platform name for this OS, or null where no release
    /// channel exists yet (macOS/iOS): those builds make no request.
    /// </summary>
    public static string? ResolvePlatform()
    {
        if (OperatingSystem.IsAndroid())
        {
            return "android";
        }

        if (OperatingSystem.IsWindows())
        {
            return "windows-x64";
        }

        return null;
    }

    public async Task<UpdateInfo?> CheckAsync(
        bool force = false, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_platform is null)
            {
                return null;
            }

            var enabled = await _settings.GetAsync(
                SettingKeys.UpdateCheckEnabled, SettingKeys.DefaultUpdateCheckEnabled, cancellationToken);
            if (!enabled)
            {
                return null;
            }

            var today = _today().ToString("yyyy-MM-dd");
            if (!force)
            {
                var last = await _settings.GetAsync(
                    SettingKeys.UpdateCheckLastDate, string.Empty, cancellationToken);
                if (last == today)
                {
                    return await GetCachedUpdateAsync(cancellationToken);
                }
            }

            var current = _version.DisplayVersion.Trim();
            var url = $"{ApiBaseUrl}/api/releases/latest?app=shiguang"
                + $"&platform={Uri.EscapeDataString(_platform)}"
                + $"&current={Uri.EscapeDataString(current)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd($"Shiguang/{current}");
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Nothing published yet: the check still counted
                // server-side, and there is no update to show.
                await MarkCheckedAsync(today, null, cancellationToken);
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                return await GetCachedUpdateAsync(cancellationToken);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var update = ParseLatest(body, current);
            await MarkCheckedAsync(today, update, cancellationToken);
            return update;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Offline / DNS / TLS / malformed body: stay silent and
            // retry on a later launch (the day is not marked).
            return null;
        }
    }

    public async Task<UpdateInfo?> GetCachedUpdateAsync(CancellationToken cancellationToken = default)
    {
        var version = await _settings.GetAsync(
            SettingKeys.UpdateAvailableVersion, string.Empty, cancellationToken);
        var url = await _settings.GetAsync(
            SettingKeys.UpdateAvailableUrl, string.Empty, cancellationToken);
        return string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url)
            ? null
            : new UpdateInfo(version, url);
    }

    private async Task MarkCheckedAsync(
        string today, UpdateInfo? update, CancellationToken cancellationToken)
    {
        await _settings.SetAsync(SettingKeys.UpdateCheckLastDate, today, cancellationToken);
        await _settings.SetAsync(
            SettingKeys.UpdateAvailableVersion, update?.Version ?? string.Empty, cancellationToken);
        await _settings.SetAsync(
            SettingKeys.UpdateAvailableUrl, update?.DownloadUrl ?? string.Empty, cancellationToken);
    }

    /// <summary>
    /// Parses the release DTO by hand (no reflection JSON — trimming).
    /// Returns the update only when strictly newer than current.
    /// </summary>
    public static UpdateInfo? ParseLatest(string json, string currentVersion)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("version", out var versionElement)
            || versionElement.GetString() is not { } version
            || !IsNewer(version, currentVersion))
        {
            return null;
        }

        var downloadUrl = root.TryGetProperty("downloadUrl", out var urlElement)
            ? urlElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            downloadUrl = "https://shiguang.20250128.top/download";
        }
        else if (downloadUrl.StartsWith('/'))
        {
            downloadUrl = ApiBaseUrl + downloadUrl;
        }

        return new UpdateInfo(version.Trim(), downloadUrl);
    }

    /// <summary>Numeric dotted-version compare; unparseable = not newer.</summary>
    public static bool IsNewer(string candidate, string current)
    {
        var candidateParts = ParseParts(candidate);
        var currentParts = ParseParts(current);
        if (candidateParts is null || currentParts is null)
        {
            return false;
        }

        for (var i = 0; i < Math.Max(candidateParts.Length, currentParts.Length); i++)
        {
            var c = i < candidateParts.Length ? candidateParts[i] : 0;
            var k = i < currentParts.Length ? currentParts[i] : 0;
            if (c != k)
            {
                return c > k;
            }
        }

        return false;
    }

    private static int[]? ParseParts(string version)
    {
        var core = version.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        var pieces = core.Split('.');
        if (pieces.Length is 0 or > 4)
        {
            return null;
        }

        var parts = new int[pieces.Length];
        for (var i = 0; i < pieces.Length; i++)
        {
            if (!int.TryParse(pieces[i], out parts[i]) || parts[i] < 0)
            {
                return null;
            }
        }

        return parts;
    }
}
