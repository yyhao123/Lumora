using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Core.Text;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// Tables phase 1 (office #159): the Markdown source transforms,
/// the §四 degradation rules (word count, search plain text, MD
/// export, Markdig pipe tables, reading/preview CSS), the bridge
/// contract on both WebView channels, the three surface adapters'
/// table commands, and the view-level entry points (desktop Insert
/// menu, mobile insert bar, caret-driven visibility).
/// </summary>
public sealed class TablesPhase1Tests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private const string Table3X3 =
        "正文\n\n| 姓名 | 数字 |\n| --- | --- |\n| 张三 | 12 |\n| 李四 | 34 |\n\n尾巴";

    // ---- Markdown source transforms ------------------------------

    [Fact]
    public void TableEditing_Skeleton_IsThreeRowsThreeColumns()
    {
        Assert.Equal(
            "|  |  |  |\n| --- | --- | --- |\n|  |  |  |\n|  |  |  |",
            MarkdownTableEditing.Skeleton);
    }

    [Fact]
    public void TableEditing_InsertTable_PlacesCaretInFirstHeaderCell()
    {
        var ok = MarkdownTableEditing.TryInsertTable("前言", 2, out var next, out var caret);
        Assert.True(ok);
        Assert.Equal("前言\n\n|  |  |  |\n| --- | --- | --- |\n|  |  |  |\n|  |  |  |\n\n", next);
        Assert.Equal(6, caret);
        Assert.StartsWith(" |  |", next[caret..]);
    }

    [Fact]
    public void TableEditing_IsCaretInTable_FollowsRowsAndSeparator()
    {
        Assert.False(MarkdownTableEditing.IsCaretInTable(Table3X3, 0));
        Assert.True(MarkdownTableEditing.IsCaretInTable(Table3X3, Table3X3.IndexOf("12", StringComparison.Ordinal)));
        Assert.True(MarkdownTableEditing.IsCaretInTable(Table3X3, Table3X3.IndexOf("---", StringComparison.Ordinal)));
        Assert.False(MarkdownTableEditing.IsCaretInTable(Table3X3, Table3X3.IndexOf("尾巴", StringComparison.Ordinal)));
        Assert.False(MarkdownTableEditing.IsCaretInTable("没有表格的正文", 3));
    }

    [Fact]
    public void TableEditing_InsertRowBelow_AddsEmptyRowUnderCaretRow()
    {
        var caret = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryInsertRowBelow(Table3X3, caret, out var next, out var newCaret));
        Assert.Equal(
            "正文\n\n| 姓名 | 数字 |\n| --- | --- |\n| 张三 | 12 |\n|  |  |\n| 李四 | 34 |\n\n尾巴",
            next);
        Assert.StartsWith(" |  |", next[newCaret..]);
    }

    [Fact]
    public void TableEditing_InsertRowAbove_AddsEmptyRowOverCaretRow()
    {
        var caret = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryInsertRowAbove(Table3X3, caret, out var next, out _));
        Assert.Equal(
            "正文\n\n| 姓名 | 数字 |\n| --- | --- |\n|  |  |\n| 张三 | 12 |\n| 李四 | 34 |\n\n尾巴",
            next);
    }

    [Fact]
    public void TableEditing_InsertColumnRight_AddsEmptyColumn()
    {
        var caret = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryInsertColumnRight(Table3X3, caret, out var next, out _));
        Assert.Equal(
            "正文\n\n| 姓名 | 数字 |  |\n| --- | --- | --- |\n| 张三 | 12 |  |\n| 李四 | 34 |  |\n\n尾巴",
            next);
    }

    [Fact]
    public void TableEditing_InsertColumnLeft_AddsEmptyColumnBefore()
    {
        var caret = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryInsertColumnLeft(Table3X3, caret, out var next, out _));
        Assert.Equal(
            "正文\n\n| 姓名 |  | 数字 |\n| --- | --- | --- |\n| 张三 |  | 12 |\n| 李四 |  | 34 |\n\n尾巴",
            next);
    }

    [Fact]
    public void TableEditing_DeleteRow_RemovesCaretRow_AndCaretLandsOnNextRow()
    {
        var caret = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryDeleteRow(Table3X3, caret, out var next, out var newCaret));
        Assert.Equal(
            "正文\n\n| 姓名 | 数字 |\n| --- | --- |\n| 李四 | 34 |\n\n尾巴",
            next);
        Assert.StartsWith("李四", next[newCaret..]);
    }

    [Fact]
    public void TableEditing_DeleteColumn_RemovesCaretColumn()
    {
        var caret = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryDeleteColumn(Table3X3, caret, out var next, out var newCaret));
        Assert.Equal(
            "正文\n\n| 姓名 |\n| --- |\n| 张三 |\n| 李四 |\n\n尾巴",
            next);
        Assert.StartsWith("张三", next[newCaret..]);
    }

    [Fact]
    public void TableEditing_DeleteTable_RemovesOnlyTheCaretTable()
    {
        var two = Table3X3 + "\n\n| x | y |\n| --- | --- |\n| 1 | 2 |";
        var caret = two.LastIndexOf("| 1 |", StringComparison.Ordinal) + 2;
        Assert.True(MarkdownTableEditing.TryDeleteTable(two, caret, out var next, out _));
        Assert.Equal(Table3X3 + "\n\n", next);
    }

    [Fact]
    public void TableEditing_DeleteHeaderRow_PromotesFirstBodyRow()
    {
        const string oneBodyRow = "| a | b |\n| --- | --- |\n| 1 | 2 |";
        var caret = oneBodyRow.IndexOf("a", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryDeleteRow(oneBodyRow, caret, out var next, out var newCaret));
        Assert.Equal("| 1 | 2 |\n| --- | --- |", next);
        Assert.StartsWith("1", next[newCaret..]);
    }

    [Fact]
    public void TableEditing_DeleteLastBodyRow_LeavesHeaderOnlyTable()
    {
        const string oneBodyRow = "| a | b |\n| --- | --- |\n| 1 | 2 |";
        var caret = oneBodyRow.IndexOf("1", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryDeleteRow(oneBodyRow, caret, out var next, out var newCaret));
        Assert.Equal("| a | b |\n| --- | --- |", next);
        Assert.StartsWith("a", next[newCaret..]);
    }

    [Fact]
    public void TableEditing_DegenerateDeletes_RemoveTheWholeTable()
    {
        // Only the sole remaining row, or the only column, leaves
        // no valid table behind.
        const string headerOnly = "| a | b |\n| --- | --- |";
        var caret = headerOnly.IndexOf("a", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryDeleteRow(headerOnly, caret, out var next, out _));
        Assert.Equal(string.Empty, next);

        const string oneColumn = "| a |\n| --- |\n| 1 |\n| 2 |";
        caret = oneColumn.IndexOf("1", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.TryDeleteColumn(oneColumn, caret, out next, out _));
        Assert.Equal(string.Empty, next);
    }

    [Fact]
    public void TableEditing_EscapedPipe_DoesNotSplitACell()
    {
        const string source = "| a \\| b | c |\n| --- | --- |\n| x | y |";
        var caret = source.IndexOf("c", StringComparison.Ordinal);
        Assert.True(MarkdownTableEditing.IsCaretInTable(source, caret));
        Assert.True(MarkdownTableEditing.TryDeleteColumn(source, caret, out var next, out _));
        Assert.Contains("| a \\| b |", next);
        Assert.DoesNotContain("| c |", next);
    }

    [Fact]
    public void TableEditing_OperationsOutsideATable_AreNoOps()
    {
        Assert.False(MarkdownTableEditing.TryInsertRowBelow("plain text", 3, out _, out _));
        Assert.False(MarkdownTableEditing.TryDeleteTable("plain text", 3, out _, out _));
    }

    // ---- Degradation: word count / plain text ---------------------

    [Fact]
    public void WordCount_TableCells_DoNotGlue()
    {
        const string html = "<p>前言</p><table><tbody>"
            + "<tr><td>12</td><td>34</td></tr>"
            + "<tr><td>你好</td><td>world</td></tr>"
            + "</tbody></table>";
        // 前言(2) + 12(1) + 34(1) + 你好(2) + world(1) = 7; glued
        // cells would give 6. The plain text keeps the cells as
        // separate whitespace-delimited tokens.
        Assert.Equal(7, TextStatistics.CountWords(html));
        var plain = TextStatistics.ToPlainText(html);
        Assert.Equal(
            new[] { "前言", "12", "34", "你好", "world" },
            plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void EditorStatus_TableCells_UseTheSameRule()
    {
        var service = new EditorDocumentService(new StorageOptions(NewDatabasePath()));
        const string html = "<table><tr><td>12</td><td>34</td></tr></table>";
        Assert.Equal(2, service.GetStatus(html, false).WordCount);
        Assert.Equal(2, service.GetStatus("<p>hello world</p>", false).WordCount);
    }

    // ---- Degradation: Markdown export -----------------------------

    [Fact]
    public void Exporter_TableBecomesPipeTable_WithHeaderSeparatorAndEmptyCells()
    {
        const string html = "<table><thead><tr><th>姓名</th><th>数字</th></tr></thead><tbody>"
            + "<tr><td>张三</td><td>12</td></tr>"
            + "<tr><td>李四</td><td></td></tr>"
            + "</tbody></table>";
        var markdown = EntryMarkdownExporter.ConvertBody(html);
        Assert.Contains("| 姓名 | 数字 |", markdown);
        Assert.Contains("| --- | --- |", markdown);
        Assert.Contains("| 张三 | 12 |", markdown);
        Assert.Contains("| 李四 |  |", markdown);
    }

    [Fact]
    public void Exporter_FirstRowIsHeader_EvenWithoutTh()
    {
        const string html = "<table><tr><td>姓名</td><td>数字</td></tr>"
            + "<tr><td>张三</td><td>12</td></tr></table>";
        var markdown = EntryMarkdownExporter.ConvertBody(html);
        Assert.Contains("| 姓名 | 数字 |", markdown);
        Assert.Contains("| --- | --- |", markdown);
    }

    [Fact]
    public void Exporter_CellPipesAreEscaped_AndInlineFormattingSurvives()
    {
        const string html = "<table><tr><td>a|b</td><td><strong>粗</strong></td></tr>"
            + "<tr><td>x</td><td>y</td></tr></table>";
        var markdown = EntryMarkdownExporter.ConvertBody(html);
        Assert.Contains("a\\|b", markdown);
        Assert.Contains("**粗**", markdown);
    }

    // ---- Degradation: Markdig + reading/preview CSS ---------------

    [Fact]
    public void Markdig_PipeTables_RenderAsHtmlTables()
    {
        var renderer = new MarkdownRenderService();
        var fragment = renderer.RenderPreview("| a | b |\n| --- | --- |\n| 1 | 2 |\n");
        Assert.Contains("<table", fragment);
        Assert.Contains("1", fragment);
    }

    [Fact]
    public void ReadingAndPreviewDocuments_CarryTableCss()
    {
        var document = HtmlDocumentBuilder.BuildReadingDocument(
            "<table><tr><td>x</td></tr></table>", EditorPalette.Dark, "Default", 15);
        Assert.Contains("max-width: 100%", document);
        Assert.Contains("word-break: break-word", document);
    }

    [Fact]
    public void RichShell_CarriesTableCss()
    {
        var shell = EditorShell.LoadShellHtml();
        Assert.Contains("#editor table {", shell);
        Assert.Contains("max-width: 100%", shell);
    }

    // ---- Regression nails: stored bytes ---------------------------

    [Fact]
    public void Normalize_TableHtml_RoundTripsByteIdentical()
    {
        var service = new EditorDocumentService(new StorageOptions(NewDatabasePath()));
        const string tableHtml = "<p>前言</p><table><tbody>"
            + "<tr><td>12</td><td>34</td></tr>"
            + "<tr><td>你好</td><td>world</td></tr>"
            + "</tbody></table><p>尾巴</p>";
        Assert.Equal(tableHtml, service.NormalizeStoredHtml(tableHtml));
        Assert.Equal(tableHtml, service.ToEditableHtml(tableHtml));
        Assert.Equal("<p>旧文</p>", service.NormalizeStoredHtml("<p>旧文</p>"));
        Assert.Equal("<p>旧文</p>", service.ToEditableHtml("<p>旧文</p>"));
    }

    // ---- Bridge contract ------------------------------------------

    [Fact]
    public void Bridge_RichTableCommands_EncodeThroughExec()
    {
        Assert.Equal(
            "window.shiguang.exec(\"insert-table\");",
            EditorScript.Exec(EditorCommands.TableInsert));
        Assert.Equal(
            "window.shiguang.exec(\"delete-table\");",
            EditorScript.Exec(EditorCommands.TableDelete));
        Assert.Equal("window.shiguang.isCaretInTable();", EditorScript.IsCaretInTable);
    }

    [Fact]
    public void Bridge_VditorTableOp_EncodesThroughTableOp()
    {
        Assert.Equal(
            "window.shiguangVditor.tableOp(\"row-below\");",
            VditorScript.TableOp("row-below"));
        Assert.Equal("window.shiguangVditor.isCaretInTable();", VditorScript.IsCaretInTable);
    }

    [Fact]
    public void Bridge_JsSides_CarryTheTableSurface()
    {
        var shell = EditorShell.LoadShellHtml();
        Assert.Contains("isCaretInTable(", shell);
        Assert.Contains("[EditorCommand.TableInsert]", shell);
        Assert.Contains("[EditorCommand.TableDelete]", shell);

        var init = VditorShell.LoadInitScript();
        Assert.Contains("tableOp(", init);
        Assert.Contains("vditor-selection-changed", init);
        Assert.Contains("isCaretInTable(", init);
    }

    // ---- Surface contracts (headless: no page ever loads) ---------

    [Fact]
    public async Task RichAdapter_TableCommands_BeforePageLoad_DoNotThrow_AndInTableIsFalse()
    {
        var adapter = new RichTextSurfaceAdapter(new NativeWebView(), new FakeSurfaceHost());
        foreach (var command in new[]
        {
            EditorCommands.TableInsert, EditorCommands.TableRowAbove, EditorCommands.TableRowBelow,
            EditorCommands.TableColumnLeft, EditorCommands.TableColumnRight,
            EditorCommands.TableRowDelete, EditorCommands.TableColumnDelete, EditorCommands.TableDelete
        })
        {
            await adapter.ExecuteCommandAsync(command);
        }

        Assert.False(await adapter.IsCaretInTableAsync());
    }

    [Fact]
    public async Task VditorAdapter_TableCommands_QueueBehindGate_AndDropClearsThem()
    {
        var adapter = new VditorSurfaceAdapter(new NativeWebView(), new FakeSurfaceHost(), () => true);
        await adapter.ExecuteCommandAsync(EditorCommands.TableInsert);
        Assert.Equal(1, adapter.PendingScriptCount);
        await adapter.ExecuteCommandAsync(EditorCommands.TableRowBelow);
        Assert.Equal(2, adapter.PendingScriptCount);
        await adapter.ExecuteCommandAsync(EditorCommands.TableDelete);
        Assert.Equal(3, adapter.PendingScriptCount);
        Assert.False(await adapter.IsCaretInTableAsync());

        adapter.DropQueuedScripts();
        Assert.Equal(0, adapter.PendingScriptCount);
    }

    [Fact]
    public async Task NativeAdapter_TableCommands_TransformSource_AndCaretStateFollows()
    {
        var textBox = new TextBox();
        var adapter = new NativeMarkdownSurfaceAdapter(
            textBox, new NativeWebView(), new Button(), new FakeSurfaceHost(), () => true, () => true);
        var states = new List<bool>();
        adapter.TableStateChanged += (_, inTable) => states.Add(inTable);

        textBox.Text = Table3X3;
        textBox.CaretIndex = Table3X3.IndexOf("12", StringComparison.Ordinal);
        Assert.Single(states);
        Assert.True(states[0]);
        Assert.True(await adapter.IsCaretInTableAsync());

        await adapter.ExecuteCommandAsync(EditorCommands.TableRowBelow);
        Assert.Contains("|  |  |", textBox.Text);
        Assert.Single(states);

        textBox.CaretIndex = 0;
        Assert.Equal(2, states.Count);
        Assert.True(states[0]);
        Assert.False(states[1]);
        Assert.False(await adapter.IsCaretInTableAsync());

        var before = textBox.Text;
        await adapter.ExecuteCommandAsync(EditorCommands.TableRowBelow);
        Assert.Equal(before, textBox.Text);

        textBox.CaretIndex = textBox.Text!.IndexOf("12", StringComparison.Ordinal);
        Assert.Equal(3, states.Count);
        Assert.True(states[2]);
    }

    [Fact]
    public async Task NativeAdapter_InsertTable_AddsSkeleton_AndDeleteTable_RemovesIt()
    {
        var textBox = new TextBox();
        var adapter = new NativeMarkdownSurfaceAdapter(
            textBox, new NativeWebView(), new Button(), new FakeSurfaceHost(), () => true, () => true);
        textBox.Text = "前言";
        textBox.CaretIndex = 2;
        await adapter.ExecuteCommandAsync(EditorCommands.TableInsert);
        Assert.Contains(MarkdownTableEditing.Skeleton, textBox.Text);
        Assert.True(await adapter.IsCaretInTableAsync());

        await adapter.ExecuteCommandAsync(EditorCommands.TableDelete);
        Assert.DoesNotContain("|", textBox.Text);
        Assert.False(await adapter.IsCaretInTableAsync());
    }

    // ---- View level ------------------------------------------------

    [HostedFact]
    public void NativeSurface_ViewReportsCaretTableState_AndCommandsRunThroughTheView()
    {
        var previousSurface = MarkdownSurfaceSelection.PreferVditor;
        MarkdownSurfaceSelection.PreferVditor = false;
        try
        {
            RunSync(() =>
            {
                var fixture = MobileShellFixture.Create();
                var (view, window) = ShowMobileShell(fixture, 390, 800);

                _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                    DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.Markdown);
                PumpDispatcher(900);
                Assert.True(fixture.Shell.Editor.IsEditorOpen);
                var editor = fixture.Shell.Editor.DiaryEditor;
                Assert.True(editor.IsMarkdownMode);

                var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
                var textBox = editorView.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => box.Name == "NativeMdTextBox");
                textBox.Text = Table3X3;
                PumpDispatcher(300);
                Assert.Contains("| 张三 | 12 |", editor.MarkdownSource);

                textBox.CaretIndex = textBox.Text!.IndexOf("12", StringComparison.Ordinal);
                PumpDispatcher(100);
                Assert.True(editorView.IsCaretInTable);
                Assert.True(editor.IsCaretInTable);

                textBox.CaretIndex = 0;
                PumpDispatcher(100);
                Assert.False(editorView.IsCaretInTable);
                Assert.False(editor.IsCaretInTable);

                // Insert at the caret, then delete the table the
                // same way the insert bar does: through the
                // view-model's one command channel.
                editor.RequestEditorCommand(EditorCommands.TableInsert);
                PumpDispatcher(200);
                Assert.Contains(MarkdownTableEditing.Skeleton, editor.MarkdownSource);

                textBox.CaretIndex = textBox.Text!.IndexOf("---", StringComparison.Ordinal);
                PumpDispatcher(100);
                Assert.True(editor.IsCaretInTable);
                editor.RequestEditorCommand(EditorCommands.TableDelete);
                PumpDispatcher(200);
                Assert.DoesNotContain(MarkdownTableEditing.Skeleton, editor.MarkdownSource);

                window.Close();
            });
        }
        finally
        {
            MarkdownSurfaceSelection.PreferVditor = previousSurface;
        }
    }

    [HostedFact]
    public void DesktopInsertMenu_TableSubmenu_Exists_AndOpItemsFollowCaretState()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowDesktopShell(fixture);

            var menuItems = view.GetLogicalDescendants().OfType<MenuItem>().ToList();
            var insertItem = menuItems.Single(item =>
                ReferenceEquals(item.Command, fixture.Shell.InsertTableCommand));
            var submenu = menuItems.Single(item =>
                item.Items.OfType<MenuItem>().Contains(insertItem));
            var opItems = submenu.Items.OfType<MenuItem>()
                .Where(item => !ReferenceEquals(item.Command, fixture.Shell.InsertTableCommand))
                .ToList();
            Assert.Equal(7, opItems.Count);
            Assert.Single(submenu.Items.OfType<Separator>());
            Assert.All(opItems, item => Assert.False(item.IsVisible));

            // The view pushes the state onto the view-model; the
            // menu binds that one flag.
            fixture.Shell.DiaryEditor.IsCaretInTable = true;
            PumpDispatcher(200);
            Assert.All(opItems, item => Assert.True(item.IsVisible));

            window.Close();
        });
    }

    private sealed class FakeSurfaceHost : IDocumentSurfaceHost
    {
        public DiaryEditorViewModel? ViewModel { get; set; }

        public EditorPalette CurrentPalette => EditorPalette.Dark;
    }

    private static string NewDatabasePath() =>
        Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "shiguang.db");

    private static (MobileMainView View, Window Window) ShowMobileShell(
        MobileShellFixture fixture, double width, double height)
    {
        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = width, Height = height };
        window.Show();
        PumpDispatcher(200);
        return (view, window);
    }

    private static (MainView View, Window Window) ShowDesktopShell(DesktopShellFixture fixture)
    {
        var view = new MainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 1600, Height = 900 };
        window.Show();
        PumpDispatcher(300);
        return (view, window);
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void PumpDispatcher(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
