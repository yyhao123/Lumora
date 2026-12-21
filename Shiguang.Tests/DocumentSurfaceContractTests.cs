using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Theming;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// Contract tests for the B1 document-surface abstraction
/// (SOLID review): <see cref="DiaryEditorView"/> used to carry
/// all three surfaces' state machines inline, and the one time
/// the duplicated gate boilerplate diverged (a missing
/// DropQueuedScripts on the Vditor gate) queued inserts could
/// land in the next entry. These tests pin the abstraction
/// itself:
///
///  · per-adapter contracts — work requested before any page
///    loads never reaches InvokeScript (the headless WebView has
///    no adapter, so any call would throw the device crash's
///    InvalidOperationException), queued inserts are dropped on
///    entry switches on EVERY surface through the one shared
///    call, the Vditor pull stays dirty-gated, and the native
///    surface's insert/command/history flow runs entirely
///    through its adapter;
///  · the view's selection matrix — shell-agnostic property/mode
///    combinations activate exactly one surface, and the
///    mode-switch prompt hides the WebView panes (native
///    composition occlusion) while the Avalonia-rendered native
///    pane stays.
/// </summary>
public sealed class DocumentSurfaceContractTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    static DocumentSurfaceContractTests()
    {
        ReaderAvaloniaTestHost.EnsureInitialized();
    }

    // ---- Adapter contracts (no page ever loads headless) -------

    [Fact]
    public async Task VditorAdapter_InsertsQueueBehindGate_AndDropClearsThem()
    {
        var host = new FakeSurfaceHost();
        var adapter = new VditorSurfaceAdapter(new NativeWebView(), host, () => true);
        Assert.Equal(DocumentSurfaceKind.Vditor, adapter.Kind);
        Assert.True(adapter.IsReadyForAutoSave);

        await adapter.InsertTextAsync("文字");
        Assert.Equal(1, adapter.PendingScriptCount);

        await adapter.ExecuteCommandAsync(EditorCommands.Divider);
        Assert.Equal(2, adapter.PendingScriptCount);

        // Undo forwards to the page toolbar (mobile keyboard
        // panels, PR #78) and queues behind the gate like inserts.
        await adapter.ExecuteCommandAsync(EditorCommands.Undo);
        Assert.Equal(3, adapter.PendingScriptCount);

        // The B1 regression contract: the drop that was once
        // forgotten on this gate.
        adapter.DropQueuedScripts();
        Assert.Equal(0, adapter.PendingScriptCount);
    }

    [Fact]
    public async Task VditorAdapter_PullForSave_UneditedDocument_LeavesSourceUntouched()
    {
        var editor = CreateEditorViewModel();
        var host = new FakeSurfaceHost { ViewModel = editor };
        var adapter = new VditorSurfaceAdapter(new NativeWebView(), host, () => true);
        try
        {
            editor.LoadEntry(MarkdownEntry("# 标题\n\n原文一字不动。"));
            Assert.Equal("# 标题\n\n原文一字不动。", editor.MarkdownSource);

            // Applies against a page-less WebView are owed, never
            // executed — and the dirty-gated pull must not rewrite
            // an unedited document.
            await adapter.ApplyDocumentAsync();
            await adapter.ApplyAppearanceAsync();
            await adapter.PullContentForSaveAsync();
            Assert.Equal("# 标题\n\n原文一字不动。", editor.MarkdownSource);
        }
        finally
        {
            editor.Dispose();
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    [Fact]
    public async Task RichAdapter_RequestsBeforePageLoad_NeverThrow_AndPullFallsBack()
    {
        var editor = CreateEditorViewModel();
        var host = new FakeSurfaceHost { ViewModel = editor };
        var adapter = new RichTextSurfaceAdapter(new NativeWebView(), host);
        try
        {
            Assert.Equal(DocumentSurfaceKind.RichText, adapter.Kind);
            Assert.False(adapter.IsReadyForAutoSave);

            editor.LoadEntry(RichEntry("<p>富文本原文</p>"));

            // Every request path the view drives, exercised with
            // no page loaded: reaching the end without an
            // InvalidOperationException IS the assertion.
            await adapter.ApplyDocumentAsync();
            await adapter.ApplyAppearanceAsync();
            await adapter.ExecuteCommandAsync(EditorCommands.Bold);
            await adapter.InsertTextAsync("2026-12-09");
            await adapter.InsertImageAsync(new Shiguang.Core.Attachments.EditorImageInsertResult("display", "stored", "photo.png"));
            adapter.DropQueuedScripts();

            await adapter.PullContentForSaveAsync();
            Assert.False(adapter.IsApplyingDocument);
            Assert.Equal("<p>富文本原文</p>", editor.EditorHtml);
        }
        finally
        {
            editor.Dispose();
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    [Fact]
    public async Task NativeAdapter_InsertCommandAndHistory_RunThroughTheAdapter()
    {
        var editor = CreateEditorViewModel();
        var host = new FakeSurfaceHost { ViewModel = editor };
        var textBox = new TextBox { AcceptsReturn = true };
        var adapter = new NativeMarkdownSurfaceAdapter(
            textBox, new NativeWebView(), new Button(), host, () => true, () => true);
        try
        {
            Assert.Equal(DocumentSurfaceKind.NativeMarkdown, adapter.Kind);
            Assert.True(adapter.IsReadyForAutoSave);
            Assert.False(adapter.IsPreviewOn);

            editor.LoadEntry(MarkdownEntry("abc"));
            adapter.ResetHistory();

            // History first. Typing is simulated the way the
            // production binding drives it — the text box changes
            // and the same text lands in the view-model, whose
            // change notification the view forwards to the
            // adapter: two recorded changes, one undo lands on
            // the middle state in BOTH.
            textBox.Text = "abc";
            textBox.Text = "abcd";
            editor.MarkdownSource = "abcd";
            adapter.NoteSourceChanged();
            textBox.Text = "abcde";
            editor.MarkdownSource = "abcde";
            adapter.NoteSourceChanged();
            await adapter.ExecuteCommandAsync(EditorCommands.Undo);
            Assert.Equal("abcd", editor.MarkdownSource);
            Assert.Equal("abcd", textBox.Text);
            await adapter.ExecuteCommandAsync(EditorCommands.Redo);
            Assert.Equal("abcde", editor.MarkdownSource);
            Assert.Equal("abcde", textBox.Text);

            textBox.Text = "hello";
            textBox.SelectionStart = 5;
            textBox.SelectionEnd = 5;
            await adapter.InsertTextAsync("!");
            Assert.Equal("hello!", textBox.Text);

            await adapter.ExecuteCommandAsync(EditorCommands.Divider);
            Assert.Contains("---", textBox.Text);

            // Toolbar actions run through the adapter too.
            textBox.Text = "abcde";
            textBox.SelectionStart = 0;
            textBox.SelectionEnd = 5;
            adapter.ApplyToolbarAction("bold");
            Assert.Equal("**abcde**", textBox.Text);

            // The no-op members of the contract stay no-ops.
            adapter.DropQueuedScripts();
            await adapter.PullContentForSaveAsync();
            await adapter.ApplyDocumentAsync();
            await adapter.ApplyAppearanceAsync();
        }
        finally
        {
            editor.Dispose();
            LocalizationTestHost.ReleaseUiObservers();
        }
    }

    // ---- Selection matrix (real view in a real window) ---------

    [HostedFact]
    public void SelectionMatrix_ExactlyOneSurfacePerCombination()
    {
        RunSync(() =>
        {
            // Vditor preferred + native wired, Markdown entry.
            AssertPanes(
                vditor: true, native: true, MarkdownEntry("# 甲"),
                vditorVisible: true, nativeVisible: false, richVisible: false);
            // Fallback: Vditor off, native wired, Markdown entry.
            AssertPanes(
                vditor: false, native: true, MarkdownEntry("# 乙"),
                vditorVisible: false, nativeVisible: true, richVisible: false);
            // Degenerate: neither Markdown surface, Markdown entry
            // still lands on the rich shell, as before.
            AssertPanes(
                vditor: false, native: false, MarkdownEntry("# 丙"),
                vditorVisible: false, nativeVisible: false, richVisible: true);
            // Rich entries ignore the Markdown switches entirely.
            AssertPanes(
                vditor: true, native: true, RichEntry("<p>富文本</p>"),
                vditorVisible: false, nativeVisible: false, richVisible: true);
        });
    }

    [HostedFact]
    public void HistoryOpen_HidesWebViewPanes_NativePaneStays()
    {
        RunSync(() =>
        {
            // Vditor active: the history panel hides both WebView panes.
            var (view, window, editor) = ShowEditor(
                vditor: true, native: true, MarkdownEntry("# 长内容\n\n正文不少于一句。"));
            try
            {
                editor.OpenHistoryCommand.Execute(null);
                PumpDispatcher(300);
                Assert.True(editor.IsHistoryOpen);
                Assert.False(FindPane(view, "VditorPane").IsEffectivelyVisible);
                Assert.False(FindPane(view, "RichPane").IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
                view.DataContext = null;
                editor.Dispose();
            }

            // Native active: the pane is Avalonia-rendered, so the
            // panel draws above it and the pane stays visible.
            (view, window, editor) = ShowEditor(
                vditor: false, native: true, MarkdownEntry("# 长内容\n\n正文不少于一句。"));
            try
            {
                editor.OpenHistoryCommand.Execute(null);
                PumpDispatcher(300);
                Assert.True(editor.IsHistoryOpen);
                Assert.True(FindPane(view, "NativeMdPane").IsEffectivelyVisible);
                var preview = view.GetVisualDescendants().OfType<NativeWebView>()
                    .Single(webView => webView.Name == "NativeMdPreviewWebView");
                Assert.False(preview.IsEffectivelyVisible);
            }
            finally
            {
                window.Close();
                view.DataContext = null;
                editor.Dispose();
            }

            LocalizationTestHost.ReleaseUiObservers();
        });
    }

    // ---- Helpers -------------------------------------------------

    private sealed class FakeSurfaceHost : IDocumentSurfaceHost
    {
        public DiaryEditorViewModel? ViewModel { get; set; }

        public EditorPalette CurrentPalette => EditorPalette.Dark;
    }

    private static DiaryEditorViewModel CreateEditorViewModel()
    {
        return new DiaryEditorViewModel(
            new FakeDiaryRepository(),
            new FakeDocumentService(),
            new FakeAttachmentStorageService(),
            new FakeSettingsService(),
            new FakeCategoryRepository());
    }

    private static DiaryEntry MarkdownEntry(string source)
    {
        return new DiaryEntry
        {
            Title = "MD 篇",
            Content = source,
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = new DateOnly(2026, 12, 9),
            CreatedAt = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero),
        };
    }

    private static DiaryEntry RichEntry(string html)
    {
        return new DiaryEntry
        {
            Title = "富文本篇",
            Content = html,
            EditorMode = EntryEditorMode.RichText,
            DiaryDate = new DateOnly(2026, 12, 9),
            CreatedAt = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero),
        };
    }

    private static void AssertPanes(
        bool vditor, bool native, DiaryEntry entry,
        bool vditorVisible, bool nativeVisible, bool richVisible)
    {
        var (view, _, editor) = ShowEditor(vditor, native, entry);
        try
        {
            Assert.Equal(vditorVisible, FindPane(view, "VditorPane").IsEffectivelyVisible);
            Assert.Equal(nativeVisible, FindPane(view, "NativeMdPane").IsEffectivelyVisible);
            Assert.Equal(richVisible, FindPane(view, "RichPane").IsEffectivelyVisible);
        }
        finally
        {
            (view.Parent as Window)?.Close();
            view.DataContext = null;
            editor.Dispose();
        }
    }

    private static (DiaryEditorView View, Window Window, DiaryEditorViewModel Editor) ShowEditor(
        bool vditor, bool native, DiaryEntry entry)
    {
        var editor = CreateEditorViewModel();
        var view = new DiaryEditorView
        {
            DataContext = editor,
            UseVditorMarkdownSurface = vditor,
            UseNativeMarkdownSurface = native,
        };
        var window = new Window { Content = view, Width = 800, Height = 700 };
        window.Show();
        PumpDispatcher(300);
        editor.LoadEntry(entry);
        PumpDispatcher(300);
        return (view, window, editor);
    }

    private static Border FindPane(DiaryEditorView view, string name) =>
        view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == name);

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
