namespace Shiguang.App.Views;

/// <summary>
/// Windows navigates to the bundled page because WebView2 limits
/// NavigateToString to 2 MiB. Other platforms inline the same assets
/// from manifest resources for their existing string navigation.
/// </summary>
public static class VditorShell
{
    private static readonly string[] ScriptFiles =
    [
        "zh_CN.js", "lute.min.js", "ant.js", "index.min.js", "vditor-init.js",
    ];

    private const string ThemeLink =
        """<link id="vditorContentTheme" rel="stylesheet" href="shiguang-vditor-assets/dist/css/content-theme/dark.css" />""";

    private static string? _cachedPage;

    internal static Uri WindowsPageUri { get; } =
        new(Path.Combine(AppContext.BaseDirectory, "Assets", "Editor", "Vditor", "vditor.html"));

    /// <summary>The complete page HTML with every asset inlined.</summary>
    public static string LoadPageHtml()
    {
        if (_cachedPage is not null)
        {
            return _cachedPage;
        }

        var page = ReadResource("vditor.html");
        // Inline (non-Windows) pages cannot resolve the relative
        // webfont path; swap in the data-URI @font-face. The Windows
        // file page keeps the relative URL to the copied woff2.
        page = page.Replace(
            "../../Fonts/LXGWWenKai-Regular.woff2",
            EditorFont.FontFaceDataUri(),
            StringComparison.Ordinal);
        page = page.Replace(
            "../../Fonts/NotoSansSC-Regular.woff2",
            UiFont.FontFaceDataUri(),
            StringComparison.Ordinal);
        page = ReplaceRequired(page, """<link rel="stylesheet" href="index.css" />""",
            $"<style>{ReadResource("index.css")}</style>");
        // Preserve the link and its href so Vditor skips loading another content theme.
        page = ReplaceRequired(page, ThemeLink, $"<style>{ReadResource("dark.css")}</style>{ThemeLink}");
        foreach (var fileName in ScriptFiles)
        {
            // Keep the loader IDs and escape any embedded closing tag in the JS.
            page = ReplaceRequired(page, $" src=\"{fileName}\"></script>",
                $">{EscapeScriptPayload(ReadResource(fileName))}</script>");
        }

        _cachedPage = page;
        return _cachedPage;
    }

    /// <summary>
    /// The raw text of one vendored asset (tests run the shipped lute
    /// through the round-trip corpus; the page assembly reads through
    /// the same path).
    /// </summary>
    public static string LoadVendoredAssetText(string fileName) => ReadResource(fileName);

    /// <summary>The app-owned init script, raw (the protocol tests pin its mirror table).</summary>
    public static string LoadInitScript() => ReadResource("vditor-init.js");

    private static string ReplaceRequired(string page, string marker, string payload)
    {
        if (!page.Contains(marker, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The vditor.html resource is missing the marker '{marker}'; the page cannot be assembled.");
        }

        return page.Replace(marker, payload, StringComparison.Ordinal);
    }

    private static string EscapeScriptPayload(string script)
        => script.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);

    private static string ReadResource(string fileName)
    {
        var assembly = typeof(VditorShell).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith($".Assets.Editor.Vditor.{fileName}", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Embedded Vditor resource '{fileName}' was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded Vditor resource '{fileName}' could not be opened.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
