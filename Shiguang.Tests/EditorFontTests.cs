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
    public void EditorShell_FontFaceMarkerReplaced()
    {
        var html = EditorShell.LoadShellHtml();
        Assert.DoesNotContain("__SHIGUANG_FONT_FACE__", html);
        Assert.Contains("\"LXGW WenKai\"", html);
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
