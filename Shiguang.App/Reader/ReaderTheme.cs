using Avalonia.Media;
using FuX.Core.Aot.Localization;

namespace Shiguang.App.Reader;

/// <summary>
/// One reading theme's token set (visual spec §1.1, FINAL values by
/// the design review — these replace the spike placeholders; the
/// palette is a token swap away if the spec is ever revised, nothing
/// else in B2 hard-codes a reading color).
/// </summary>
public sealed record ReaderThemeTokens(
    IBrush Paper,
    IBrush Ink,
    IBrush InkSecondary,
    IBrush PlaceholderInk,
    IBrush DividerOnPaper,
    IBrush AccentOnPaper,
    IBrush Selection);

/// <summary>
/// The three reading themes (day / night / eye-care) plus the
/// always-dark menu token block (visual spec §1.1: menus never follow
/// the reading theme — the product consensus for reading apps, and it
/// keeps the menu's contrast math fixed at one audited set).
/// </summary>
public static class ReaderTheme
{
    public const string DayId = "day";
    public const string NightId = "night";
    public const string EyeCareId = "eyecare";

    public static readonly ReaderThemeTokens Day = new(
        Paper: new SolidColorBrush(Color.Parse("#F7F3EA")),
        Ink: new SolidColorBrush(Color.Parse("#2B251B")),
        InkSecondary: new SolidColorBrush(Color.Parse("#6E6350")),
        PlaceholderInk: new SolidColorBrush(Color.Parse("#77684C")),
        DividerOnPaper: new SolidColorBrush(Color.Parse("#DDD3BE")),
        AccentOnPaper: new SolidColorBrush(Color.Parse("#B45309")),
        // Selection (B4): a light amber wash. Ink on it 9.12:1 (the
        // text stays fully legible), against the paper 1.50:1 (the
        // span is unmistakable). Handles reuse AccentOnPaper (4.53:1
        // on this paper).
        Selection: new SolidColorBrush(Color.Parse("#EFC26E")));

    public static readonly ReaderThemeTokens Night = new(
        Paper: new SolidColorBrush(Color.Parse("#242528")),
        Ink: new SolidColorBrush(Color.Parse("#C9CDD1")),
        InkSecondary: new SolidColorBrush(Color.Parse("#9298A0")),
        PlaceholderInk: new SolidColorBrush(Color.Parse("#8B929B")),
        DividerOnPaper: new SolidColorBrush(Color.Parse("#3A3D40")),
        AccentOnPaper: new SolidColorBrush(Color.Parse("#F59E0B")),
        // Selection (B4): a deep amber the light ink still reads on
        // (4.80:1), standing 2.00:1 off the dark paper.
        Selection: new SolidColorBrush(Color.Parse("#655110")));

    public static readonly ReaderThemeTokens EyeCare = new(
        Paper: new SolidColorBrush(Color.Parse("#F0E3C0")),
        Ink: new SolidColorBrush(Color.Parse("#3B3122")),
        InkSecondary: new SolidColorBrush(Color.Parse("#6B5D35")),
        PlaceholderInk: new SolidColorBrush(Color.Parse("#6E5B31")),
        DividerOnPaper: new SolidColorBrush(Color.Parse("#DCC998")),
        AccentOnPaper: new SolidColorBrush(Color.Parse("#8A5603")),
        // Selection (B4): ink on it 6.75:1, against the paper 1.48:1.
        Selection: new SolidColorBrush(Color.Parse("#DFB855")));

    public static ReaderThemeTokens Tokens(string themeId) => themeId switch
    {
        NightId => Night,
        EyeCareId => EyeCare,
        _ => Day,
    };

    public static string DisplayName(string themeId) => themeId switch
    {
        NightId => LocalizationService.Instance.GetString("Reader.Menu.Night"),
        EyeCareId => LocalizationService.Instance.GetString("Settings.Theme.EyeCare"),
        _ => LocalizationService.Instance.GetString("Reader.Theme.Day"),
    };

    // ---- Menu tokens (always dark, all themes; visual spec §1.1) ----

    public static readonly IBrush MenuSurface = new SolidColorBrush(Color.Parse("#26282B"));
    public static readonly IBrush MenuInk = new SolidColorBrush(Color.Parse("#E6E8EA"));
    public static readonly IBrush MenuInkSecondary = new SolidColorBrush(Color.Parse("#9BA1A5"));
    public static readonly IBrush MenuDivider = new SolidColorBrush(Color.Parse("#45494C"));
    public static readonly IBrush MenuScrim = new SolidColorBrush(Color.Parse("#66000000"));
    public static readonly IBrush MenuAccent = new SolidColorBrush(Color.Parse("#F59E0B"));
    public static readonly IBrush MenuOnAccent = new SolidColorBrush(Color.Parse("#26221C"));
    public static readonly IBrush MenuControlBase = new SolidColorBrush(Color.Parse("#3A3F42"));
    public static readonly IBrush MenuDanger = new SolidColorBrush(Color.Parse("#F87171"));
    public static readonly IBrush MenuSwatchBaselineStroke = new SolidColorBrush(Color.Parse("#14FFFFFF"));

    /// <summary>The catalogue page's current-chapter bar and the swatch ring reuse the amber accent.</summary>
    public static readonly IBrush AccentAmber = new SolidColorBrush(Color.Parse("#F59E0B"));
}
