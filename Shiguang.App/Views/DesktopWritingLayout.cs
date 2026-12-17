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

    /// <summary>Middle entry-column width.</summary>
    public const double EntryListWidth = 300;

    /// <summary>Writing column max width (paper card + Vditor page inset).</summary>
    public const double PaperMaxWidth = 720;

    /// <summary>Entry title size on the paper (was 31, shouting over the body).</summary>
    public const double PaperTitleFontSize = 25;
}
