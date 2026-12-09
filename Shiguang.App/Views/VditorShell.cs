using System.Reflection;

namespace Shiguang.App.Views;

/// <summary>
/// Loads the Vditor page from the embedded resources under
/// <c>Assets/Editor/Vditor/</c> (vendored Vditor 4.0.1 core assets +
/// the app-owned <c>vditor.html</c> skeleton and
/// <c>vditor-init.js</c>), assembling them into the single
/// NavigateToString payload the WebView loads — the same transport
/// the rich-text shell uses (<see cref="EditorShell"/>).
///
/// Why one inlined page instead of addressable asset URLs: Vditor
/// lazy-loads lute / i18n / icons by URL, but each of its loaders
/// short-circuits when an element carrying the loader's script id
/// already exists. The skeleton pre-places those ids with the
/// vendored bytes inlined, so initialisation performs zero network
/// fetches and no platform asset-hosting channel is needed — the
/// pre-placed-id short-circuit, verified against the shipped
/// Vditor 4.0.1 bundle, is how the page ships.
///
/// One assembly-time transform: a literal <c>&lt;/script</c> inside a
/// vendored script (lute.min.js contains one, inside a string) would
/// end its script element early when inlined, so script payloads are
/// escaped to <c>&lt;\/script</c> — the identical string value in
/// JavaScript, invisible to the parser. The vendored files on disk
/// stay byte-identical to upstream.
///
/// The loader is deliberately Avalonia-free (manifest resources only)
/// so the protocol and round-trip tests can load the exact bytes the
/// app ships.
/// </summary>
public static class VditorShell
{
    private static readonly (string Marker, string FileName)[] ScriptMarkers =
    [
        ("// __VDITOR_I18N_JS__", "zh_CN.js"),
        ("// __VDITOR_LUTE_JS__", "lute.min.js"),
        ("// __VDITOR_ICON_JS__", "ant.js"),
        ("// __VDITOR_INDEX_JS__", "index.min.js"),
        ("// __VDITOR_INIT_JS__", "vditor-init.js"),
    ];

    private static string? _cachedPage;

    /// <summary>The complete page HTML with every asset inlined.</summary>
    public static string LoadPageHtml()
    {
        if (_cachedPage is not null)
        {
            return _cachedPage;
        }

        var page = ReadResource("vditor.html");
        page = ReplaceOnce(page, "/* __VDITOR_INDEX_CSS__ */", ReadResource("index.css"));
        page = ReplaceOnce(page, "/* __VDITOR_CONTENT_DARK_CSS__ */", ReadResource("dark.css"));
        foreach (var (marker, fileName) in ScriptMarkers)
        {
            page = ReplaceOnce(page, marker, EscapeScriptPayload(ReadResource(fileName)));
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

    private static string ReplaceOnce(string page, string marker, string payload)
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
