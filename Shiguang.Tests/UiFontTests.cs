using Avalonia;
using Avalonia.Headless;
using Shiguang.App.Theming;
using Shiguang.App.Views;
using Xunit;

namespace Shiguang.Tests;

/// <summary>
/// Noto Sans SC UI chrome font (2026-12-17): menus/lists/buttons/
/// settings render in the bundled 思源黑体 subset on both shells,
/// the diary title/body keep WenKai, and no Windows-bound WebView
/// payload inlines a font (WebView2 NavigateToString caps at
/// 2 MiB).
/// </summary>
public sealed class UiFontTests
{
    private const int WebView2NavigateToStringLimitBytes = 2 * 1024 * 1024;

    [Fact]
    public void AvaloniaFamily_IsBundledNotoSansSc()
    {
        Assert.Equal("Noto Sans SC", UiFont.AvaloniaFamily.Name);
    }

    [Fact]
    public void CssStack_StartsWithNotoSansSc()
    {
        Assert.StartsWith("\"Noto Sans SC\"", UiFont.CssStack);
    }

    [Fact]
    public void EditorStacks_FallBackToNotoSansSc()
    {
        // Writing surface stays WenKai-first; the sans fallback and
        // the explicit-family tail are the UI font, not YaHei.
        Assert.StartsWith("\"LXGW WenKai\", \"Noto Sans SC\"", EditorFont.CssStack("Default"));
        Assert.Contains("\"Noto Sans SC\"", EditorFont.CssStack("Segoe UI"));
    }

    [Fact]
    public void WindowsFontFaceCss_UsesFileUriNotDataUri()
    {
        var css = UiFont.FontFaceCss(useWindowsFileFont: true);
        Assert.Contains("NotoSansSC-Regular.woff2", css);
        Assert.Contains("file:", css);
        Assert.DoesNotContain("base64", css);
        Assert.True(css.Length < 1024);
    }

    [Fact]
    public void WindowsShellFiles_ReferenceNotoFontFileAndStaySmall()
    {
        var editor = EditorShell.LoadShellFileHtml();
        Assert.Contains("../Fonts/NotoSansSC-Regular.woff2", editor);
        Assert.DoesNotContain("data:font", editor);
        Assert.True(
            System.Text.Encoding.UTF8.GetByteCount(editor) < WebView2NavigateToStringLimitBytes);

        var vditor = VditorShell.LoadVendoredAssetText("vditor.html");
        Assert.Contains("../../Fonts/NotoSansSC-Regular.woff2", vditor);
        Assert.Contains(".vditor-toolbar", vditor);
        Assert.DoesNotContain("data:font", vditor);
    }

    [Fact]
    public void InlineShells_SwapNotoFontUrlForDataUri()
    {
        var editor = EditorShell.LoadShellHtml();
        Assert.DoesNotContain("../Fonts/NotoSansSC-Regular.woff2", editor);

        var vditor = VditorShell.LoadPageHtml();
        Assert.DoesNotContain("../../Fonts/NotoSansSC-Regular.woff2", vditor);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WindowsDocuments_CarryNotoFaceWithoutInlining(bool reading)
    {
        var html = reading
            ? HtmlDocumentBuilder.BuildReadingDocument(
                "<p>漫长的等待</p>", EditorPalette.Dark, "Default", 16, useWindowsFileFont: true)
            : HtmlDocumentBuilder.BuildPreviewDocument(
                "<p>漫长的等待</p>", EditorPalette.Dark, "Default", 16, useWindowsFileFont: true);
        Assert.Contains("NotoSansSC-Regular.woff2", html);
        Assert.DoesNotContain("data:font", html);
        Assert.True(
            System.Text.Encoding.UTF8.GetByteCount(html) < WebView2NavigateToStringLimitBytes);
    }
}

/// <summary>Production builder shape: real App + UiFont default.</summary>
public static class UiFontShellAppBuilder
{
    public static Avalonia.AppBuilder BuildAvaloniaApp() =>
        Avalonia.AppBuilder.Configure<Shiguang.App.App>()
            .UseSkia()
            .WithShiguangUiFont()
            .UseHeadless(new Avalonia.Headless.AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = false,
            });
}

public sealed class UiFontHostedTests
{
    [HostedFact]
    public void DefaultTypeface_ResolvesToBundledNotoSansSc()
    {
        using var session = Avalonia.Headless.HeadlessUnitTestSession.StartNew(
            typeof(UiFontShellAppBuilder));
        session.Dispatch(() =>
        {
            // A control that sets no FontFamily (every menu/list/
            // button in the shells) must land on the bundled subset,
            // not a platform fallback.
            var typeface = new Avalonia.Media.Typeface(
                Avalonia.Media.FontFamily.Default);
            Assert.True(Avalonia.Media.FontManager.Current
                .TryGetGlyphTypeface(typeface, out var glyphTypeface));
            Assert.Equal("Noto Sans SC", glyphTypeface.FamilyName);
            Assert.True(glyphTypeface.CharacterToGlyphMap.TryGetGlyph('时', out var glyph) && glyph != 0);
            Assert.True(glyphTypeface.CharacterToGlyphMap.TryGetGlyph('A', out glyph) && glyph != 0);
        }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
    }

    [HostedFact]
    public void EditorAndUiFamilies_ResolveToBundledSubsets()
    {
        using var session = Avalonia.Headless.HeadlessUnitTestSession.StartNew(
            typeof(UiFontShellAppBuilder));
        session.Dispatch(() =>
        {
            // Regression (2026-12-17 user report): the two-argument
            // FontFamily(Uri, name) form silently fell back to the UI
            // font, so the diary title rendered in Noto Sans SC
            // instead of WenKai. Pin the actual glyph typefaces.
            foreach (var weight in new[]
                     {
                         Avalonia.Media.FontWeight.Normal,
                         Avalonia.Media.FontWeight.Medium,
                     })
            {
                var title = new Avalonia.Media.Typeface(
                    EditorFont.AvaloniaFamily("LXGW WenKai"),
                    Avalonia.Media.FontStyle.Normal, weight);
                Assert.True(Avalonia.Media.FontManager.Current
                    .TryGetGlyphTypeface(title, out var titleGlyphs));
                Assert.Contains("LXGW WenKai", titleGlyphs.FamilyName);
            }

            var ui = new Avalonia.Media.Typeface(UiFont.AvaloniaFamily);
            Assert.True(Avalonia.Media.FontManager.Current
                .TryGetGlyphTypeface(ui, out var uiGlyphs));
            Assert.Equal("Noto Sans SC", uiGlyphs.FamilyName);
        }, System.Threading.CancellationToken.None).GetAwaiter().GetResult();
    }
}
