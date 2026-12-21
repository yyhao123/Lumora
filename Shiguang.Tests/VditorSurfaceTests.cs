using System.Reflection;
using System.Text.RegularExpressions;
using Shiguang.App.Views;

namespace Shiguang.Tests;

/// <summary>
/// Vditor surface tests (the production Markdown surface): the
/// shipped page assembles completely offline, its bridge contract
/// matches the C# side, the dirty gate that protects unedited
/// documents behaves, and the shipped lute build round-trips the
/// gold-standard corpus through the wysiwyg serializer (four
/// documents byte-identical, the normalising ones reach a fixed
/// point that cycles 2–3 of three hold byte-for-byte).
/// </summary>
public sealed class VditorSurfaceTests
{
    // ---- Page assembly ---------------------------------------------

    [Fact]
    public void InlinePage_ContainsVendoredScriptsWithoutExternalScriptTags()
    {
        var page = VditorShell.LoadPageHtml();

        // The pre-placed loader ids Vditor short-circuits on.
        Assert.Contains("id=\"vditorLuteScript\"", page);
        Assert.Contains("id=\"vditorIconScript\"", page);
        Assert.Contains("id=\"vditorI18nScriptzh_CN\"", page);
        Assert.Contains("id=\"vditorContentTheme\"", page);

        // The host surface and the dummy asset root (never a network
        // origin — the init script pins cdn to it).
        Assert.Contains("window.shiguangVditor", page);
        Assert.Contains("cdn: 'shiguang-vditor-assets'", page);

        Assert.DoesNotMatch(@"(?m)^\s*<script\b[^>]*\bsrc=", page);
        Assert.DoesNotContain("href=\"index.css\"", page);
    }

    [Fact]
    public void Page_ScriptElements_NoneClosedEarlyByPayload()
    {
        var page = VditorShell.LoadPageHtml();
        // The skeleton declares exactly five script elements; any
        // further literal closing tag would mean a payload closed
        // its element early (lute.min.js ships one inside a string).
        Assert.Equal(5, Regex.Matches(page, "</script>").Count);
        // ...and that payload occurrence survived, escaped.
        Assert.Contains("<\\/script", page);
    }

    [Fact]
    public void Page_OverrideCss_IrHardeningRemoved_WysiwygContainerStyled()
    {
        // The IR wrap hardening was scoped to .vditor-ir; the
        // wysiwyg choice makes those selectors
        // unmatchable, so the rules were removed rather than kept
        // as dead weight — this pins the removal so an IR revert
        // cannot silently resurrect them. It also pins the
        // container styling the wysiwyg surface actually relies
        // on (ink colour, amber caret) and the init script's mode,
        // so the mode choice itself cannot silently drop out.
        var page = VditorShell.LoadPageHtml();

        // Only the hardening's own fingerprints are asserted
        // absent — the vendored index.css legitimately contains
        // its stock .vditor-ir pre.vditor-reset rule; what must
        // be gone is the app-owned !important restatement and its
        // child-combinator selector.
        Assert.DoesNotContain(".vditor-ir pre.vditor-reset > *", page);
        Assert.DoesNotContain("white-space: pre-wrap !important", page);
        Assert.DoesNotContain("overflow-wrap: break-word !important", page);
        Assert.Contains(".vditor-wysiwyg {", page);
        Assert.Contains("mode: 'wysiwyg'", VditorShell.LoadInitScript());
    }

    [Fact]
    public void InitScript_ContainsNoNetworkUrls()
    {
        var init = VditorShell.LoadInitScript();
        Assert.DoesNotContain("http://", init);
        Assert.DoesNotContain("https://", init);
    }

    [Fact]
    public void VendoredMermaidAdapter_UsesStrictModeAndTextFallback()
    {
        var bundle = VditorShell.LoadVendoredAssetText("index.min.js");
        Assert.Contains("securityLevel:\"strict\",altFontFamily:\"sans-serif\"", bundle);
        Assert.DoesNotContain("securityLevel:\"loose\"", bundle);
        Assert.Contains("e.textContent=t,e.title=String(i.message||i)", bundle);
    }

    // ---- Bridge contract -------------------------------------------

    [Fact]
    public void InitScript_BridgeMessageTable_MatchesCSharpContract()
    {
        var jsTable = ExtractJsTable(VditorShell.LoadInitScript(), "BridgeMessage");
        var csharpTable = typeof(VditorBridgeMessages)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .ToDictionary(field => field.Name, field => (string)field.GetValue(null)!);
        Assert.Equal(csharpTable, jsTable);
    }

