using Avalonia.Media;
using Avalonia.Platform;

namespace Shiguang.App.Views;

/// <summary>
/// The editor writing font (2026-12-16, user decision): LXGW WenKai
/// （霞鹜文楷） subset bundled under Assets/Fonts, used by the diary
/// title and body on every surface — rich-text WebView, Vditor
/// WebView, native Markdown TextBox, preview and reading documents.
/// UI chrome (menus, lists, buttons, meta row) uses the bundled
/// Noto Sans SC subset (see <see cref="UiFont"/>).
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
        "\"LXGW WenKai\", \"Noto Sans SC\", \"Microsoft YaHei UI\", \"PingFang SC\", \"Noto Sans CJK SC\", sans-serif";

    private const string SansCssStack = UiFont.CssStack;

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

    // The single-string uri#family form is required: the two-argument
    // FontFamily(Uri, name) form does not resolve the bundled subset
    // and silently falls back to the UI font (user report 2026-12-17,
    // title placeholder rendered in Noto Sans SC). Same form as the
    // TitleBox XAML FontFamily, which resolved correctly.
    private static readonly FontFamily WenKaiAvaloniaFamily =
        new($"avares://Shiguang.App/Assets/Fonts#{WenKaiFamilyName}");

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
    /// The copied subset WOFF2 next to the executable on Windows
    /// (Shiguang.Desktop copies it to Assets/Fonts). Windows pages
    /// must reference this file instead of inlining a data URI:
    /// WebView2 caps NavigateToString at 2 MiB and the base64 font
    /// alone is ~2.5 MB (2026-12-16 desktop crash).
    /// </summary>
    public static Uri WindowsFontFileUri { get; } = new(Path.Combine(
        AppContext.BaseDirectory, "Assets", "Fonts", "LXGWWenKai-Regular.woff2"));

    /// <summary>
    /// The @font-face rule for generated documents (Markdown preview,
    /// reading view). On Windows it references the copied WOFF2 by
    /// file URI so the NavigateToString payload stays far below
    /// WebView2's 2 MiB limit; elsewhere it carries the subset as a
    /// data URI. Empty when the asset cannot be read — the stack
    /// then falls back to system fonts instead of breaking the page.
    /// The editor shells do not use this: their pages on disk
    /// reference the font by relative path (see EditorShell /
    /// VditorShell), and their inline forms swap in
    /// <see cref="FontFaceDataUri"/> directly.
    /// </summary>
    public static string FontFaceCss() => FontFaceCss(OperatingSystem.IsWindows());

    /// <summary>Platform-explicit form, so tests can pin both shapes on any OS.</summary>
    public static string FontFaceCss(bool useWindowsFileFont)
    {
        if (useWindowsFileFont)
        {
            return "@font-face { font-family: \"LXGW WenKai\"; font-weight: 400; " +
                   $"src: url(\"{WindowsFontFileUri.AbsoluteUri}\") format(\"woff2\"); }}";
        }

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
