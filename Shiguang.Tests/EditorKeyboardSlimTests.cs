using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// View-level probes for the editor page's keyboard-slim mode
/// （编辑页键盘态瘦身方案）: with the soft keyboard up, the page's
/// fixed chrome used to eat over half of the compressed window and
/// squeeze the text surface into a strip. These tests drive the
/// REAL shell through a window-height shrink (the adjustResize
/// signature) and assert the slimming contract: the chip row
/// collapses, the native Markdown toolbar and the insert bar merge
/// into one row with every entry preserved, rich-text mode only
/// loses the chip row, and restoring the height brings everything
/// back. Vditor has a separate full-page layout with optional tools.
/// </summary>
public sealed class EditorKeyboardSlimTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void MarkdownEditor_Shrink_MergesBarsAndCollapsesChips_RestoreBringsAllBack()
    {
        // The merged bar is the native surface's slim form; pin the
        // surface switch for the length of this scenario (the shell
        // default routes Markdown to the Vditor page — that path
        // has its own scenario below).
        var previousSurface = MarkdownSurfaceSelection.PreferVditor;
        MarkdownSurfaceSelection.PreferVditor = false;
        try
        {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 412, 915);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.Markdown);
            PumpDispatcher(900);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);
            Assert.True(fixture.Shell.Editor.DiaryEditor.IsMarkdownMode);

            var chips = FindNamed<ScrollViewer>(view, "MetaChipsScroller");
            var insertBar = FindNamed<Border>(view, "InsertBarBorder");
            var mergedBar = FindNamed<Border>(view, "MergedBarBorder");
            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            var nativeToolbar = FindNamed<Border>(editorView, "NativeMdToolbar");

            // Baseline (keyboard down): everything in its place.
            Assert.True(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);
            Assert.True(nativeToolbar.IsEffectivelyVisible);
            Assert.False(editorView.KeyboardSlim);

            // Keyboard up: the window loses ~43% of its height.
            window.Height = 520;
            PumpDispatcher(500);

            Assert.True(editorView.KeyboardSlim);
            Assert.False(chips.IsEffectivelyVisible);
            Assert.False(insertBar.IsEffectivelyVisible);
            Assert.True(mergedBar.IsEffectivelyVisible);
            Assert.False(nativeToolbar.IsEffectivelyVisible);

            // Checklist, insert group: the merged bar carries the
            // insert bar's commands, same instances, same order —
            // image / attachment / photo / divider / code block /
            // date / time / quick accounting, plus the 8 table buttons (insert table,
            // row above/below, column left/right, delete row,
            // delete column, delete table) — none dropped.
            var originalCommands = insertBar.GetVisualDescendants().OfType<Button>()
                .Where(button => button.Command is not null)
                .Select(button => button.Command)
                .ToList();
            var mergedButtons = mergedBar.GetVisualDescendants().OfType<Button>().ToList();
            var mergedCommands = mergedButtons
                .Where(button => button.Command is not null)
                .Select(button => button.Command)
                .ToList();
            Assert.Equal(16, originalCommands.Count);
            Assert.Equal(originalCommands.Count, mergedCommands.Count);
            for (var i = 0; i < originalCommands.Count; i++)
            {
                Assert.Same(originalCommands[i], mergedCommands[i]);
            }

            // Checklist, format group: every native-toolbar action
            // is present on the merged bar.
            var formatTags = mergedButtons
                .Where(button => button.Tag is string)
                .Select(button => (string)button.Tag!)
                .ToHashSet();
            Assert.Equal(
                new HashSet<string> { "bold", "italic", "heading", "bullet", "quote", "code", "link", "preview" },
                formatTags);

            // The merged Bold button edits the very source the
            // view-model saves, through the hidden toolbar's logic.
            // The format group sits past the insert group in the
            // horizontally scrolling bar, so scroll it into view
            // before the pointer click (as a user's swipe would).
            var textBox = editorView.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "NativeMdTextBox");
            textBox.Text = "重要的事";
            PumpDispatcher(300);
            textBox.SelectionStart = 0;
            textBox.SelectionEnd = 3;
            ScrollMergedBarTo(mergedBar, 300);
            var bold = mergedButtons.Single(button => (button.Tag as string) == "bold");
            ClickButton(window, bold);
            PumpDispatcher(300);
            Assert.Equal("**重要的**事", fixture.Shell.Editor.DiaryEditor.MarkdownSource);

            // The merged preview toggle flips to the read-only
            // preview and back, its label following the state, the
            // source untouched.
            var previewLabel = FindNamed<TextBlock>(mergedBar, "MergedPreviewLabel");
            var labelBefore = previewLabel.Text;
            ScrollMergedBarTo(mergedBar, 900);
            var previewToggle = mergedButtons.Single(button => (button.Tag as string) == "preview");
            ClickButton(window, previewToggle);
            PumpDispatcher(400);
            var preview = editorView.GetVisualDescendants().OfType<NativeWebView>()
                .Single(web => web.Name == "NativeMdPreviewWebView");
            Assert.True(preview.IsEffectivelyVisible);
            Assert.False(textBox.IsEffectivelyVisible);
            Assert.NotEqual(labelBefore, previewLabel.Text);
            ClickButton(window, previewToggle);
            PumpDispatcher(300);
            Assert.True(textBox.IsEffectivelyVisible);
            Assert.Equal(labelBefore, previewLabel.Text);
            Assert.Equal("**重要的**事", fixture.Shell.Editor.DiaryEditor.MarkdownSource);

            // Keyboard down: every bar returns.
            window.Height = 915;
            PumpDispatcher(500);
            Assert.False(editorView.KeyboardSlim);
            Assert.True(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);
            Assert.True(nativeToolbar.IsEffectivelyVisible);

            window.Close();
        });
        }
        finally
        {
            MarkdownSurfaceSelection.PreferVditor = previousSurface;
        }
    }

    [HostedFact]
    public void VditorMarkdownEditor_FillsThePage_AndOpensToolsOnDemand()
    {
        var previousSurface = MarkdownSurfaceSelection.PreferVditor;
        MarkdownSurfaceSelection.PreferVditor = true;
        try
        {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 412, 915);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.Markdown);
            PumpDispatcher(900);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);
            Assert.True(fixture.Shell.Editor.DiaryEditor.IsMarkdownMode);

            var chips = FindNamed<ScrollViewer>(view, "MetaChipsScroller");
            var insertBar = FindNamed<Border>(view, "InsertBarBorder");
            var mergedBar = FindNamed<Border>(view, "MergedBarBorder");
            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.True(editorView.UseVditorMarkdownSurface);
            var vditorPane = FindNamed<Border>(editorView, "VditorPane");
            var tools = FindNamed<Button>(view, "MarkdownToolsToggle");
            var title = FindNamed<TextBox>(view, "MarkdownPageTitle");
            var contentHost = FindNamed<ContentControl>(view, "EditorHost");
            Assert.True(vditorPane.IsEffectivelyVisible);
            Assert.True(title.IsEffectivelyVisible);
            Assert.False(FindNamed<Border>(editorView, "TitleBorder").IsEffectivelyVisible);
            title.Text = "Markdown title";
            PumpDispatcher(100);
            Assert.Equal("Markdown title", fixture.Shell.Editor.DiaryEditor.Title);

            Assert.False(chips.IsEffectivelyVisible);
            Assert.False(insertBar.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);
            Assert.Equal(contentHost.Bounds.Size, vditorPane.Bounds.Size);

            ClickButton(window, tools);
            Assert.True(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.Equal(16, insertBar.GetVisualDescendants().OfType<Button>()
                .Count(button => button.Command is not null && !button.Focusable));

            // Keyboard up (adjustResize shrink): the insert row rides
            // above the keyboard automatically — no "+" tap needed —
            // while the meta chip row stays behind "+".
            window.Height = 520;
            PumpDispatcher(500);
            Assert.False(chips.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            var writingHeight = vditorPane.Bounds.Height;

            // "+" now only adds the meta chip row on top; closing it
            // again must not take the insert row away while the
            // keyboard is still up.
            ClickButton(window, tools);
            Assert.True(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.True(vditorPane.Bounds.Height < writingHeight);
            ClickButton(window, tools);
            Assert.False(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.Equal(writingHeight, vditorPane.Bounds.Height);

            window.Height = 915;
            PumpDispatcher(500);
            Assert.False(chips.IsEffectivelyVisible);
            Assert.False(insertBar.IsEffectivelyVisible);

            window.Close();
        });
        }
        finally
        {
            MarkdownSurfaceSelection.PreferVditor = previousSurface;
        }
    }

    [HostedFact]
    public void RichEditor_Shrink_CollapsesChipsOnly_InsertBarUnchanged()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 412, 915);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.RichText);
            PumpDispatcher(900);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);
            Assert.False(fixture.Shell.Editor.DiaryEditor.IsMarkdownMode);

            var chips = FindNamed<ScrollViewer>(view, "MetaChipsScroller");
            var insertBar = FindNamed<Border>(view, "InsertBarBorder");
            var mergedBar = FindNamed<Border>(view, "MergedBarBorder");
            Assert.True(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);

            window.Height = 520;
            PumpDispatcher(500);

            // Rich text: only the chip row collapses. The insert
            // bar is already a single row and stays put; no merged
            // bar ever appears.
            Assert.False(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);

            window.Height = 915;
            PumpDispatcher(500);
            Assert.True(chips.IsEffectivelyVisible);
            Assert.True(insertBar.IsEffectivelyVisible);
            Assert.False(mergedBar.IsEffectivelyVisible);

            window.Close();
        });
    }

    private static void ScrollMergedBarTo(Border mergedBar, double offsetX)
    {
        var scroller = mergedBar.GetVisualDescendants().OfType<ScrollViewer>().Single();
        scroller.Offset = new Vector(offsetX, 0);
        PumpDispatcher(200);
    }

    private static T FindNamed<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static (MobileMainView View, Window Window) ShowShell(
        MobileShellFixture fixture, double width, double height)
    {
        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = width, Height = height };
        window.Show();
        PumpDispatcher(200);
        return (view, window);
    }

    private static void ClickButton(Window window, Button button)
    {
        var topLeft = button.TranslatePoint(new Point(0, 0), window);
        Assert.NotNull(topLeft);
        var center = new Rect(topLeft.Value, button.Bounds.Size).Center;
        window.MouseDown(center, MouseButton.Left);
        PumpDispatcher(60);
        window.MouseUp(center, MouseButton.Left);
        PumpDispatcher(60);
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