    [Fact]
    public void VditorScript_GetValue_IsTheDocumentedPull()
    {
        Assert.Equal("window.shiguangVditor.getValue();", VditorScript.GetValue);
    }

    [Fact]
    public void VditorScript_SetContentFromBase64_JsonEncodesPayload()
    {
        var script = VditorScript.SetContentFromBase64("PHA+PC9wPg==");
        Assert.Equal("window.shiguangVditor.setContentFromBase64(\"PHA\\u002BPC9wPg==\");", script);
    }

    [Fact]
    public void VditorScript_SetTheme_UsesTheAppEditorPalette()
    {
        var script = VditorScript.SetTheme(Shiguang.App.Theming.EditorPalette.EyeCare);
        Assert.StartsWith("window.shiguangVditor.setTheme(", script);
        Assert.Contains("\"background\":\"#F3EAD0\"", script);
        Assert.Contains("\"foreground\":\"#38301F\"", script);
    }

    [Fact]
    public void Page_SetTheme_TogglesDarkClass_AndOverridesDarkCssResiduals()
    {
        // Editor-theme incident (2026-12-21): setTheme only swapped
        // palette variables, leaving .vditor--dark and dark.css's
        // hard-coded kbd/linkcard/speech colours in place under a
        // light theme.
        var init = VditorShell.LoadInitScript();
        Assert.Contains("vditor--dark", init);
        Assert.Contains("luminance", init);

        var page = VditorShell.LoadPageHtml();
        Assert.Contains(".vditor-reset kbd", page);
        Assert.Contains(".vditor-linkcard a", page);
        Assert.Contains(".vditor-speech", page);
        Assert.Contains("background-color: var(--sg-vd-panel)", page);
    }

    [Fact]
    public void VditorScript_InsertValue_JsonEscapesQuotesAndNewlines()
    {
        var script = VditorScript.InsertValue("a \"quoted\"\nline");
        Assert.Equal("window.shiguangVditor.insertValue(\"a \\u0022quoted\\u0022\\nline\");", script);
    }

    [Fact]
    public void Page_Toolbar_IsPermanentlySingleRow_AndOpenPanelsReanchor()
    {
        // The full-screen form: the in-page toolbar is one
        // horizontally scrolling row in EVERY state (no class
        // toggle, no keyboard-only variant), so the document owns
        // the page; open dropdown panels are re-anchored to the
        // viewport by the init script so the scroll row cannot
        // clip them.
        var page = VditorShell.LoadPageHtml();
        Assert.Contains(".vditor-toolbar {", page);
        Assert.Contains("flex-wrap: nowrap", page);
        Assert.DoesNotContain("sg-kb-slim", page);
        Assert.DoesNotContain("setKeyboardSlim", page);

        var init = VditorShell.LoadInitScript();
        Assert.Contains("armPanelReanchoring", init);
        Assert.Contains("MutationObserver", init);
        Assert.DoesNotContain("setKeyboardSlim", init);
    }

