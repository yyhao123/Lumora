using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// View-level probes for the desktop Markdown surface: the desktop
/// shell routes Markdown mode to the same Vditor page as mobile
/// (MarkdownSurfaceSelection, set on the real MainView), with the
/// native surface kept wired as the fallback. These probes
/// instantiate the REAL desktop <see cref="MainView"/> on the
/// production object graph and assert the editor that comes out of
/// it is a Vditor host, that a Markdown entry opens on the Vditor
/// pane (native and rich panes hidden, font pickers still
/// reachable), that the desktop insert
/// requests are routed to the Vditor page's queue as Markdown
/// (never written into the native surface or the hidden rich
/// page), and that rich-text entries keep the WebView surface
/// untouched.
///
/// Headless honesty: the NativeWebView never gets a platform
/// adapter here, so the Vditor page never loads and queued scripts
/// never execute — what is proven is the routing and the queueing
/// behind the page gate (the device pass proves the page itself,
/// exactly as with DiaryEditorViewGateWiringTests).
/// </summary>
public sealed class DesktopMarkdownSurfaceTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    private const string MdSource = "# 桌面 MD\n\n第一段。";

    [HostedFact]
    public void DesktopMarkdownEntry_KeepsWritingFirstChrome_AndSidebars()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            SeedMarkdownEntry(fixture, DateOnly.FromDateTime(DateTime.Today));
            OpenFirstEntry(fixture);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            Assert.True(editorView.UseVditorMarkdownSurface);
            Assert.True(editorView.UseNativeMarkdownSurface);
            Assert.True(fixture.Shell.DiaryEditor.IsMarkdownMode);

            // The Vditor pane is the visible document surface; the
            // native pane and the WebView RichPane are not. The
            // format segment stays: its font family / size pickers
            // drive the Vditor page appearance too, and hiding them
            // in Markdown mode left no way to change the writing
            // font (only the rich-channel buttons hide there).
            Assert.True(FindPane(editorView, "VditorPane").IsEffectivelyVisible);
            Assert.False(FindPane(editorView, "NativeMdPane").IsEffectivelyVisible);
            Assert.False(FindPane(editorView, "RichPane").IsEffectivelyVisible);
            var formatBar = editorView.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "FormatBar");
            Assert.True(formatBar.IsEffectivelyVisible);
            var fontFamilyPicker = editorView.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => box.Name == "FontFamilyPicker");
            var fontSizePicker = editorView.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => box.Name == "FontSizePicker");
            Assert.True(fontFamilyPicker.IsEffectivelyVisible);
            Assert.True(fontSizePicker.IsEffectivelyVisible);
            Assert.Equal(fixture.Shell.DiaryEditor.SelectedFontFamily, fontFamilyPicker.SelectedItem);
            Assert.Equal(fixture.Shell.DiaryEditor.SelectedFontSize, fontSizePicker.SelectedItem);
            var metaBar = editorView.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "MetaBar");
            Assert.True(metaBar.IsEffectivelyVisible);

            // Writing-first: Markdown no longer hides or narrows the
            // sidebars, and the paper is the same boxless 720 column
            // as rich text, title above the surface.
            var navigation = FindPane(view, "NavigationPane");
            var entries = FindPane(view, "EntryListPane");
            var paper = FindPane(editorView, "PaperCard");
            Assert.True(navigation.IsEffectivelyVisible);
            Assert.True(entries.IsEffectivelyVisible);
            Assert.Equal(DesktopWritingLayout.EntryListWidth, entries.Bounds.Width);
            Assert.True(FindPane(editorView, "TitleBorder").IsEffectivelyVisible);
            Assert.Equal(DesktopWritingLayout.PaperMaxWidth, paper.MaxWidth);
            Assert.Equal(default, paper.BoxShadow);
            var workspace = editorView.GetVisualDescendants().OfType<Grid>()
                .Single(grid => grid.Name == "EditorLayoutRoot");
            var documentColor = Avalonia.Media.Color.Parse(fixture.Shell.DiaryEditor.CurrentPalette.Background);
            Assert.Equal(documentColor, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(workspace.Background).Color);
            var stageBackground = FindPane(editorView, "StageBorder").Background;
            Assert.Equal(documentColor, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(stageBackground).Color);

            // The sidebar toggle folds the diary list column; the
            // 62px module rail is the navigation and never hides
            // (PC 五模块入主窗）. Ctrl+F (FocusSearch) brings the
            // list column back.
            var sidebar = view.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Name == "WorkspaceSidebar");
            Click(window, sidebar);
            Assert.True(navigation.IsEffectivelyVisible);
            Assert.False(entries.IsEffectivelyVisible);
            fixture.Shell.FocusSearchCommand.Execute(null);
            PumpDispatcher(100);
            Assert.True(navigation.IsEffectivelyVisible);
            Assert.True(entries.IsEffectivelyVisible);
            var search = view.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "SearchTextBox");
            Assert.True(search.IsFocused);

            window.Close();
        });
    }

    /// <summary>
    /// Meta-row pickers must show their whole value: the Fluent
    /// template spends ~36px on arrow + padding, and the old fixed
    /// widths (mood/weather 52, font size 46) clipped "（无）" to
    /// "（" and "20" to "2" on the user's desktop. Each picker
    /// carries a MinWidth floor (text + chrome) and no fixed
    /// Width, and its selection text is laid out unclipped even
    /// for the longest values (longest font family, two-digit
    /// size).
    /// </summary>
    [HostedFact]
    public void MetaRowPickers_ShowWholeValue_NotClippedByTemplateChrome()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            SeedMarkdownEntry(fixture, DateOnly.FromDateTime(DateTime.Today));
            OpenFirstEntry(fixture);
            var editor = fixture.Shell.DiaryEditor;
            editor.SelectedFontFamily = "Microsoft YaHei UI";
            editor.SelectedFontSize = 20;
            PumpDispatcher(300);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            foreach (var (name, minWidth) in new[]
                     {
                         ("CategoryPicker", 74d),
                         ("MoodPicker", 74d),
                         ("WeatherPicker", 74d),
                         ("FontFamilyPicker", 96d),
                         ("FontSizePicker", 52d),
                     })
            {
                var picker = editorView.GetVisualDescendants().OfType<ComboBox>()
                    .Single(box => box.Name == name);
                Assert.True(double.IsNaN(picker.Width),
                    $"{name} must not carry a fixed Width (it clips the value)");
                Assert.True(picker.MinWidth >= minWidth,
                    $"{name} MinWidth {picker.MinWidth} below floor {minWidth}");
                Assert.True(picker.Bounds.Width >= picker.MinWidth,
                    $"{name} laid out at {picker.Bounds.Width}, below its MinWidth");
                var text = picker.GetVisualDescendants().OfType<TextBlock>()
                    .Where(block => !string.IsNullOrEmpty(block.Text))
                    .OrderByDescending(block => block.DesiredSize.Width)
                    .First();
                Assert.True(text.Bounds.Width + 0.5 >= text.DesiredSize.Width,
                    $"{name} value '{text.Text}' clipped: laid out " +
                    $"{text.Bounds.Width} of desired {text.DesiredSize.Width}");
            }

            window.Close();
        });
    }

    [HostedFact]
    public void DesktopInsertRequests_OnVditorSurface_QueueMarkdownForThePage()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create();
            var (view, window) = ShowShell(fixture);
            SeedMarkdownEntry(fixture, DateOnly.FromDateTime(DateTime.Today));
            OpenFirstEntry(fixture);
            var editor = fixture.Shell.DiaryEditor;
            Assert.True(editor.IsMarkdownMode);
            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            var queuedBefore = editorView.PendingVditorScriptCount;

            // The exact calls the desktop Insert menu commands make
            // after the picker returns (MainViewModel.InsertImage /
            // InsertAttachment): on a Vditor host they must be
            // routed to the page as Markdown inserts — queued behind
            // its gate here, since no page is loaded headless — and
            // must NOT be written into the view-model source
            // directly or into the hidden native / rich surfaces.
            _ = editor.InsertImageFromFileAsync([1, 2, 3], "photo.png");
            PumpUntil(
                () => editorView.PendingVditorScriptCount == queuedBefore + 1,
                "the image insert to queue for the Vditor page");

            _ = editor.InsertAttachmentFromFileAsync([4, 5], "report.pdf");
            PumpUntil(
                () => editorView.PendingVditorScriptCount == queuedBefore + 2,
                "the attachment insert to queue for the Vditor page");

            // The insert bar's divider command takes the same route.
            editor.RequestEditorCommand(EditorCommands.Divider);
            PumpUntil(
                () => editorView.PendingVditorScriptCount == queuedBefore + 3,
                "the divider command to queue for the Vditor page");

            // Nothing leaked into the source the save path stores:
            // on device the page applies the inserts and reports
            // the new source back; here the source is untouched.
            Assert.Equal(MdSource, editor.MarkdownSource);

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
            Assert.True(editorView.UseVditorMarkdownSurface);
            Assert.False(fixture.Shell.DiaryEditor.IsMarkdownMode);
            Assert.False(FindPane(editorView, "VditorPane").IsEffectivelyVisible);
            Assert.False(FindPane(editorView, "NativeMdPane").IsEffectivelyVisible);
            Assert.True(FindPane(editorView, "RichPane").IsEffectivelyVisible);
            var formatBar = editorView.GetVisualDescendants().OfType<StackPanel>()
                .Single(panel => panel.Name == "FormatBar");
            Assert.True(formatBar.IsEffectivelyVisible);
            Assert.True(FindPane(view, "NavigationPane").IsEffectivelyVisible);
            Assert.True(FindPane(view, "EntryListPane").IsEffectivelyVisible);
            Assert.True(FindPane(editorView, "TitleBorder").IsEffectivelyVisible);
            Assert.Equal(DesktopWritingLayout.PaperMaxWidth, FindPane(editorView, "PaperCard").MaxWidth);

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

    private static Border FindPane(Visual view, string name) =>
        view.GetVisualDescendants().OfType<Border>().Single(border => border.Name == name);

    private static void Click(Window window, Button button)
    {
        var center = button.TranslatePoint(new Rect(button.Bounds.Size).Center, window)!.Value;
        window.MouseDown(center, Avalonia.Input.MouseButton.Left);
        window.MouseUp(center, Avalonia.Input.MouseButton.Left);
        PumpDispatcher(100);
    }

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
