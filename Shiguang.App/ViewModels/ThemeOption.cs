using FuX.Core.Aot.Localization;
using Shiguang.App.Theming;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One row of the settings theme selector (Phase 2 package F). The
/// display name is resolved through the localizer on every read; the
/// settings view-model rebuilds the option list on language changes
/// so bound labels refresh.
/// </summary>
public sealed class ThemeOption
{
    private readonly IFuXLocalizer _localizer;

    public ThemeOption(AppThemeChoice choice, IFuXLocalizer localizer)
    {
        Choice = choice;
        _localizer = localizer;
    }

    public AppThemeChoice Choice { get; }

    public string Display => _localizer.GetString($"Settings.Theme.{Choice}");
}