    [Fact]
    public void InitScript_LongPressPasteGuard_KeepsNativeMenuAlive()
    {
        // Device history 2026-12-21: v1 swallowed the synthetic
        // mousedown/mouseup/click tail and fixed the paste
        // popup (collapsed caret); v2 also swallowed the tail
        // for word selections and restored a collapsed
        // selection from JS — on device that left a highlighted
        // word with no copy button and no handles, because
        // Chromium's floating ActionMode/handles activate from
        // the native gesture completing and a JS-created
        // selection is highlight-only. v3 splits the cases:
        // swallow only a collapsed-caret gesture that never
        // produced a selection; a selection gesture's tail
        // passes to Chromium untouched, with only Vditor's
        // pending popover rebuild cancelled. No programmatic
        // selection restore anywhere. The gesture timeline is
        // reported as diagnostics (metadata only) so a returned
        // log can be read against MainActivity's ActionMode
        // lifecycle lines.
        var init = VditorShell.LoadInitScript();
        Assert.Contains("armLongPressPasteGuard();", init);
        Assert.Contains("clearTimeout(wysiwyg.hlToolbarTimeoutId)", init);
        Assert.Contains("addEventListener('mousedown', swallowGestureTail, true)", init);
        Assert.Contains("addEventListener('mouseup', swallowGestureTail, true)", init);
        Assert.Contains("addEventListener('click', swallowGestureTail, true)", init);
        Assert.Contains("addEventListener('touchcancel', onTouchEnd", init);
        Assert.Contains("heldMs >= 400", init);
        Assert.Contains("document.addEventListener('selectionchange'", init);
        // The split: swallowing requires no selection in this
        // gesture and a currently collapsed caret.
        Assert.Contains("if (!selectionGesture && collapsed)", init);
        Assert.Contains("selectionGesture = true;", init);
        // v2's harmful parts are gone: no snapshot/restore, and
        // the table-reporting listener no longer references the
        // guard's out-of-scope restoringSelection flag.
        Assert.DoesNotContain("snapshotRange", init);
        Assert.DoesNotContain("restoringSelection", init);
        Assert.DoesNotContain("selection.addRange(snapshotRange", init);
        // Diagnostics bridge: metadata only, never diary text.
        Assert.Contains("VditorDiagnostic: 'vditor-diagnostic'", init);
        Assert.Contains("longpress swallow", init);
        Assert.Contains("longpress pass", init);
        // The contextmenu listener itself never preventDefaults:
        // armNativeMenu only records the time, logs, and hides
        // the Vditor popover.
        var guardStart = init.IndexOf("function armLongPressPasteGuard()", StringComparison.Ordinal);
        var guardEnd = init.IndexOf("function applySource", StringComparison.Ordinal);
        Assert.True(guardStart >= 0 && guardEnd > guardStart);
        var guard = init[guardStart..guardEnd];
        var contextMenuLine = guard.IndexOf("'contextmenu'", StringComparison.Ordinal);
        Assert.DoesNotContain("preventDefault", guard[..contextMenuLine].Split("armNativeMenu = source => {")[1]);
    }

    private static Dictionary<string, string> ExtractJsTable(string script, string tableName)
    {
        var match = Regex.Match(
            script,
            $@"const {tableName} = \{{(?<body>.*?)\}};",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"JS table '{tableName}' not found in the init script.");
        var table = new Dictionary<string, string>();
        foreach (Match entry in Regex.Matches(match.Groups["body"].Value, @"(\w+):\s*'([^']*)'"))
        {
            table[entry.Groups[1].Value] = entry.Groups[2].Value;
        }

        return table;
    }

    // ---- Dirty gate --------------------------------------------------

    [Fact]
    public void Sync_FreshDocument_NeverPulls()
    {
        var sync = new VditorDocumentSync();
        Assert.False(sync.IsDirty);
        Assert.False(sync.ShouldPullForSave(isPageReady: true));
    }

    [Fact]
    public void Sync_UserEdit_PullsOnlyWhilePageReady()
    {
        var sync = new VditorDocumentSync();
        sync.NoteContentChanged();
        Assert.True(sync.IsDirty);
        Assert.True(sync.ShouldPullForSave(isPageReady: true));
        Assert.False(sync.ShouldPullForSave(isPageReady: false));
    }

    [Fact]
    public void Sync_ReportsDuringApply_AreNotEdits_AndApplyRebaselines()
    {
        var sync = new VditorDocumentSync();
        sync.NoteContentChanged();
        sync.BeginApply();
        sync.NoteContentChanged();
        sync.EndApply();
        Assert.False(sync.IsDirty);
        Assert.False(sync.ShouldPullForSave(isPageReady: true));
    }

    [Fact]
    public void Sync_Pulled_ClearsDirty_ThenNewEditReArms()
    {
        var sync = new VditorDocumentSync();
        sync.NoteContentChanged();
        sync.NotePulled();
        Assert.False(sync.ShouldPullForSave(isPageReady: true));

        sync.NoteContentChanged();
        Assert.True(sync.ShouldPullForSave(isPageReady: true));
    }

    // ---- Apply verification (blank-editor incident 2026-12-18) -----
    //
    // Opening an old note occasionally showed a loaded Vditor
    // toolbar over an empty body while the word count proved the
    // view-model held the text. The apply was fire-and-forget and
    // the Vditor surface had no NavigationCompleted fallback, so
    // one lost vditor-ready message (or a JS exception inside
    // setValue) consumed the owed apply with nothing retrying.
    // These pin the verification contract; the adapter wiring
    // (NavigationCompleted + ready-before-view-model + bounded
    // delayed re-apply + vditor-apply: diagnostic lines) is
    // device-verified, the sandbox has no WebView.

