using System.Reflection;

namespace Shiguang.App.Views;

/// <summary>
/// Loads the WebView editor shell from the embedded resources
/// <c>Assets/Editor/editor.html</c> + <c>Assets/Editor/editor.js</c>
/// (Phase 2 package A: the shell used to be a 560-line string literal
/// inside <see cref="DiaryEditorView"/>). The HTML carries a marker
/// line where the script is inlined, because NativeWebView loads the
/// shell as one NavigateToString payload — the two files on disk stay
/// separately editable, and desktop and mobile share the same bytes.
///
/// The loader is deliberately Avalonia-free (manifest resources only)
/// so the protocol tests can load the exact shell the app ships and
/// pin the JS mirror tables against <see cref="EditorBridgeMessages"/>
/// / <see cref="EditorCommands"/>.
/// </summary>
public static class EditorShell
{
    private const string InlineMarker = "// __SHIGUANG_EDITOR_JS__";
    private static string? _cachedShell;

    /// <summary>The complete editor shell HTML with the script inlined.</summary>
    public static string LoadShellHtml()
    {
        if (_cachedShell is not null)
        {
            return _cachedShell;
        }

        var html = ReadResource("editor.html");
        var script = ReadResource("editor.js");
        if (!html.Contains(InlineMarker, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The editor.html resource is missing the script inline marker; the shell cannot be assembled.");
        }

        html = html.Replace(
            "/*__SHIGUANG_FONT_FACE__*/", EditorFont.FontFaceCss(), StringComparison.Ordinal);
        _cachedShell = html.Replace(InlineMarker, script, StringComparison.Ordinal);
        return _cachedShell;
    }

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
