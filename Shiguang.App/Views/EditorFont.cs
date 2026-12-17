using Avalonia.Media;
using Avalonia.Platform;

namespace Shiguang.App.Views;

/// <summary>
/// The editor writing font (2026-12-16, user decision): LXGW WenKai
/// （霞鹜文楷） subset bundled under Assets/Fonts, used by the diary
/// title and body on every surface — rich-text WebView, Vditor
/// WebView, native Markdown TextBox, preview and reading documents.
/// UI chrome (menus, lists, buttons, meta row) stays sans-serif.
///
/// The persisted setting value "Default" now resolves to WenKai, so
/// existing installs pick it up without a settings migration; picking
/// another family in settings still wins on every surface. Characters
/// outside the 8105-character subset fall back through the stack to
/// the platform CJK sans.
/// </summary>
public static class EditorFont
{
    public const string WenKaiFamilyName = "LXGW WenKai";

    private const string WenKaiCssStack =
        "\"LXGW WenKai\", \"Microsoft YaHei UI\", \"PingFang SC\", \"Noto Sans CJK SC\", sans-serif";

    private const string SansCssStack =
        "\"Segoe UI\", \"Microsoft YaHei UI\", \"PingFang SC\", \"Noto Sans CJK SC\", sans-serif";

    /// <summary>True when the setting value means the bundled WenKai.</summary>
    public static bool IsWenKai(string? selectedFontFamily)
        => selectedFontFamily is null or "" or "Default" or WenKaiFamilyName;

    /// <summary>CSS font-family stack for the WebView surfaces.</summary>
    public static string CssStack(string? selectedFontFamily)
        => IsWenKai(selectedFontFamily)
            ? WenKaiCssStack
            : selectedFontFamily == "Consolas"
                ? "\"Consolas\", \"Courier New\", monospace"
                : $"\"{selectedFontFamily}\", {SansCssStack}";

    private static readonly FontFamily WenKaiAvaloniaFamily =
        new(new Uri("avares://Shiguang.App/Assets/Fonts"), WenKaiFamilyName);

    /// <summary>
    /// Avalonia family for the native surfaces (title box, native
    /// Markdown source). Weight comes from the control's FontWeight:
    /// Regular 400 for body, Medium 500 for the title.
    /// </summary>
    public static FontFamily AvaloniaFamily(string? selectedFontFamily)
        => IsWenKai(selectedFontFamily)
            ? WenKaiAvaloniaFamily
            : new FontFamily(selectedFontFamily!);

    private static string? _fontFaceCss;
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
                new Uri("avares://Shiguang.App/Assets/Fonts/LXGWWenKai-Regular.woff2"));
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
    /// The @font-face rule carrying the subset WOFF2 as a data URI,
    /// for pages loaded as inline strings (Android WebViews, preview
    /// and reading documents). The Windows Vditor page loads from
    /// disk and references the copied file instead. Empty when the
    /// asset cannot be read — the stack then falls back to system
    /// fonts instead of breaking the page.
    /// </summary>
    public static string FontFaceCss()
    {
        if (_fontFaceCss is not null)
        {
            return _fontFaceCss;
        }

        var dataUri = FontFaceDataUri();
        _fontFaceCss = dataUri.Length == 0
            ? string.Empty
            : "@font-face { font-family: \"LXGW WenKai\"; font-weight: 400; " +
              $"src: url({dataUri}) format(\"woff2\"); }}";

        return _fontFaceCss;
    }
}
