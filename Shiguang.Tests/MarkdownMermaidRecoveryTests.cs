using Shiguang.Infrastructure.Data;

namespace Shiguang.Tests;

public sealed class MarkdownMermaidRecoveryTests
{
    private const string Diagram = "```mermaid\nflowchart TD\n  A[\"制作内容\"] --> B[\"正式渲染\"]";

    [Theory]
    [InlineData("````", "\n")]
    [InlineData("~~~~", "\r\n")]
    public void RecoverNestedFlowcharts_UnwrapsASingleCompleteDiagram(string outerFence, string newline)
    {
        var original = $"开头\n\n{outerFence}\n{Diagram}\n```\n{outerFence}\n\n结尾";
        var expected = $"开头\n\n{Diagram}\n```\n\n结尾";
        Assert.Equal(expected.Replace("\n", newline),
            MarkdownMermaidRecovery.RecoverNestedFlowcharts(original.Replace("\n", newline)));
    }

    [Theory]
    [InlineData("```", "", false, "\n")]
    [InlineData("````", "", false, "\r\n")]
    [InlineData("````", "mermaid", true, "\n")]
    [InlineData("~~~~", "", true, "\r\n")]
    public void RecoverNestedFlowcharts_ShowsOneCopyAndPreservesTheSurroundingDocument(
        string outerFence, string language, bool innerClosingFence, string newline)
    {
        var second = Diagram + (innerClosingFence ? "\n```" : "");
        var original = $"开头\n\n{outerFence}{language}\n{Diagram}\n\n{second}\n{outerFence}\n\n结尾";
        var expected = $"开头\n\n{Diagram}\n```\n\n结尾";
        Assert.Equal(expected.Replace("\n", newline),
            MarkdownMermaidRecovery.RecoverNestedFlowcharts(original.Replace("\n", newline)));
    }

    [Fact]
    public void RecoverNestedFlowcharts_PreservesDifferentDiagramsAndMarkdownExamples()
    {
        var differentDiagrams = $"````\n{Diagram}\n{Diagram.Replace("正式渲染", "离线渲染")}\n````";
        var examples = $"````\n{Diagram}\n```\n\n{Diagram}\n```\n````";
        var separateBlocks = $"{Diagram}\n```\n\n{Diagram}\n```";
        var openBlock = $"````\n{Diagram}\n{Diagram}";
        var incompleteNested = $"````\n{Diagram}\n````";
        var markdownExample = $"````markdown\n{Diagram}\n```\n````";

        Assert.Equal(differentDiagrams, MarkdownMermaidRecovery.RecoverNestedFlowcharts(differentDiagrams));
        Assert.Equal(examples, MarkdownMermaidRecovery.RecoverNestedFlowcharts(examples));
        Assert.Equal(separateBlocks, MarkdownMermaidRecovery.RecoverNestedFlowcharts(separateBlocks));
        Assert.Equal(openBlock, MarkdownMermaidRecovery.RecoverNestedFlowcharts(openBlock));
        Assert.Equal(incompleteNested, MarkdownMermaidRecovery.RecoverNestedFlowcharts(incompleteNested));
        Assert.Equal(markdownExample, MarkdownMermaidRecovery.RecoverNestedFlowcharts(markdownExample));
    }
}
