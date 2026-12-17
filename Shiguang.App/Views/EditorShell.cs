namespace Shiguang.App.Views;

/// <summary>
/// Loads the WebView editor shell from the embedded resources
/// <c>Assets/Editor/editor.html</c> + <c>Assets/Editor/editor.js</c>
/// (Phase 2 package A: the shell used to be a 560-line string literal
/// inside <see cref="DiaryEditorView"/>).
///
/// Windows navigates to the bundled page on disk because WebView2
/// limits NavigateToString to 2 MiB and the WenKai @font-face data
/// URI alone is ~2.5 MB of base64 (2026-12-16 desktop crash:
/// ArgumentException from ICoreWebView2.NavigateToString). The page
/// on disk references the copied WOFF2 and editor.js by relative
/// path, exactly like the Vditor page. Other platforms inline the
/// same assets from manifest resources for their existing string
/// navigation (Android WebView has no such limit).
///
/// The loader is deliberately Avalonia-free (manifest resources only)
/// so the protocol tests can load the exact shell the app ships and
/// pin the JS mirror tables against <see cref="EditorBridgeMessages"/>
/// / <see cref="EditorCommands"/>.
/// </summary>
public static class EditorShell
{
    private const string RelativeFontUrl = "../Fonts/LXGWWenKai-Regular.woff2";
    private const string ScriptTag = """<script src="editor.js"></script>""";
    private static string? _cachedShell;

    internal static Uri WindowsPageUri { get; } =
        new(Path.Combine(AppContext.BaseDirectory, "Assets", "Editor", "editor.html"));

    /// <summary>
    /// The shell page exactly as it ships on disk for Windows file
    /// navigation: relative webfont path, external editor.js, no
    /// inlined payload. Tests pin its size and shape so the Windows
    /// path can never regress into a NavigateToString-sized blob.
    /// </summary>
    public static string LoadShellFileHtml() => ReadResource("editor.html");

    /// <summary>The complete editor shell HTML with the script and webfont inlined (non-Windows).</summary>
    public static string LoadShellHtml()
    {
        if (_cachedShell is not null)
        {
            return _cachedShell;
        }

        var html = LoadShellFileHtml();
        // Inline (non-Windows) pages cannot resolve the relative
        // webfont path; swap in the data-URI @font-face. The Windows
        // file page keeps the relative URL to the copied woff2.
        html = ReplaceRequired(html, RelativeFontUrl, EditorFont.FontFaceDataUri());
        html = ReplaceRequired(
            html, "../Fonts/NotoSansSC-Regular.woff2", UiFont.FontFaceDataUri());
        var script = ReadResource("editor.js");
        _cachedShell = ReplaceRequired(
            html, ScriptTag, $"<script>\n{EscapeScriptPayload(script)}\n</script>");
        return _cachedShell;
    }

    private static string ReplaceRequired(string page, string marker, string payload)
    {
        if (!page.Contains(marker, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The editor.html resource is missing the marker '{marker}'; the shell cannot be assembled.");
        }

        return page.Replace(marker, payload, StringComparison.Ordinal);
    }

    private static string EscapeScriptPayload(string script)
        => script.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);

    private static string ReadResource(string fileName)
    {
        var assembly = typeof(EditorShell).Assembly;
        var resourceName = assembly.GetManifestResourceNames()
            .FirstOrDefault(name => name.EndsWith($".Assets.Editor.{fileName}", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Embedded editor resource '{fileName}' was not found.");
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded editor resource '{fileName}' could not be opened.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
