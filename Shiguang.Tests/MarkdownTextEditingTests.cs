using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// The native Markdown surface's editing rules (MDLive fallback):
/// list continuation on Enter, auto-pairing, and the toolbar
/// operators. These are pure functions over the source string, so
/// they are pinned here without any view.
/// </summary>
public sealed class MarkdownTextEditingTests
{
    [Fact]
    public void Enter_OnBullet_ContinuesWithSameMarker()
    {
        var handled = MarkdownTextEditing.TryHandleEnter(
            "- 苹果", "- 苹果".Length, out var text, out var caret);
        Assert.True(handled);
        Assert.Equal("- 苹果\n- ", text);
        Assert.Equal(text.Length, caret);
    }

    [Fact]
    public void Enter_OnTaskItem_ContinuesWithFreshCheckbox()
    {
        var source = "- [x] 已完成的事";
        var handled = MarkdownTextEditing.TryHandleEnter(
            source, source.Length, out var text, out var caret);
        Assert.True(handled);
        Assert.Equal("- [x] 已完成的事\n- [ ] ", text);
        Assert.Equal(text.Length, caret);
    }

    [Fact]
    public void Enter_OnOrderedItem_IncrementsNumber()
    {
        var source = "3. 第三步";
        var handled = MarkdownTextEditing.TryHandleEnter(
            source, source.Length, out var text, out _);
        Assert.True(handled);
        Assert.Equal("3. 第三步\n4. ", text);
    }

    [Fact]
    public void Enter_OnIndentedBullet_KeepsIndent()
    {
        var source = "  - 子项";
        var handled = MarkdownTextEditing.TryHandleEnter(
            source, source.Length, out var text, out _);
        Assert.True(handled);
        Assert.Equal("  - 子项\n  - ", text);
    }

    [Fact]
    public void Enter_MidItem_SplitsContentAcrossItems()
    {
        var handled = MarkdownTextEditing.TryHandleEnter(
            "- 苹果香蕉", 4, out var text, out var caret);
        Assert.True(handled);
        Assert.Equal("- 苹果\n- 香蕉", text);
        Assert.Equal(7, caret);
    }

    [Fact]
    public void Enter_OnEmptyItem_ExitsListWithoutNewline()
    {
        var handled = MarkdownTextEditing.TryHandleEnter(
            "- 有内容\n- ", 8, out var text, out var caret);
        Assert.True(handled);
        Assert.Equal("- 有内容\n", text);
        Assert.Equal(6, caret);
    }

    [Fact]
    public void Enter_OnPlainLine_IsNotHandled()
    {
        Assert.False(MarkdownTextEditing.TryHandleEnter(
            "普通一行", 4, out _, out _));
    }

    [Fact]
    public void AutoPair_OpenParen_InsertsPairCaretBetween()
    {
        var handled = MarkdownTextEditing.TryAutoPair(
            "函数", 2, 2, '(', out var text, out var start, out var end);
        Assert.True(handled);
        Assert.Equal("函数()", text);
        Assert.Equal(3, start);
        Assert.Equal(3, end);
    }

    [Fact]
    public void AutoPair_Backtick_WrapsSelection()
    {
        var handled = MarkdownTextEditing.TryAutoPair(
            "运行 code 命令", 3, 7, '`', out var text, out var start, out var end);
        Assert.True(handled);
        Assert.Equal("运行 `code` 命令", text);
        Assert.Equal(4, start);
        Assert.Equal(8, end);
    }

    [Fact]
    public void AutoPair_PlainLetter_IsNotHandled()
    {
        Assert.False(MarkdownTextEditing.TryAutoPair("ab", 1, 1, 'x', out _, out _, out _));
    }

    [Fact]
    public void WrapInline_Bold_WrapsSelection()
    {
        var (text, start, end) = MarkdownTextEditing.WrapInline("这是重点内容", 2, 4, "**", "粗体");
        Assert.Equal("这是**重点**内容", text);
        Assert.Equal(4, start);
        Assert.Equal(6, end);
    }

    [Fact]
    public void WrapInline_NoSelection_InsertsPlaceholderSelected()
    {
        var (text, start, end) = MarkdownTextEditing.WrapInline("写", 1, 1, "`", "代码");
        Assert.Equal("写`代码`", text);
        Assert.Equal(2, start);
        Assert.Equal(4, end);
    }

    [Fact]
    public void MakeLink_WithSelection_SelectsUrlPlaceholder()
    {
        var (text, start, end) = MarkdownTextEditing.MakeLink("看这篇文档说明", 3, 5, "链接文字", "https://");
        Assert.Equal("看这篇[文档](https://)说明", text);
        Assert.Equal("https://", text[start..end]);
    }

    [Fact]
    public void LinePrefix_Heading_Toggles()
    {
        var (applied, _) = MarkdownTextEditing.ApplyLinePrefix(
            "标题行", 0, 0, MarkdownTextEditing.LinePrefixKind.Heading);
        Assert.Equal("## 标题行", applied);
        var (removed, _) = MarkdownTextEditing.ApplyLinePrefix(
            applied, 0, 0, MarkdownTextEditing.LinePrefixKind.Heading);
        Assert.Equal("标题行", removed);
    }

    [Fact]
    public void LinePrefix_Quote_AppliesToEveryTouchedLine()
    {
        var (text, _) = MarkdownTextEditing.ApplyLinePrefix(
            "第一行\n第二行", 0, 7, MarkdownTextEditing.LinePrefixKind.Quote);
        Assert.Equal("> 第一行\n> 第二行", text);
    }
}
