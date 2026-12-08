using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Protocol-level tests for the editor bridge (Phase 2 package A):
/// the C# script factory's argument encoding, and — the important
/// part — the shipped editor shell's JS mirror tables pinned against
/// the C# contract tables, so a drift between the two sides fails a
/// test instead of silently killing an editor button on device.
/// </summary>
public sealed class EditorBridgeProtocolTests
{
    [Fact]
    public void EditorScript_Exec_JsonEncodesCommand()
    {
        Assert.Equal("window.shiguang.exec(\"bold\");", EditorScript.Exec(EditorCommands.Bold));
    }

    [Fact]
    public void EditorScript_InsertText_JsonEscapesQuotesBackslashesAndNewlines()
    {
        var script = EditorScript.InsertText("it's a \\ test\nline2 \"quoted\"");
        Assert.Equal(
            "window.shiguang.insertText(\"it\\u0027s a \\\\ test\\nline2 \\u0022quoted\\u0022\");",
            script);

        // And the payload round-trips back to the original text.
        var payload = script["window.shiguang.insertText(".Length..^2];
        Assert.Equal("it's a \\ test\nline2 \"quoted\"", JsonSerializer.Deserialize<string>(payload));
    }

    [Fact]
    public void EditorScript_InsertText_KeepsUnicodeReadableAndSafe()
    {
        var script = EditorScript.InsertText("2026年12月8日");
        Assert.StartsWith("window.shiguang.insertText(\"", script);
        var payload = script["window.shiguang.insertText(".Length..^2];
        Assert.Equal("2026年12月8日", JsonSerializer.Deserialize<string>(payload));
    }

    [Fact]
    public void EditorScript_InsertImage_JsonEncodesAllThreeArguments()
    {
        var script = EditorScript.InsertImage("data:image/png;base64,AAA", "image", "attachments/a'b.png");
        Assert.Equal(
            "window.shiguang.insertImage(\"data:image/png;base64,AAA\", \"image\", \"attachments/a\\u0027b.png\");",
            script);
    }

    [Fact]
    public void EditorScript_SetAppearance_PassesFamilyAsJsonAndSizeAsNumber()
    {
        Assert.Equal(
            "window.shiguang.setAppearance(\"Microsoft YaHei UI\", 16);",
            EditorScript.SetAppearance("Microsoft YaHei UI", 16));
    }

    [Fact]
    public void EditorScript_SetContent_JsonEncodesBase64Payload()
    {
        var script = EditorScript.SetContentFromBase64("PHA+PC9wPg==");
        Assert.Equal(
            "window.shiguang.setContentFromBase64(\"PHA\\u002BPC9wPg==\");",
            script);
        var payload = script["window.shiguang.setContentFromBase64(".Length..^2];
        Assert.Equal("PHA+PC9wPg==", JsonSerializer.Deserialize<string>(payload));
    }

    [Fact]
    public void Shell_LoadsWithScriptInlined()
    {
        var shell = EditorShell.LoadShellHtml();
        Assert.Contains("contenteditable=\"true\"", shell);
        Assert.Contains("window.shiguang", shell);
        Assert.DoesNotContain("__SHIGUANG_EDITOR_JS__", shell);
    }

    [Fact]
    public void Shell_BridgeMessageTable_MatchesCSharpContract()
    {
        var jsTable = ExtractJsTable(EditorShell.LoadShellHtml(), "BridgeMessage");
        var csharpTable = ConstTable(typeof(EditorBridgeMessages));
        Assert.Equal(csharpTable, jsTable);
    }

    [Fact]
    public void Shell_EditorCommandTable_MatchesCSharpContract()
    {
        var jsTable = ExtractJsTable(EditorShell.LoadShellHtml(), "EditorCommand");
        var csharpTable = ConstTable(typeof(EditorCommands));
        Assert.Equal(csharpTable, jsTable);
    }

    [Fact]
    public void Shell_ExecHandlers_CoverEveryCommand()
    {
        var shell = EditorShell.LoadShellHtml();
        foreach (var field in typeof(EditorCommands).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            Assert.Contains($"[EditorCommand.{field.Name}]", shell);
        }
    }

    [Fact]
    public void Shell_HostSurface_CoversEveryViewInvocation()
    {
        var shell = EditorShell.LoadShellHtml();
        foreach (var function in new[] { "setContentFromBase64", "getContent", "setAppearance", "setTheme", "exec", "insertText", "insertImage" })
        {
            Assert.Contains($"{function}(", shell);
        }
    }

    private static Dictionary<string, string> ConstTable(Type type)
    {
        return type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .ToDictionary(field => field.Name, field => (string)field.GetValue(null)!);
    }

    private static Dictionary<string, string> ExtractJsTable(string shell, string tableName)
    {
        var match = Regex.Match(
            shell,
            $@"const {tableName} = \{{(?<body>.*?)\}};",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"JS table '{tableName}' not found in the editor shell.");
        var table = new Dictionary<string, string>();
        foreach (Match entry in Regex.Matches(match.Groups["body"].Value, @"(\w+):\s*'([^']*)'"))
        {
            table[entry.Groups[1].Value] = entry.Groups[2].Value;
        }

        return table;
    }
}
