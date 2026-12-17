using System.Globalization;
using Shiguang.App.Theming;

namespace Shiguang.App.Views;

/// <summary>
/// Builds the standalone read-only HTML documents shown in WebViews
/// outside the editor page: the Markdown live preview and the reading
/// view (Phase 2 package D/F). The document carries the active theme
/// palette inline (WebView content cannot read XAML resources) and
/// the user's editor font settings, so both surfaces look like the
/// editor document they mirror. Fragments fed in here are already
/// display-resolved (image sources rewritten to data URIs by the
/// document service for rich text; Markdown fragments come from the
/// render service).
/// </summary>
public static class HtmlDocumentBuilder
{
    public static string BuildPreviewDocument(
        string fragmentHtml, EditorPalette palette, string fontFamily, int fontSize,
        bool? useWindowsFileFont = null)
        => Build(fragmentHtml, palette, fontFamily, fontSize, readingLayout: false, useWindowsFileFont);

    public static string BuildReadingDocument(
        string fragmentHtml, EditorPalette palette, string fontFamily, int fontSize,
        bool? useWindowsFileFont = null)
        => Build(fragmentHtml, palette, fontFamily, fontSize, readingLayout: true, useWindowsFileFont);

    private static string Build(
        string fragmentHtml, EditorPalette palette, string fontFamily, int fontSize,
        bool readingLayout, bool? useWindowsFileFont)
    {
        var family = EditorFont.CssStack(fontFamily);
        // On Windows the @font-face references the copied WOFF2 by
        // file URI instead of inlining ~2.5 MB of base64: these
        // documents go through NavigateToString, which WebView2
        // caps at 2 MiB (2026-12-16 desktop crash).
        var windowsFileFont = useWindowsFileFont ?? OperatingSystem.IsWindows();
        var fontFace = (EditorFont.IsWenKai(fontFamily)
                ? EditorFont.FontFaceCss(windowsFileFont) + "\n                "
                : string.Empty)
            + UiFont.FontFaceCss(windowsFileFont);
        var layout = readingLayout
            ? "max-width: 720px; margin: 0 auto; padding: 30px 28px 80px; line-height: 1.95;"
            : "padding: 18px 20px 60px; line-height: 1.85;";
        var size = fontSize.ToString(CultureInfo.InvariantCulture);

        return $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8" />
              <meta name="viewport" content="width=device-width, initial-scale=1" />
              <style>
                {{fontFace}}
                html, body { margin: 0; padding: 0; background: {{palette.Background}}; color: {{palette.Foreground}}; }
                body { font-family: {{family}}; font-size: {{size}}px; {{layout}} word-break: break-word; }
                p, h1, h2, h3, h4 { margin: 0 0 14px; }
                blockquote { margin: 0 0 14px; padding: 8px 14px; border-left: 3px solid {{palette.Accent}}; background: color-mix(in srgb, {{palette.Accent}} 8%, transparent); color: {{palette.Muted}}; }
                pre { margin: 0 0 14px; padding: 14px 16px; background: {{palette.CodeBackground}}; border: 1px solid {{palette.CodeBorder}}; border-radius: 4px; overflow-x: auto; font-family: "Consolas", monospace; }
                code { font-family: "Consolas", monospace; }
                hr { border: 0; border-top: 1px solid {{palette.Divider}}; margin: 20px 0; }
                a { color: {{palette.Accent}}; }
                img { display: block; max-width: 100%; margin: 14px 0; border-radius: 4px; }
                ul, ol { margin: 0 0 14px 20px; padding-left: 18px; }
                table { border-collapse: collapse; margin: 0 0 14px; max-width: 100%; }
                th, td { border: 1px solid {{palette.Divider}}; padding: 6px 10px; word-break: break-word; overflow-wrap: anywhere; }
              </style>
            </head>
            <body>
            {{fragmentHtml}}
            </body>
            </html>
            """;
    }
}
