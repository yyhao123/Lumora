namespace Shiguang.App.Views;

/// <summary>
/// Desktop writing-first layout constants (沈清和 A 方案, user-approved
/// 2026-12-16): a 62px icon rail, a ~300px entry column so the list
/// shows 5–7 entries per screen, and a boxless 720px writing column
/// centred on a stage painted the same colour as the paper. The axaml
/// literals mirror these values (compiled bindings cannot read them
/// as widths); the code-behind applies them so a single edit here
/// moves every programmatic layout pass, and the structure tests pin
/// the rendered bounds to these numbers.
/// </summary>
public static class DesktopWritingLayout
{
    /// <summary>Left icon-rail width (A2).</summary>
    public const double RailWidth = 62;

    /// <summary>Directory tree column width (batch 1 workspace).</summary>
    public const double DirectoryTreeWidth = 228;

    /// <summary>AI-permission inspector column width (batch 1).</summary>
    public const double DirectoryInspectorWidth = 308;

    /// <summary>Middle entry-column width.</summary>
    public const double EntryListWidth = 320;

    /// <summary>Writing column max width (paper card + Vditor page inset).</summary>
    public const double PaperMaxWidth = 720;

    /// <summary>Entry title size on the paper (was 31, shouting over the body).</summary>
    public const double PaperTitleFontSize = 25;

    /// <summary>
    /// Merged title-bar + menu row height (沈清和 design 2026-12-16):
    /// brand, sidebar toggle, the 9 menus, the sync capsule and the
    /// drawn caption buttons share one 40px row on Windows, where
    /// the client area extends into the decorations with this as
    /// the title-bar height hint.
    /// </summary>
    public const double TitleBarHeight = 40;

    /// <summary>
    /// Width reserved at the title bar's right end for the system
    /// caption buttons (3 × 46px Windows standard) on the
    /// keep-system-chrome route; zero on other platforms, where
    /// the system decorations stay separate.
    /// </summary>
    public const double CaptionButtonsReserveWidth = 138;

    /// <summary>Below this window width the sync capsule collapses to dot + icon.</summary>
    public const double CapsuleCompactBelowWidth = 1000;

    /// <summary>Below this window width menu items tighten their padding 10 → 8.</summary>
    public const double MenuCompactBelowWidth = 900;

    public static bool IsCapsuleCompact(double windowWidth) =>
        windowWidth < CapsuleCompactBelowWidth;

    public static bool IsMenuCompact(double windowWidth) =>
        windowWidth < MenuCompactBelowWidth;
}
