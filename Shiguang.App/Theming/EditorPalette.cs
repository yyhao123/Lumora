namespace Shiguang.App.Theming;

/// <summary>
/// The color tokens the WebView editor and the HTML preview / reading
/// documents need, per app theme (Phase 2 package F). The native UI
/// reads the same values from the App.axaml theme dictionaries; this
/// record is the bridge-side mirror for content that lives inside a
/// WebView, where XAML resources cannot reach. A unit test keeps the
/// two tables in sync. All values are CSS hex colors.
/// </summary>
/// <param name="Background">Editor / document page background.</param>
/// <param name="Foreground">Body text.</param>
/// <param name="Muted">Secondary text (quotes, captions).</param>
/// <param name="Accent">Caret, quote rule, focus rings.</param>
/// <param name="CodeBackground">Code block background.</param>
/// <param name="CodeBorder">Code block border.</param>
/// <param name="Divider">Horizontal rule color.</param>
public sealed record EditorPalette(
    string Background,
    string Foreground,
    string Muted,
    string Accent,
    string CodeBackground,
    string CodeBorder,
    string Divider)
{
    /// <summary>The shipped dark + amber定版 — unchanged values.</summary>
    public static readonly EditorPalette Dark = new(
        Background: "#2F3335",
        Foreground: "#E7EBEF",
        Muted: "#D9DDE0",
        Accent: "#F59E0B",
        CodeBackground: "#202325",
        CodeBorder: "#171A1C",
        Divider: "#50565A");

    /// <summary>
    /// Light, derived from the dark system by role: warm paper
    /// surfaces, near-black warm text, and the same amber deepened one
    /// step (#D97706) so it keeps contrast on white.
    /// </summary>
    public static readonly EditorPalette Light = new(
        Background: "#FFFFFF",
        Foreground: "#26282B",
        Muted: "#5C6066",
        Accent: "#D97706",
        CodeBackground: "#F1EEE7",
        CodeBorder: "#DDD6C6",
        Divider: "#C9C2B2");

    /// <summary>
    /// Eye-care, derived on the beige paper axis of the reader's
    /// eye-care theme (#F0E3C0 family): warm paper background, brown
    /// ink, amber deepened to #B45309 for contrast on beige.
    /// </summary>
    public static readonly EditorPalette EyeCare = new(
        Background: "#F3EAD0",
        Foreground: "#38301F",
        Muted: "#6E6350",
        Accent: "#B45309",
        CodeBackground: "#EADFC0",
        CodeBorder: "#D8C99E",
        Divider: "#CBBB92");

    /// <summary>
    /// 藏青 navy: editor stage #1C2433, amber unchanged #F59E0B.
    /// </summary>
    public static readonly EditorPalette Navy = new(
        Background: "#1C2433",
        Foreground: "#E8EDF5",
        Muted: "#C3CEDD",
        Accent: "#F59E0B",
        CodeBackground: "#141A24",
        CodeBorder: "#0F131A",
        Divider: "#3A465C");
}
