using System.Text.Json;
using Jint;
using Shiguang.App.Views;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Markdown live-render batch 1 — JS logic tests (design §9 ruling
/// 3): the pure MdDocument functions are extracted from the SHIPPED
/// editor shell (between the __MD_CORE_BEGIN__/__MD_CORE_END__
/// markers) and executed in Jint, so the code under test is the code
/// that runs on device, not a copy.
///
/// The centrepiece is the lossless gold standard (batch-1 hard gate
/// 1): for every corpus document, splicing an edit into one block
/// must leave every other block's source range byte-identical, and
/// the open → edit → save → reopen loop must round-trip.
/// </summary>
public sealed class MarkdownLiveCoreTests
{
    private static Engine CreateCoreEngine()
    {
        var shell = EditorShell.LoadShellHtml();
        var begin = shell.IndexOf("// __MD_CORE_BEGIN__", StringComparison.Ordinal);
        var end = shell.IndexOf("// __MD_CORE_END__", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin, "MD core markers not found in the shipped shell.");
        var engine = new Engine();
        engine.Execute(shell[begin..end]);
        return engine;
    }

    private static JsonElement EvalJson(Engine engine, string script)
    {
        var json = engine.Evaluate($"JSON.stringify({script})").ToString();
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static string SplitJson(Engine engine, string source)
    {
        engine.SetValue("__src", source);
        return engine.Evaluate("JSON.stringify(ShiguangMdCore.splitBlocks(__src))").ToString();
    }

    private static List<(string Type, int Start, int End, int ContentEnd)> Split(Engine engine, string source)
    {
        var json = JsonDocument.Parse(SplitJson(engine, source)).RootElement;
        return json.EnumerateArray()
            .Select(b => (
                b.GetProperty("type").GetString()!,
                b.GetProperty("start").GetInt32(),
                b.GetProperty("end").GetInt32(),
                b.GetProperty("contentEnd").GetInt32()))
            .ToList();
    }

    // ---- Corpus (gold standard): headings / nested lists / tables /
    // fenced code / task lists / footnotes / a long document. ----
    public static IEnumerable<object[]> Corpus()
    {
        yield return new object[] { "heading",
            "# 标题一\n\n正文段落。\n\n## 二级 **粗体**\n\n尾段。\n" };
        yield return new object[] { "nested-list",
            "- 甲\n  - 甲一\n    - 甲一一\n  - 甲二\n- 乙\n\n段落后文。\n" };
        yield return new object[] { "table",
            "前言。\n\n| 列A | 列B |\n|---|---|\n| 1 | **2** |\n| 3 | 4 |\n\n表后段。\n" };
        yield return new object[] { "fence",
            "代码前。\n\n```csharp\nvar x = 1;\n\n// 空行在围栏内\nvar y = 2;\n```\n\n代码后。\n" };
        yield return new object[] { "task-list",
            "- [ ] 待办一\n- [x] 已办 **重要**\n- [ ] 待办二\n\n后续段落。\n" };
        yield return new object[] { "footnote",
            "正文带脚注[^1]继续。\n\n[^1]: 脚注内容 *斜体*\n\n末段。\n" };
        yield return new object[] { "quote-and-mixed",
            "> 引用一行\n> 引用二行\n\n---\n\n1. 有序一\n2. 有序二\n\n普通段落收尾。\n" };
        yield return new object[] { "long",
            string.Concat(Enumerable.Range(1, 60).Select(i => $"## 第{i}节\n\n第{i}段正文，含 **粗{i}** 与 [链接{i}](https://example.com/{i})。\n\n")) };
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void Split_CoversSourceContiguously_AndEndsAlign(string name, string source)
    {
        using var engine = CreateCoreEngine();
        var blocks = Split(engine, source);
        Assert.NotEmpty(blocks);
        Assert.Equal(0, blocks[0].Start);
        for (var i = 1; i < blocks.Count; i++)
        {
            // Blocks tile the source with no gaps and no overlaps:
            // every byte belongs to exactly one block (its content or
            // its blank-line tail).
            Assert.Equal(blocks[i - 1].End, blocks[i].Start);
        }

        Assert.Equal(source.Length, blocks[^1].End);
        foreach (var b in blocks)
        {
            Assert.True(b.Start < b.ContentEnd && b.ContentEnd <= b.End, $"{name}: bad range {b}");
        }
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void GoldStandard_SpliceOneBlock_LeavesAllOtherBlocksByteIdentical(string name, string source)
    {
        using var engine = CreateCoreEngine();
        var blocks = Split(engine, source);
        Assert.True(blocks.Count >= 2, $"{name}: corpus needs at least two blocks");

        // Edit a middle block (never the first/last, so both a prefix
        // and a suffix witness exist).
        var targetIndex = blocks.Count / 2;
        var target = blocks[targetIndex];
        var replacement = "EDITED 替换内容 *标记*" + (source[target.ContentEnd - 1] == '\n' ? "\n" : "");
        var expected = source[..target.Start] + replacement + source[target.ContentEnd..];

        engine.SetValue("__src", source);
        engine.SetValue("__s", target.Start);
        engine.SetValue("__e", target.ContentEnd);
        engine.SetValue("__rep", replacement);
        var result = EvalJson(engine,
            "(() => { const st = { value: 1 };" +
            " const doc = { source: __src, blocks: ShiguangMdCore.splitBlocks(__src).map((b, i) => ({ ...b, id: i + 1 })), nextId: st };" +
            " const r = ShiguangMdCore.applySplice(doc, __s, __e, __rep);" +
            " return { source: r.source, blocks: r.blocks }; })()");

        var newSource = result.GetProperty("source").GetString()!;
        // The whole-document result is exactly prefix + replacement +
        // suffix: by construction nothing outside the target block's
        // content range moved.
        Assert.Equal(expected, newSource);

        // And the re-split of the new source keeps every untouched
        // block's slice byte-identical to the original block at the
        // corresponding position (before the edit: same offsets;
        // after the edit: shifted by exactly the splice delta).
        var delta = replacement.Length - (target.ContentEnd - target.Start);
        var newBlocks = Split(engine, newSource);
        foreach (var oldBlock in blocks)
        {
            if (oldBlock == target)
            {
                continue;
            }

            var shift = oldBlock.Start >= target.ContentEnd ? delta : 0;
            Assert.True(
                newBlocks.Any(b => b.Start == oldBlock.Start + shift && b.End == oldBlock.End + shift),
                $"{name}: untouched block at {oldBlock.Start} lost or moved");
            var match = newBlocks.First(b =>
                b.Start == oldBlock.Start + shift && b.End == oldBlock.End + shift);
            Assert.Equal(
                source[oldBlock.Start..oldBlock.End],
                newSource[match.Start..match.End]);
        }
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void GoldStandard_OpenSaveReopen_RoundTripsBytes(string name, string source)
    {
        using var engine = CreateCoreEngine();
        // "Save" takes the source from the document model; "reopen"
        // re-splits it. Concatenating the block ranges must reproduce
        // the input byte for byte.
        var blocks = Split(engine, source);
        var rebuilt = string.Concat(blocks.Select(b => source[b.Start..b.End]));
        Assert.Equal(source, rebuilt);

        var blocks2 = Split(engine, rebuilt);
        Assert.Equal(blocks, blocks2);
    }

    [Fact]
    public void Split_FenceSwallowsBlankLines_AndTableIsOneBlock()
    {
        using var engine = CreateCoreEngine();
        var source = "前。\n\n```\na\n\nb\n```\n\n| A |\n|---|\n| 1 |\n\n后。\n";
        var blocks = Split(engine, source);
        Assert.Equal(4, blocks.Count);
        Assert.Equal("fence", blocks[1].Type);
        Assert.Contains("\n\nb\n", source[blocks[1].Start..blocks[1].ContentEnd]);
        Assert.Equal("table", blocks[2].Type);
    }

    [Fact]
    public void Split_NestedListIsOneBlock_AndLooseListStaysOneBlock()
    {
        using var engine = CreateCoreEngine();
        var source = "- a\n  - b\n- c\n\n- loose\n\npara\n";
        var blocks = Split(engine, source);
        // Nested items never split the list, and a blank line followed
        // by another top-level item keeps ONE loose-list block.
        Assert.Equal(2, blocks.Count);
        Assert.Equal("list", blocks[0].Type);
        Assert.Equal("- a\n  - b\n- c\n\n- loose\n", source[blocks[0].Start..blocks[0].ContentEnd]);
        Assert.Equal("paragraph", blocks[1].Type);
    }

    [Fact]
    public void Fnv1a64_MatchesCSharpMirror()
    {
        using var engine = CreateCoreEngine();
        foreach (var sample in new[] { "", "a", "hello world", "# 标题 **粗体**\n", "𝄞 emoji 😀", new string('x', 5000) })
        {
            engine.SetValue("__s", sample);
            var js = engine.Evaluate("ShiguangMdCore.fnv1a64(__s)").ToString();
            Assert.Equal(Fnv1a64.Hash(sample), js);
        }
    }

    [Fact]
    public void LocateSourceOffset_InterpolatesBetweenAnchors()
    {
        using var engine = CreateCoreEngine();
        var located = EvalJson(engine,
            "(() => { const a = [{textOffset:0,sourceOffset:2},{textOffset:4,sourceOffset:10}];" +
            " return [ShiguangMdCore.locateSourceOffset(a, 0), ShiguangMdCore.locateSourceOffset(a, 2)," +
            " ShiguangMdCore.locateSourceOffset(a, 4), ShiguangMdCore.locateSourceOffset([], 3)]; })()");
        Assert.Equal(2, located[0].GetInt32());
        Assert.Equal(6, located[1].GetInt32());
        Assert.Equal(10, located[2].GetInt32());
        Assert.Equal(JsonValueKind.Null, located[3].ValueKind);
    }

    [Fact]
    public void Splice_EnterSplit_AndBlockStartBackspaceMerge_Shapes()
    {
        using var engine = CreateCoreEngine();
        // Enter split: "hello world" split after "hello" becomes two
        // blocks separated by a blank line.
        var split = EvalJson(engine,
            "(() => { const st = { value: 10 };" +
            " const src = 'hello world\\n';" +
            " const doc = { source: src, blocks: ShiguangMdCore.splitBlocks(src).map((b, i) => ({ ...b, id: i + 1 })), nextId: st };" +
            " const r = ShiguangMdCore.applySplice(doc, 0, 11, 'hello\\n\\nworld');" +
            " return { source: r.source, types: r.blocks.map(b => b.type) }; })()");
        Assert.Equal("hello\n\nworld\n", split.GetProperty("source").GetString());

        // Backspace merge: two paragraphs joined with ONE newline.
        var merged = EvalJson(engine,
            "(() => { const st = { value: 10 };" +
            " const src = 'aaa\\n\\nbbb\\n';" +
            " const doc = { source: src, blocks: ShiguangMdCore.splitBlocks(src).map((b, i) => ({ ...b, id: i + 1 })), nextId: st };" +
            " const b = doc.blocks;" +
            " const r = ShiguangMdCore.applySplice(doc, b[0].start, b[1].contentEnd, 'aaa\\nbbb\\n');" +
            " return { source: r.source, count: r.blocks.length }; })()");
        Assert.Equal("aaa\nbbb\n", merged.GetProperty("source").GetString());
        Assert.Equal(1, merged.GetProperty("count").GetInt32());
    }
}
