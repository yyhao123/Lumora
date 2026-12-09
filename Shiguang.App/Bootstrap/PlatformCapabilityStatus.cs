namespace Shiguang.App.Bootstrap;

/// <summary>
/// Records platform capabilities that silently degraded to a shared
/// default implementation at startup (architecture review item #2).
/// Populated once by <see cref="AppBootstrapper"/> and surfaced by the
/// shells through their status text, so a missing platform registration
/// is never again a silent no-op — the failure mode behind the v6
/// "picked image does nothing" incident.
/// </summary>
public sealed class PlatformCapabilityStatus
{
    public PlatformCapabilityStatus(IReadOnlyList<string> warnings)
    {
        Warnings = warnings;
    }

    public IReadOnlyList<string> Warnings { get; }

    public bool HasWarnings => Warnings.Count > 0;

    /// <summary>All warnings as one user-visible sentence.</summary>
    public string Summary => string.Join("；", Warnings);
}

/// <summary>
/// Pure evaluation behind <see cref="PlatformCapabilityStatus"/>: given
/// what the bootstrapper knows at registration time, decide which
/// degradations are worth surfacing. A degradation only counts on
/// single-view mobile platforms (Android / iOS) — on desktop the shared
/// defaults are the intended implementations, not a fallback.
/// </summary>
public static class PlatformCapabilityChecker
{
    public const string ShareUnavailableWarning = "Mobile.Status.ShareUnavailable";

    public const string ExportFallbackWarning = "Mobile.Status.ExportFallback";

    public static IReadOnlyList<string> Evaluate(
        bool isMobilePlatform,
        bool shareIsDefaultImplementation,
        bool exportIsDefaultImplementation)
    {
        if (!isMobilePlatform)
        {
            return [];
        }

        var warnings = new List<string>();
        if (shareIsDefaultImplementation)
        {
            warnings.Add(ShareUnavailableWarning);
        }

        if (exportIsDefaultImplementation)
        {
            warnings.Add(ExportFallbackWarning);
        }

        return warnings;
    }
}
