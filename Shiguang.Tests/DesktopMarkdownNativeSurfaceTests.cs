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
/// View-level probes for the desktop Markdown surface switch: the
/// WebView live-render channel rendered blocks on desktop that
/// accepted no input at all (user report after PR #26 — the
/// channel had never passed verification on any host), so the
/// desktop shell now opts into the same native surface the mobile
/// shell's on-device acceptance verified. These probes instantiate
/// the REAL desktop <see cref="MainView"/> on the production object
/// graph and assert the editor that comes out of it is a
/// native-surface host, that a Markdown entry opens on the native
/// pane with working input, that the desktop insert commands land
/// as Markdown syntax in the saved source (never in the hidden
/// WebView), that the Edit menu's undo reaches the text box — and
/// that rich-text entries keep the WebView surface untouched.
/// </summary>
public sealed class DesktopMarkdownNativeSurfaceTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private const string MdSource = "# 桌面 MD\n\n第一段。";

    [HostedFact]
    public void DesktopEditor_IsNativeSurfaceHost_MdEntryOpensOnNativePane_TypingReachesSource()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            SeedMarkdownEntry(fixture, DateOnly.FromDateTime(DateTime.Today));
            OpenFirstEntry(fixture);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.True(editorView.UseNativeMarkdownSurface);
            Assert.True(fixture.Shell.DiaryEditor.IsMarkdownMode);

            // The native pane is the visible document surface; the
            // WebView RichPane is not, and the WebView-driven format
            // bar hides (the native surface carries its own toolbar).
            Assert.True(FindPane(editorView, "NativeMdPane").IsEffectivelyVisible);
            Assert.False(FindPane(editorView, "RichPane").IsEffectivelyVisible);
            var formatBar = editorView.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "FormatBar");
            Assert.False(formatBar.IsEffectivelyVisible);

            // The source arrived verbatim, and typing through the
            // real text box flows into the property the save path
            // stores — the input path whose absence on the WebView
            // channel is the whole reason for this switch.
            var textBox = editorView.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "NativeMdTextBox");
            Assert.Equal(MdSource, textBox.Text);
            textBox.CaretIndex = textBox.Text.Length;
            window.KeyTextInput("续");
            PumpUntil(
                () => fixture.Shell.DiaryEditor.MarkdownSource.EndsWith("续"),
                "typed text to reach the Markdown source");

            window.Close();
        });
    }

    [HostedFact]
    public void DesktopInsertCommands_InNativeMode_WriteMarkdownSyntax_AndUndoReachesTextBox()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            SeedMarkdownEntry(fixture, DateOnly.FromDateTime(DateTime.Today));
            OpenFirstEntry(fixture);
            var editor = fixture.Shell.DiaryEditor;
            Assert.True(editor.IsMarkdownMode);

            // The exact calls the desktop Insert menu commands make
            // after the picker returns (MainViewModel.InsertImage /
            // InsertAttachment): on a native-surface host they must
            // land as Markdown syntax in the source, not as scripts
            // into the hidden WebView.
            _ = editor.InsertImageFromFileAsync([1, 2, 3], "photo.png");
            PumpUntil(
                () => editor.MarkdownSource.Contains("![image](attachments/"),
                "the image insert to land as Markdown syntax");

            _ = editor.InsertAttachmentFromFileAsync([4, 5], "report.pdf");
            PumpUntil(
                () => editor.MarkdownSource.Contains("[附件: report.pdf](attachments/"),
                "the attachment insert to land as Markdown syntax");

            // The desktop Edit menu's undo (MainViewModel.Undo →
            // RequestEditorCommand) must reach the native text box's
            // undo stack and take the attachment insert back out.
            editor.RequestEditorCommand(EditorCommands.Undo);
            PumpUntil(
                () => !editor.MarkdownSource.Contains("[附件: report.pdf]"),
                "undo to remove the attachment insert");
            Assert.Contains("![image](attachments/", editor.MarkdownSource);

            window.Close();
        });
    }

    [HostedFact]
    public void DesktopRichEntry_KeepsWebViewSurface_AndFormatBar()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            fixture.SeedEntry(DateOnly.FromDateTime(DateTime.Today), "富文本篇");
            OpenFirstEntry(fixture);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.True(editorView.UseNativeMarkdownSurface);
            Assert.False(fixture.Shell.DiaryEditor.IsMarkdownMode);
            Assert.False(FindPane(editorView, "NativeMdPane").IsEffectivelyVisible);
            Assert.True(FindPane(editorView, "RichPane").IsEffectivelyVisible);
            var formatBar = editorView.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "FormatBar");
            Assert.True(formatBar.IsEffectivelyVisible);

            window.Close();
        });
    }

    private static void SeedMarkdownEntry(DesktopShellFixture fixture, DateOnly date)
    {
        var now = DateTimeOffset.Now;
        fixture.DiaryRepository.Entries.Add(new DiaryEntry
        {
            Title = "桌面 MD 篇",
            Content = MdSource,
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = date,
            WordCount = 8,
            CreatedAt = now,
            UpdatedAt = now
        });
    }

    /// <summary>Reloads the list from the store and opens the first grouped row through the production command.</summary>
    private static void OpenFirstEntry(DesktopShellFixture fixture)
    {
        fixture.Shell.DiaryList.LoadAsync().GetAwaiter().GetResult();
        PumpUntil(
            () => fixture.Shell.EntryGroups.Sum(group => group.Items.Count) == 1,
            "the seeded entry to land in the grouped list");
        var item = fixture.Shell.EntryGroups[0].Items[0];
        fixture.Shell.OpenEntryListItemCommand.Execute(item);
        PumpUntil(
            () => fixture.Shell.DiaryEditor.HasEntry,
            "the editor to load the opened entry");
        PumpDispatcher(600);
    }

    private static Border FindPane(DiaryEditorView editorView, string name) =>
        editorView.GetVisualDescendants().OfType<Border>().Single(border => border.Name == name);

    private static (MainView View, Window Window) ShowShell(DesktopShellFixture fixture)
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

    private static void PumpUntil(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out waiting for {description}.");
            }

            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