    [Fact]
    public void ApplyVerification_AcceptsAppliedAndPendingAnswers()
    {
        Assert.True(VditorApplyVerification.IsAccepted("\"applied\""));
        Assert.True(VditorApplyVerification.IsAccepted("\"pending\""));
        Assert.True(VditorApplyVerification.IsPending("\"pending\""));
        Assert.False(VditorApplyVerification.IsPending("\"applied\""));
    }

    [Fact]
    public void ApplyVerification_RejectsMissingOrForeignResults()
    {
        // A JS exception / undefined window.shiguangVditor surfaces
        // as a null or empty InvokeScript result — never accepted.
        Assert.False(VditorApplyVerification.IsAccepted(null));
        Assert.False(VditorApplyVerification.IsAccepted(string.Empty));
        Assert.False(VditorApplyVerification.IsAccepted("undefined"));
    }

    [Fact]
    public void ApplyVerification_NonEmptySourceReadingBackEmpty_Retries()
    {
        Assert.True(VditorApplyVerification.NeedsRetry("你好。", string.Empty));
        Assert.True(VditorApplyVerification.NeedsRetry("你好。", "  \n"));
        Assert.True(VditorApplyVerification.NeedsRetry("你好。", null));
        Assert.False(VditorApplyVerification.NeedsRetry("你好。", "你好。\n"));
        // An empty source legitimately reads back empty.
        Assert.False(VditorApplyVerification.NeedsRetry(string.Empty, string.Empty));
        Assert.False(VditorApplyVerification.NeedsRetry("  ", null));
    }

    [Fact]
    public void ApplyVerification_RetryBudgetIsBounded()
    {
        Assert.True(VditorApplyVerification.ShouldScheduleRetry(1));
        Assert.True(VditorApplyVerification.ShouldScheduleRetry(VditorApplyVerification.MaxRetries));
        Assert.False(VditorApplyVerification.ShouldScheduleRetry(VditorApplyVerification.MaxRetries + 1));
        Assert.False(VditorApplyVerification.ShouldScheduleRetry(0));
    }

    [Fact]
    public void InitScript_SetContent_AnswersAppliedOrPending()
    {
        var init = VditorShell.LoadInitScript();
        Assert.Contains("return 'applied';", init);
        Assert.Contains("return 'pending';", init);
    }

    // ---- Round trip through the shipped lute build -------------------
    //
    // The harness runs the exact lute bytes the app ships under Node
    // (the same engine-level method as the research roundtrip.js):
    // Jint cannot host the GopherJS build — one of lute's
    // dependencies captures a call stack during package init, and
    // its V8-format stack parser crashes on Jint's stack strings
    // before Lute is even defined (verified by stepwise probe; the
    // identical bytes + configuration round-trip correctly under
    // Node and in the research jsdom whole-machine runs).
    //
    // The pipeline is the WYSIWYG serializer pair (Md2VditorDOM /
    // VditorDOM2Md). The earlier numbers ran through the IR pair
    // and are void for this mode (the IR numbers are void for this mode); the assertions
    // below rest on the 2026-12-09 lab re-run of this very harness
    // over the full eight-document corpus, three cycles each:
    //
    //   byte-identical on the first pass: heading / nested-list /
    //     fence / quote-and-mixed;
    //   normalised on the first pass, then fixed: table (pipe table
    //     re-padded to column width, separator row restyled),
    //     task-list ([x] upper-cased to [X] — the only change),
    //     footnote (a four-space continuation line inserted after
    //     the definition), long (the trailing blank line at EOF
    //     folded from two newlines to one);
    //   every document: cycle 2 == cycle 3 byte-for-byte.
    //
    // task-list is INCLUDED here: the whitespace drift that forced
    // its exclusion at IR engine level (raw strings fed back with
    // no browser DOM serialisation) does not occur in the wysiwyg
    // pipeline — the lab run shows a single character-case change,
    // equal length, fixed from the first pass on.
    //
    // If no Node runtime is available the test returns without
    // asserting (the round-trip evidence then rests on the lab
    // record); in the environment this suite is run in, Node is
    // present.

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

