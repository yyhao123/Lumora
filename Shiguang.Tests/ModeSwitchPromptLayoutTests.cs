using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// View-level probes for the mode-switch confirmation prompt
/// (blocking user report, S23 Ultra, MDLive B1): tapping the
/// Markdown chip opened the prompt, but the card rendered as a
/// near-full-screen blank slab — the prompt text was visible only
/// as fragments at the extreme screen edges and the confirm button
/// showed just its last glyph, so Markdown mode could not be
/// entered at all.
///
/// Root cause, two layers (see the layout-contract comment in
/// DiaryEditorView.axaml and ApplyModeSwitchPromptOverlayState):
/// the card had a fixed Width=440 — wider than the phone's DIP
/// viewport (≈411) — so centered it spilled off both edges with
/// no margin constraint and no internal scrolling; and the blank
/// native WebView surface (SgEditorBackground, #2F3335 in the
/// screenshot's pixel samples) is composited above the
/// Avalonia-drawn overlay on Android, painting over the card's
/// middle. The old F/D suites only ever asserted the conversion
/// LOGIC, never the prompt's geometry.
///
/// These scenarios instantiate the REAL views (the mobile shell,
/// and the bare editor view at a narrow desktop-window size, since
/// both shells share DiaryEditorView) and assert the prompt's
/// on-screen geometry in both switch directions.
/// </summary>
public sealed class ModeSwitchPromptLayoutTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void Prompt_RichToMarkdown_NarrowPhone_CardInsideViewport_ButtonsReachable()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 360, 740);

            OpenEditorWithContent(fixture);
            var editor = fixture.Shell.Editor.DiaryEditor;
            Assert.False(editor.IsMarkdownMode);

            fixture.Shell.Editor.SwitchEditorModeCommand.Execute(null);
            PumpDispatcher(400);
            Assert.True(editor.IsModeSwitchPromptOpen);
            Assert.False(string.IsNullOrEmpty(editor.ModeSwitchPromptText));

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            AssertPromptGeometry(editorView, window, editor);

            // Cancel closes the prompt with zero side effects and
            // restores the document surface.
            ClickButton(window, FindPromptButton(editorView, editor.CancelModeSwitchCommand));
            PumpDispatcher(300);
            Assert.False(editor.IsModeSwitchPromptOpen);
            Assert.False(editor.IsMarkdownMode);
            Assert.True(FindRichPane(editorView).IsEffectivelyVisible);

            window.Close();
        });
    }

    [HostedFact]
    public void Prompt_MarkdownToRich_NarrowPhone_CardInsideViewport_ButtonsReachable()
    {
        // The conversion leg below lands on the NATIVE Markdown
        // pane and asserts exactly that; pin the surface switch
        // (the shell default routes Markdown to the Vditor page
        // while the gate runs). The prompt geometry itself is
        // shared by every surface.
        var previousSurface = MarkdownSurfaceSelection.PreferVditor;
        MarkdownSurfaceSelection.PreferVditor = false;
        try
        {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 360, 740);

            OpenEditorWithContent(fixture);
            var editor = fixture.Shell.Editor.DiaryEditor;
            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();

            // Convert to Markdown through the real prompt first.
            fixture.Shell.Editor.SwitchEditorModeCommand.Execute(null);
            PumpDispatcher(400);
            Assert.True(editor.IsModeSwitchPromptOpen);
            ClickButton(window, FindPromptButton(editorView, editor.ConfirmModeSwitchCommand));
            PumpDispatcher(400);
            Assert.False(editor.IsModeSwitchPromptOpen);
            Assert.True(editor.IsMarkdownMode);
            Assert.True(FindNativeMdPane(editorView).IsEffectivelyVisible);
            Assert.False(FindRichPane(editorView).IsEffectivelyVisible);

            // Now the reverse direction's prompt (Markdown → rich
            // text) must satisfy the same geometry contract.
            fixture.Shell.Editor.SwitchEditorModeCommand.Execute(null);
            PumpDispatcher(400);
            Assert.True(editor.IsModeSwitchPromptOpen);
            AssertPromptGeometry(editorView, window, editor);

            ClickButton(window, FindPromptButton(editorView, editor.CancelModeSwitchCommand));
            PumpDispatcher(300);
            Assert.False(editor.IsModeSwitchPromptOpen);
            Assert.True(editor.IsMarkdownMode);
            Assert.True(FindNativeMdPane(editorView).IsEffectivelyVisible);

            window.Close();
        });
        }
        finally
        {
            MarkdownSurfaceSelection.PreferVditor = previousSurface;
        }
    }

    [HostedFact]
    public void Prompt_NarrowDesktopWindow_CardInsideViewport()
    {
        RunSync(() =>
        {
            // Both shells share DiaryEditorView; on desktop the same
            // fixed-width card overflowed any window narrower than
            // the card plus its centering slack. A 500-wide window
            // stands in for that case.
            var editor = new DiaryEditorViewModel(
                new FakeDiaryRepository(),
                new FakeDocumentService(),
                new FakeAttachmentStorageService(),
                new FakeSettingsService(),
                new FakeCategoryRepository());
            var view = new DiaryEditorView { DataContext = editor };
            var window = new Window { Content = view, Width = 500, Height = 700 };
            try
            {
                window.Show();
                PumpDispatcher(300);

                editor.LoadEntry(new DiaryEntry
                {
                    Title = "窄窗测试",
                    Content = "窄窗测试 content",
                    DiaryDate = new DateOnly(2026, 12, 8),
                    CreatedAt = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero),
                    UpdatedAt = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
                });
                PumpDispatcher(300);

                editor.RequestModeSwitch(toMarkdown: true);
                PumpDispatcher(300);
                Assert.True(editor.IsModeSwitchPromptOpen);
                AssertPromptGeometry(view, window, editor);

                window.Close();
            }
            finally
            {
                view.DataContext = null;
                editor.Dispose();
                LocalizationTestHost.ReleaseUiObservers();
            }
        });
    }

    /// <summary>
    /// The shared geometry contract: the card (the prompt text's
    /// Border ancestor) and both of its buttons lie fully inside
    /// the window, the body actually wrapped to the card's width,
    /// and the native document surface is hidden while the modal
    /// is up (it is composited above the overlay on Android).
    /// </summary>
    private static void AssertPromptGeometry(DiaryEditorView editorView, Window window, DiaryEditorViewModel editor)
    {
        var text = editorView.GetVisualDescendants().OfType<TextBlock>()
            .Single(block => block.Text == editor.ModeSwitchPromptText);
        var card = text.GetVisualAncestors().OfType<Border>().First();

        var cardRect = WindowRect(card, window);
        Assert.True(cardRect.Left >= -0.5, $"card left {cardRect.Left} is off-window");
        Assert.True(cardRect.Top >= -0.5, $"card top {cardRect.Top} is off-window");
        Assert.True(cardRect.Right <= window.Bounds.Width + 0.5, $"card right {cardRect.Right} exceeds window width {window.Bounds.Width}");
        Assert.True(cardRect.Bottom <= window.Bounds.Height + 0.5, $"card bottom {cardRect.Bottom} exceeds window height {window.Bounds.Height}");

        // The body wrapped to the card instead of forcing it wide:
        // the text's arranged width never exceeds the card's.
        var textRect = WindowRect(text, window);
        Assert.True(textRect.Width <= cardRect.Width + 0.5, $"text width {textRect.Width} exceeds card width {cardRect.Width}");
        Assert.True(textRect.Left >= cardRect.Left - 0.5 && textRect.Right <= cardRect.Right + 0.5,
            "prompt text spills outside the card");

        foreach (var command in new[] { editor.CancelModeSwitchCommand, editor.ConfirmModeSwitchCommand })
        {
            var button = FindPromptButton(editorView, command);
            Assert.True(button.IsEffectivelyVisible, "prompt button is not effectively visible");
            var rect = WindowRect(button, window);
            Assert.True(rect.Left >= -0.5 && rect.Top >= -0.5
                && rect.Right <= window.Bounds.Width + 0.5
                && rect.Bottom <= window.Bounds.Height + 0.5,
                $"prompt button rect {rect} is not fully inside the window");
        }

        Assert.False(FindRichPane(editorView).IsEffectivelyVisible,
            "the native document surface must be hidden while the prompt is open");
    }

    private static void OpenEditorWithContent(MobileShellFixture fixture)
    {
        // A body-bearing entry: empty entries switch mode without
        // the degradation prompt by design (mode-model correction),
        // so the prompt's geometry contract is exercised with real
        // content at stake.
        _ = fixture.Shell.Editor.CreateEntryForDateAsync(
            DateOnly.FromDateTime(DateTime.Today), "<p>有正文</p>");
        PumpDispatcher(900);
        Assert.True(fixture.Shell.Editor.IsEditorOpen);
    }

    private static Border FindNativeMdPane(DiaryEditorView editorView) =>
        editorView.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "NativeMdPane");

    private static void OpenEditor(MobileShellFixture fixture)
    {
        _ = fixture.Shell.Editor.CreateEntryForDateAsync(DateOnly.FromDateTime(DateTime.Today));
        PumpDispatcher(900);
        Assert.True(fixture.Shell.Editor.IsEditorOpen);
    }

    private static (MobileMainView View, Window Window) ShowShell(MobileShellFixture fixture, double width, double height)
    {
        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = width, Height = height };
        window.Show();
        PumpDispatcher(200);
        return (view, window);
    }

    private static Border FindRichPane(DiaryEditorView editorView) =>
        editorView.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "RichPane");

    private static Button FindPromptButton(DiaryEditorView editorView, System.Windows.Input.ICommand command)
    {
        var button = editorView.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.Command, command));
        Assert.NotNull(button);
        return button;
    }

    private static Rect WindowRect(Visual visual, Window window)
    {
        var topLeft = visual.TranslatePoint(new Point(0, 0), window);
        Assert.NotNull(topLeft);
        return new Rect(topLeft.Value, visual.Bounds.Size);
    }

    /// <summary>
    /// A real pointer click at the button's center through the
    /// headless window — this doubles as the reachability proof:
    /// if the button were off-window or covered, the click would
    /// land elsewhere and the command would never run.
    /// </summary>
    private static void ClickButton(Window window, Button button)
    {
        var rect = WindowRect(button, window);
        var center = new Point(rect.Center.X, rect.Center.Y);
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

