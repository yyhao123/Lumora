using Shiguang.App.Bootstrap;

namespace Shiguang.Tests;

/// <summary>
/// Review item #2: a mobile platform that ends up with the shared
/// default share/export implementations must surface a visible warning
/// instead of degrading silently; desktop defaults are by design.
/// </summary>
public sealed class PlatformCapabilityCheckerTests
{
    [Fact]
    public void Mobile_WithBothDefaults_ReportsBothWarnings()
    {
        var warnings = PlatformCapabilityChecker.Evaluate(
            isMobilePlatform: true,
            shareIsDefaultImplementation: true,
            exportIsDefaultImplementation: true);

        Assert.Equal(
            [PlatformCapabilityChecker.ShareUnavailableWarning, PlatformCapabilityChecker.ExportFallbackWarning],
            warnings);
    }

    [Fact]
    public void Mobile_WithRealImplementations_ReportsNothing()
    {
        var warnings = PlatformCapabilityChecker.Evaluate(
            isMobilePlatform: true,
            shareIsDefaultImplementation: false,
            exportIsDefaultImplementation: false);

        Assert.Empty(warnings);
    }

    [Fact]
    public void Mobile_WithOnlyShareMissing_ReportsOnlyShare()
    {
        var warnings = PlatformCapabilityChecker.Evaluate(
            isMobilePlatform: true,
            shareIsDefaultImplementation: true,
            exportIsDefaultImplementation: false);

        Assert.Equal([PlatformCapabilityChecker.ShareUnavailableWarning], warnings);
    }

    [Fact]
    public void Desktop_WithDefaults_ReportsNothing()
    {
        var warnings = PlatformCapabilityChecker.Evaluate(
            isMobilePlatform: false,
            shareIsDefaultImplementation: true,
            exportIsDefaultImplementation: true);

        Assert.Empty(warnings);
    }

    [Fact]
    public void Status_SummaryJoinsWarnings()
    {
        var status = new PlatformCapabilityStatus(["甲", "乙"]);

        Assert.True(status.HasWarnings);
        Assert.Equal("甲；乙", status.Summary);
        Assert.False(new PlatformCapabilityStatus([]).HasWarnings);
    }
}
