using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// Renders the real mobile editor page headless so the mockup
/// conformance （顶栏 ✓/日期时间/撤销/重做/⋮, centred title, keyboard
/// icon row) can be eyeballed from an actual frame, not asserted
/// blind. Set SHIGUANG_SCREENSHOT_DIR to also save the PNG.
/// The native Markdown surface stands in for the Vditor WebView
/// (which cannot paint headless); chrome is identical either way.
/// </summary>
public sealed class EditorMockupRenderTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void MobileEditor_MatchesMockupChrome()
    {
        var previousSurface = MarkdownSurfaceSelection.PreferVditor;
        MarkdownSurfaceSelection.PreferVditor = false;
        try
        {
            Session.Dispatch(() =>
            {
                var fixture = MobileShellFixture.Create();
                var view = new MobileMainView { DataContext = fixture.Shell };
                var window = new Window { Content = view, Width = 412, Height = 915 };
                window.Show();
                Pump(200);

                _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                    DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.Markdown);
                Pump(900);
                Assert.True(fixture.Shell.Editor.IsEditorOpen);

                var editor = fixture.Shell.Editor.DiaryEditor;
                editor.MarkdownSource =
                    "今天把编辑页重新理了一遍。\n\n" +
                    "顶部只留日期，正文一下子宽敞了。分类、心情这些不常用的，收进右上角的「更多」里，需要时再点开。\n\n" +
                    "键盘上方那一行小图标，点图片就展开图片、拍照、附件，不用再去右上角找加号";
                Pump(400);

                // Vditor (the production surface) has no toolbar row
                // on mobile; hide the native stand-in's row and show
                // the keyboard icon row as it appears keyboard-up.
                var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
                FindNamed<Border>(editorView, "NativeMdToolbar").IsVisible = false;
                FindNamed<Border>(view, "InsertBarBorder").IsVisible = true;
                Pump(300);

                var date = FindNamed<TextBlock>(view, "EditorTopDate");
                Assert.Contains("年", date.Text);
                Assert.Matches(@"^\d{2}:\d{2} ", editor.HeaderTimeWeekdayText);
                var titleBox = FindNamed<TextBox>(editorView, "TitleBox");
                Assert.Equal(Avalonia.Media.TextAlignment.Center, titleBox.TextAlignment);

                // Title editing shows only the caret: focusing must
                // not paint the row black or frame it (Fluent focus
                // template trap). Assert the template part stays
                // transparent with no border while focused.
                titleBox.Focus();
                Pump(300);
                Assert.True(titleBox.IsFocused);
                var titlePart = titleBox.GetVisualDescendants().OfType<Border>()
                    .Single(b => b.Name == "PART_BorderElement");
                Assert.Equal(Avalonia.Media.Brushes.Transparent, titlePart.Background);
                Assert.Equal(new Thickness(0), titlePart.BorderThickness);
                var shotDir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
                if (!string.IsNullOrEmpty(shotDir))
                {
                    Directory.CreateDirectory(shotDir);
                    using var titleFrame = window.CaptureRenderedFrame();
                    Assert.NotNull(titleFrame);
                    titleFrame.Save(Path.Combine(shotDir, "mobile-editor-title-focus.png"));
                }

                // ⋮ opens the full entry info page directly (not a
                // chips panel): category / mood / weather / tags /
                // favorite / pin / delete all live there.
                Assert.False(fixture.Shell.IsEntryInfoOpen);
                var moreButton = FindNamed<Button>(view, "EditorMoreButton");
                Assert.NotNull(moreButton.Command);
                moreButton.Command!.Execute(moreButton.CommandParameter);
                Pump(900);
                Assert.True(fixture.Shell.IsEntryInfoOpen);
                Assert.True(fixture.Shell.EntryInfo.HasEntry);
                Assert.False(string.IsNullOrEmpty(fixture.Shell.EntryInfo.CategoryText));
                Assert.False(string.IsNullOrEmpty(fixture.Shell.EntryInfo.MoodText));

                var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(dir, "mobile-editor-info-page.png"));
                }

                window.Close();
                return Task.CompletedTask;
            }, CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            MarkdownSurfaceSelection.PreferVditor = previousSurface;
        }
    }

    private static T FindNamed<T>(Avalonia.Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
