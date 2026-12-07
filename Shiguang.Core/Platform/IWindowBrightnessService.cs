namespace Shiguang.Core.Platform;

/// <summary>
/// Window-level brightness override for the reading page (design
/// §6.4). Android can dim/brighten its own window below/above the
/// system level; desktop has no window-level brightness control, so
/// there the shared default reports
/// <see cref="SupportsWindowBrightness"/> = false and a permanent
/// follow-system state — the panel's slider is greyed there by the
/// same rule the visual spec applies to the follow state, not by a
/// special case. Best-effort: never throws.
/// </summary>
public interface IWindowBrightnessService
{
    /// <summary>True when this platform can override the window brightness.</summary>
    bool SupportsWindowBrightness { get; }

    /// <summary>True while no override is in place and the window follows the system brightness.</summary>
    bool IsFollowingSystem { get; }

    /// <summary>
    /// Sets the window brightness override (0..1), or clears it back
    /// to following the system when <paramref name="brightness"/> is
    /// null.
    /// </summary>
    void SetBrightness(double? brightness);
}
