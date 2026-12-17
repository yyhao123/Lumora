using Shiguang.App.Theming;
using Shiguang.App.Views;
using Xunit;

namespace Shiguang.Tests;

/// <summary>
/// WenKai writing font (2026-12-16): "Default" resolves to the
/// bundled LXGW WenKai subset on every editor surface, explicit
/// family choices still win, and the WebView shells carry the
/// @font-face payload.
/// </summary>
public sealed class EditorFontTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Default")]
    [InlineData("LXGW WenKai")]
    public void DefaultAndWenKai_ResolveToWenKaiStack(string? selected)
    {
        Assert.True(EditorFont.IsWenKai(selected));
        var stack = EditorFont.CssStack(selected);
        Assert.StartsWith("\"LXGW WenKai\"", stack);
        Assert.Contains("Microsoft YaHei UI", stack);
    }

    [Theory]
    [InlineData("Microsoft YaHei UI")]
    [InlineData("Segoe UI")]
    public void ExplicitFamily_WinsOverWenKai(string selected)
    {
        Assert.False(EditorFont.IsWenKai(selected));
        Assert.StartsWith($"\"{selected}\"", EditorFont.CssStack(selected));
    }

    [Fact]
    public void Consolas_ResolvesToMonospaceStack()
    {
        Assert.Contains("monospace", EditorFont.CssStack("Consolas"));
    }

    [Fact]
    public void AvaloniaFamily_DefaultIsBundledWenKai()
    {
        var family = EditorFont.AvaloniaFamily("Default");
        Assert.Equal("LXGW WenKai", family.Name);
    }

    [Fact]
    public void ReadingDocument_DefaultCarriesWenKaiStack()
    {
        var html = HtmlDocumentBuilder.BuildReadingDocument(
            "<p>漫长的等待</p>", EditorPalette.Dark, "Default", 16);
        Assert.Contains("\"LXGW WenKai\"", html);
    }

    [Fact]
    public void ReadingDocument_ExplicitFamilyHasNoWenKaiStack()
    {
        var html = HtmlDocumentBuilder.BuildReadingDocument(
            "<p>text</p>", EditorPalette.Dark, "Microsoft YaHei UI", 16);
        Assert.DoesNotContain("LXGW WenKai", html);
    }

    [Fact]
    public void EditorShell_InlineFormSwapsRelativeFontUrl()
    {
        var html = EditorShell.LoadShellHtml();
        Assert.DoesNotContain("../Fonts/LXGWWenKai-Regular.woff2", html);
        Assert.DoesNotContain("<script src=\"editor.js\"></script>", html);
        Assert.Contains("\"LXGW WenKai\"", html);
    }

    // Regression (2026-12-16 desktop crash): WebView2 caps
    // NavigateToString at 2 MiB; the inlined WenKai data URI alone
    // is ~2.5 MB of base64 and threw ArgumentException on Windows.
    // Every Windows-bound payload must reference the font file
    // instead of inlining it, and stay far below the cap.
    private const int WebView2NavigateToStringLimitBytes = 2 * 1024 * 1024;

    [Fact]
    public void WindowsEditorShellFile_ReferencesFontFileAndStaysSmall()
    {
        var html = EditorShell.LoadShellFileHtml();
        Assert.Contains("../Fonts/LXGWWenKai-Regular.woff2", html);
        Assert.Contains("<script src=\"editor.js\"></script>", html);
        Assert.DoesNotContain("data:font", html);
        Assert.True(
            System.Text.Encoding.UTF8.GetByteCount(html) < WebView2NavigateToStringLimitBytes);
    }

    [Fact]
    public void WindowsVditorPageFile_ReferencesFontFile()
    {
        var html = VditorShell.LoadVendoredAssetText("vditor.html");
        Assert.Contains("../../Fonts/LXGWWenKai-Regular.woff2", html);
        Assert.DoesNotContain("data:font", html);
    }

    [Fact]
    public void WindowsFontFaceCss_UsesFileUriNotDataUri()
    {
        var css = EditorFont.FontFaceCss(useWindowsFileFont: true);
        Assert.Contains("LXGWWenKai-Regular.woff2", css);
        Assert.Contains("file:", css);
        Assert.DoesNotContain("base64", css);
        Assert.True(css.Length < 1024);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WindowsDocuments_DoNotInlineFontAndStayUnderNavigateToStringLimit(bool reading)
    {
        var html = reading
            ? HtmlDocumentBuilder.BuildReadingDocument(
                "<p>漫长的等待</p>", EditorPalette.Dark, "Default", 16, useWindowsFileFont: true)
            : HtmlDocumentBuilder.BuildPreviewDocument(
                "<p>漫长的等待</p>", EditorPalette.Dark, "Default", 16, useWindowsFileFont: true);
        Assert.Contains("\"LXGW WenKai\"", html);
        Assert.DoesNotContain("data:font", html);
        Assert.True(
            System.Text.Encoding.UTF8.GetByteCount(html) < WebView2NavigateToStringLimitBytes);
    }

    [Fact]
    public void VditorPage_InlineFontUrlSwappedForDataUri()
    {
        var html = VditorShell.LoadPageHtml();
        Assert.DoesNotContain("../../Fonts/LXGWWenKai-Regular.woff2", html);
        Assert.Contains("--sg-vd-font:", html);
    }

    [Fact]
    public void VditorScript_SetFontFamilyCarriesStackAndSize()
    {
        var script = VditorScript.SetFontFamily(EditorFont.CssStack("Default"), 17);
        Assert.Contains("setFontFamily", script);
        Assert.Contains("LXGW WenKai", script);
        Assert.Contains("17", script);
    }
}