    private const string NodeHarness =
        "\"use strict\";" +
        "const fs = require('fs');" +
        "require(process.argv[2]);" +
        "const lute = Lute.New();" +
        "lute.PutEmojis({});" +
        "lute.SetEmojiSite('');" +
        "lute.SetHeadingAnchor(false);" +
        "lute.SetInlineMathAllowDigitAfterOpenMarker(false);" +
        "lute.SetAutoSpace(false);" +
        "lute.SetCallout(true);" +
        "lute.SetInlineMath(true);" +
        "lute.SetToC(false);" +
        "lute.SetFootnotes(true);" +
        "lute.SetFixTermTypo(false);" +
        "lute.SetVditorCodeBlockPreview(true);" +
        "lute.SetVditorMathBlockPreview(true);" +
        "lute.SetSanitize(true);" +
        "lute.SetChineseParagraphBeginningSpace(false);" +
        "lute.SetRenderListStyle(false);" +
        "lute.SetLinkBase('');" +
        "lute.SetLinkPrefix('');" +
        "lute.SetMark(false);" +
        "lute.SetGFMAutoLink(true);" +
        "lute.SetSup(false);" +
        "lute.SetSub(false);" +
        "const corpus = JSON.parse(fs.readFileSync(process.argv[3], 'utf8'));" +
        "const rt = (src) => lute.VditorDOM2Md(lute.Md2VditorDOM(src)).replace(/\u00a0/g, ' ');" +
        "const results = corpus.map(([name, src]) => {" +
        "  const cycle1 = rt(src); const cycle2 = rt(cycle1); const cycle3 = rt(cycle2);" +
        "  return { name, cycle1, cycle2, cycle3 };" +
        "});" +
        "process.stdout.write(JSON.stringify(results));";

    private static string? FindNode()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            if (dir.Length == 0)
            {
                continue;
            }

            var candidate = Path.Combine(dir, "node");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return File.Exists("/usr/bin/node") ? "/usr/bin/node" : null;
    }

    [Fact]
    public void Lute_RoundTrip_Wysiwyg_ByteIdenticalOrFixedPointAcrossThreeCycles()
    {
        var node = FindNode();
        if (node is null)
        {
            // No Node runtime in this environment: the round-trip
            // guard cannot run (see the section comment). The lab
            // record remains the evidence.
            return;
        }

        var corpus = Corpus()
            .Select(row => ((string)row[0], (string)row[1]))
            .ToList();

        var workDir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "shiguang-vditor-rt-" + Guid.NewGuid().ToString("N")));
        try
        {
            var lutePath = Path.Combine(workDir.FullName, "lute.min.js");
            File.WriteAllText(lutePath, VditorShell.LoadVendoredAssetText("lute.min.js"));
            var corpusPath = Path.Combine(workDir.FullName, "corpus.json");
            File.WriteAllText(
                corpusPath,
                System.Text.Json.JsonSerializer.Serialize(corpus.Select(c => new[] { c.Item1, c.Item2 })));
            var harnessPath = Path.Combine(workDir.FullName, "harness.js");
            File.WriteAllText(harnessPath, NodeHarness);

            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = node,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(harnessPath);
            startInfo.ArgumentList.Add(lutePath);
            startInfo.ArgumentList.Add(corpusPath);
            using var process = System.Diagnostics.Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start the Node round-trip harness.");
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            Assert.True(
                process.WaitForExit(120_000), "The Node round-trip harness timed out.");
            Assert.True(
                process.ExitCode == 0,
                $"The Node round-trip harness failed ({process.ExitCode}): {stderr}");

            var results = System.Text.Json.JsonDocument.Parse(stdout).RootElement
                .EnumerateArray()
                .ToDictionary(
                    r => r.GetProperty("name").GetString()!,
                    r => (Cycle1: r.GetProperty("cycle1").GetString()!,
                          Cycle2: r.GetProperty("cycle2").GetString()!,
                          Cycle3: r.GetProperty("cycle3").GetString()!));
            Assert.Equal(corpus.Count, results.Count);
            foreach (var (name, source) in corpus)
            {
                var (cycle1, cycle2, cycle3) = results[name];
                // The approved line for every document: cycles 2–3
                // of three are byte-identical (a fixed point).
                Assert.True(cycle2 == cycle3, $"{name}: cycles 2-3 are not byte-stable.");
                switch (name)
                {
                    case "heading":
                    case "nested-list":
                    case "fence":
                    case "quote-and-mixed":
                        Assert.True(source == cycle1, $"{name}: first pass changed bytes.");
                        break;

                    default: // table / task-list / footnote / long
                        Assert.True(cycle1 == cycle2, $"{name}: not at a fixed point after one pass.");
                        break;
                }
            }
        }
        finally
        {
            workDir.Delete(recursive: true);
        }
    }
}
