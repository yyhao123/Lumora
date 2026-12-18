using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;

namespace Shiguang.App.Views;

/// <summary>
/// The UI chrome font (2026-12-17, user decision): Noto Sans SC
/// （思源黑体） subset bundled under Assets/Fonts, used by menus,
/// lists, buttons, meta rows and settings on both shells. The diary
/// title/body keep LXGW WenKai (see <see cref="EditorFont"/>); the
/// previous UI face was the platform default (Microsoft YaHei on
/// Windows, Roboto/Noto fallback on Android), which the user found
/// dated and inconsistent across platforms.
///
/// Wiring: both heads call <see cref="WithShiguangUiFont"/> instead
/// of WithInterFont, which points Avalonia's default family at the
/// bundled subset, so every control that does not set FontFamily
/// explicitly (menus and popups included) renders in Noto Sans SC.
/// Weight comes from the control's FontWeight: Regular 400 normal,
/// Medium 500 for semibold-ish UI text. Characters outside the
/// 8105-character subset fall back through the font manager to the
/// platform CJK sans.
/// </summary>
public static class UiFont
{
    public const string FamilyName = "Noto Sans SC";

    /// <summary>CSS font-family stack for WebView UI chrome.</summary>
    public const string CssStack =
        "\"Noto Sans SC\", \"Microsoft YaHei UI\", \"PingFang SC\", \"Noto Sans CJK SC\", sans-serif";

    /// <summary>
    /// Avalonia family for explicit UI text. The uri-qualified form
    /// resolves the bundled subset; a bare name would only match a
    /// system-installed copy.
    /// </summary>
    // Single-string uri#family form: the two-argument
    // FontFamily(Uri, name) form does not resolve bundled subsets
    // (see EditorFont.WenKaiAvaloniaFamily).
    public static FontFamily AvaloniaFamily { get; } =
        new($"avares://Shiguang.App/Assets/Fonts#{FamilyName}");

    /// <summary>
    /// Points Avalonia's default font family at the bundled Noto
    /// Sans SC subset. Replaces WithInterFont in both heads: Inter
    /// has no CJK glyphs, so Chinese UI text previously fell back
    /// to whatever the platform chose.
    /// </summary>
    public static AppBuilder WithShiguangUiFont(this AppBuilder builder)
        => builder.With(new FontManagerOptions
        {
            DefaultFamilyName = "avares://Shiguang.App/Assets/Fonts#Noto Sans SC",
            FontFallbacks =
            [
                new FontFallback { FontFamily = AvaloniaFamily },
                new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI") },
                new FontFallback { FontFamily = new FontFamily("PingFang SC") },
                new FontFallback { FontFamily = new FontFamily("Noto Sans CJK SC") },
            ],
        });

    private static string? _fontFaceDataUri;

    /// <summary>The subset WOFF2 as a data URI (empty on read failure).</summary>
    public static string FontFaceDataUri()
    {
        if (_fontFaceDataUri is not null)
        {
            return _fontFaceDataUri;
        }

        try
        {
            using var stream = AssetLoader.Open(
                new Uri("avares://Shiguang.App/Assets/Fonts/NotoSansSC-Regular.woff2"));
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            _fontFaceDataUri =
                "data:font/woff2;base64," + Convert.ToBase64String(memory.ToArray());
        }
        catch (Exception)
        {
            _fontFaceDataUri = string.Empty;
        }

        return _fontFaceDataUri;
    }

    /// <summary>
    /// The copied subset WOFF2 next to the executable on Windows
    /// (Shiguang.Desktop copies it to Assets/Fonts). Windows pages
    /// must reference this file instead of inlining a data URI:
    /// WebView2 caps NavigateToString at 2 MiB.
    /// </summary>
    public static Uri WindowsFontFileUri { get; } = new(Path.Combine(
        AppContext.BaseDirectory, "Assets", "Fonts", "NotoSansSC-Regular.woff2"));

    /// <summary>
    /// The @font-face rule for generated documents and WebView UI
    /// chrome. On Windows it references the copied WOFF2 by file
    /// URI; elsewhere it carries the subset as a data URI. Empty
    /// when the asset cannot be read.
    /// </summary>
    public static string FontFaceCss() => FontFaceCss(OperatingSystem.IsWindows());

    /// <summary>Platform-explicit form, so tests can pin both shapes on any OS.</summary>
    public static string FontFaceCss(bool useWindowsFileFont)
    {
        if (useWindowsFileFont)
        {
            return "@font-face { font-family: \"Noto Sans SC\"; font-weight: 400; " +
                   $"src: url(\"{WindowsFontFileUri.AbsoluteUri}\") format(\"woff2\"); }}";
        }

        var dataUri = FontFaceDataUri();
        return dataUri.Length == 0
            ? string.Empty
            : "@font-face { font-family: \"Noto Sans SC\"; font-weight: 400; " +
              $"src: url({dataUri}) format(\"woff2\"); }}";
    }
}
