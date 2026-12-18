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
/// View-level probes for the history-version panel, inheriting
/// the geometry contract of the retired mode-switch prompt
/// (S23 Ultra report, MDLive B1): the card must stay inside the
/// viewport on any window size (MaxWidth + margins, never a
/// fixed width wider than a phone), its buttons must be
/// reachable, and the native WebView panes must hide while it
/// is open (composited above Avalonia overlays on Android).
/// </summary>
public sealed class HistoryPanelLayoutTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void History_NarrowPhone_CardInsideViewport_CloseReachable()
    {
        RunSync(() =>
        {
            var fixture = MobileShellFixture.Create();
            var (view, window) = ShowShell(fixture, 360, 740);

            OpenEditorWithContent(fixture);
            var editor = fixture.Shell.Editor.DiaryEditor;
            // New entries are Markdown + wysiwyg now.
            Assert.True(editor.IsMarkdownMode);

            editor.OpenHistoryCommand.Execute(null);
            PumpDispatcher(400);
            Assert.True(editor.IsHistoryOpen);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            AssertHistoryGeometry(editorView, window, editor);

            ClickButton(window, FindPanelButton(editorView, editor.CloseHistoryCommand));
            PumpDispatcher(300);
            Assert.False(editor.IsHistoryOpen);

            window.Close();
        });
    }

    [HostedFact]
    public void History_NarrowDesktopWindow_LegacyEntry_CardInsideViewport()
    {
        RunSync(() =>
        {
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
                    Content = "<p>窄窗测试 content</p>",
                    DiaryDate = new DateOnly(2026, 12, 8),
                    CreatedAt = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero),
                    UpdatedAt = new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero),
                });
                PumpDispatcher(300);
                Assert.True(editor.IsLegacyRichText);

                editor.OpenHistoryCommand.Execute(null);
                PumpDispatcher(300);
                Assert.True(editor.IsHistoryOpen);
                AssertHistoryGeometry(view, window, editor);
                Assert.False(FindRichPane(view).IsEffectivelyVisible,
                    "the native document surface must be hidden while the panel is open");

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

    private static void AssertHistoryGeometry(DiaryEditorView editorView, Window window, DiaryEditorViewModel editor)
    {
        var button = FindPanelButton(editorView, editor.CloseHistoryCommand);
        var card = button.GetVisualAncestors().OfType<Border>().First();

        var cardRect = WindowRect(card, window);
        Assert.True(cardRect.Left >= -0.5, $"card left {cardRect.Left} is off-window");
        Assert.True(cardRect.Top >= -0.5, $"card top {cardRect.Top} is off-window");
        Assert.True(cardRect.Right <= window.Bounds.Width + 0.5, $"card right {cardRect.Right} exceeds window width {window.Bounds.Width}");
        Assert.True(cardRect.Bottom <= window.Bounds.Height + 0.5, $"card bottom {cardRect.Bottom} exceeds window height {window.Bounds.Height}");

        Assert.True(button.IsEffectivelyVisible, "close button is not effectively visible");
        var rect = WindowRect(button, window);
        Assert.True(rect.Left >= -0.5 && rect.Top >= -0.5
            && rect.Right <= window.Bounds.Width + 0.5
            && rect.Bottom <= window.Bounds.Height + 0.5,
            $"close button rect {rect} is not fully inside the window");
    }

    private static void OpenEditorWithContent(MobileShellFixture fixture)
    {
        _ = fixture.Shell.Editor.CreateEntryForDateAsync(
            DateOnly.FromDateTime(DateTime.Today), "有正文");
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

    private static Button FindPanelButton(DiaryEditorView editorView, System.Windows.Input.ICommand command)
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
