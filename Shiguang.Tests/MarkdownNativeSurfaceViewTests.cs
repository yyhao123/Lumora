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
/// View-level probes for the native Markdown surface (MDLive
/// fallback): on the mobile shell, a Markdown entry must open on
/// the native pane — not the WebView RichPane — and its toolbar
/// must edit the very source the view-model saves. The WebView
/// channel's on-device failures (blank projection, unreachable
/// activation, dead IME) are exactly what a logic-only suite
/// cannot see, so this instantiates the real shell and drives
/// real pointer input.
/// </summary>
public sealed class MarkdownNativeSurfaceViewTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void MarkdownEntry_NativePaneShown_ToolbarBoldEditsSavedSource()
    {
        // This scenario contracts the NATIVE surface through the
        // real shell; pin the surface switch (the shell default
        // routes Markdown to the Vditor page while the gate runs).
        var previousSurface = MarkdownSurfaceSelection.PreferVditor;
        MarkdownSurfaceSelection.PreferVditor = false;
        try
        {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 390, 800);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.Markdown);
            PumpDispatcher(900);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);
            var editor = fixture.Shell.Editor.DiaryEditor;
            Assert.True(editor.IsMarkdownMode);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.True(editorView.UseNativeMarkdownSurface);
            var nativePane = FindPane(editorView, "NativeMdPane");
            Assert.True(nativePane.IsEffectivelyVisible);
            Assert.False(FindPane(editorView, "RichPane").IsEffectivelyVisible);

            // Type through the real text box: the binding carries the
            // text into the property the save path stores.
            var textBox = editorView.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "NativeMdTextBox");
            textBox.Text = "重要的事";
            PumpDispatcher(300);
            Assert.Equal("重要的事", editor.MarkdownSource);

            // Select the first three characters and hit Bold with a
            // real pointer click.
            textBox.SelectionStart = 0;
            textBox.SelectionEnd = 3;
            var bold = nativePane.GetVisualDescendants().OfType<Button>()
                .Single(button => (button.Content as string) == "B");
            ClickButton(window, bold);
            PumpDispatcher(300);
            Assert.Equal("**重要的**事", editor.MarkdownSource);
            Assert.Equal("**重要的**事", textBox.Text);

            // The preview toggle flips to the read-only WebView half
            // and back without touching the source.
            var toggle = editorView.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "NativeMdPreviewToggle");
            ClickButton(window, toggle);
            PumpDispatcher(400);
            var preview = editorView.GetVisualDescendants().OfType<NativeWebView>()
                .Single(web => web.Name == "NativeMdPreviewWebView");
            Assert.True(preview.IsEffectivelyVisible);
            Assert.False(textBox.IsEffectivelyVisible);
            ClickButton(window, toggle);
            PumpDispatcher(300);
            Assert.True(textBox.IsEffectivelyVisible);
            Assert.Equal("**重要的**事", editor.MarkdownSource);

            window.Close();
        });
        }
        finally
        {
            MarkdownSurfaceSelection.PreferVditor = previousSurface;
        }
    }

    [HostedFact]
    public void RichEntry_OnMobile_KeepsWebViewSurface()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 390, 800);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(DateOnly.FromDateTime(DateTime.Today));
            PumpDispatcher(900);
            Assert.True(fixture.Shell.Editor.IsEditorOpen);
            Assert.False(fixture.Shell.Editor.DiaryEditor.IsMarkdownMode);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.False(FindPane(editorView, "NativeMdPane").IsEffectivelyVisible);
            Assert.True(FindPane(editorView, "RichPane").IsEffectivelyVisible);

            window.Close();
        });
    }

    private static Border FindPane(DiaryEditorView editorView, string name) =>
        editorView.GetVisualDescendants().OfType<Border>().Single(border => border.Name == name);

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
