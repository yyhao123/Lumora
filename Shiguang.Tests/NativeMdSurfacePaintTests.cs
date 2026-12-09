using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entities;

namespace Shiguang.Tests;

/// <summary>
/// View-level lock for the native Markdown surface's paint
/// (visual debt registered in the experience Spike memo as
/// "fix regardless of route"): the Fluent theme's TextBox focus
/// style writes the template's PART_BorderElement directly —
/// probe-verified to flip it to a pure-black fill, a
/// platform-accent frame (#0078D7 here, the Windows system
/// accent on a desktop) and 2px thickness on focus, replacing
/// the TemplateBinding, so the control's own Transparent/0
/// settings could not keep the surface on the paper. The editor
/// view's scoped styles re-assert the semantic brushes; this
/// test drives the REAL shell, focuses the REAL text box and
/// asserts both the template part's effective values and the
/// rendered pixels, in and out of focus.
/// </summary>
public sealed class NativeMdSurfacePaintTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void NativeMdTextBox_StaysOnPaper_FocusFrameIsAmber()
    {
        RunSync(() =>
        {
            // The paint contract belongs to the native surface; pin
            // the surface switch for the length of this scenario
            // (the production default routes Markdown to the Vditor
            // page, where the native pane stays hidden and the text
            // box's template never applies — same premise fix as
            // f24c5f5 for the sibling shell scenarios).
            var previousSurface = MarkdownSurfaceSelection.PreferVditor;
            MarkdownSurfaceSelection.PreferVditor = false;
            try
            {
            var fixture = MobileShellFixture.Create();
            var view = new MobileMainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 412, Height = 915 };
            window.Show();
            PumpDispatcher(200);

            _ = fixture.Shell.Editor.CreateEntryForDateAsync(
                DateOnly.FromDateTime(DateTime.Today), null, EntryEditorMode.Markdown);
            PumpDispatcher(900);
            Assert.True(fixture.Shell.Editor.DiaryEditor.IsMarkdownMode);

            var editorView = view.GetVisualDescendants().OfType<DiaryEditorView>().Single();
            var textBox = editorView.GetVisualDescendants().OfType<TextBox>()
                .Single(box => box.Name == "NativeMdTextBox");
            var frame = textBox.GetVisualDescendants().OfType<Border>()
                .Single(border => border.Name == "PART_BorderElement");

            var paper = Solid("SgEditorBackground");
            var accent = Solid("SgAccent");
            Assert.Equal(Color.Parse("#2F3335"), paper);
            Assert.Equal(Color.Parse("#F59E0B"), accent);

            // Unfocused: the fill is the paper brush, and the
            // rendered pixel at the surface's center is the paper.
            Assert.Equal(paper, SolidOf(frame.Background));
            AssertPixelNear(window, Center(textBox, window), paper, 6);

            // Focused: fill still the paper (never #000000), the
            // frame is the amber accent at one pixel, and the
            // rendered edge pixel is the accent.
            textBox.Focus();
            PumpDispatcher(300);
            Assert.True(textBox.IsFocused);
            Assert.Equal(paper, SolidOf(frame.Background));
            Assert.Equal(accent, SolidOf(frame.BorderBrush));
            Assert.Equal(new Thickness(1), frame.BorderThickness);
            AssertPixelNear(window, Center(textBox, window), paper, 6);
            var topLeft = textBox.TranslatePoint(new Point(0, 0), window)!.Value;
            AssertPixelNear(
                window,
                new Point(topLeft.X + textBox.Bounds.Width / 2, topLeft.Y),
                accent, 24);

            window.Close();
            }
            finally
            {
                MarkdownSurfaceSelection.PreferVditor = previousSurface;
            }
        });
    }

    private static Color Solid(string key)
    {
        // The brushes live in the App's theme dictionaries; resolve
        // them off the Application with the Dark variant the
        // headless host runs (a control-anchored lookup does not
        // reach theme-dictionary entries).
        var app = Application.Current!;
        Assert.True(
            app.TryFindResource(key, ThemeVariant.Dark, out var value),
            $"resource {key} missing");
        return SolidOf(value as IBrush);
    }

    private static Color SolidOf(IBrush? brush)
    {
        var solid = Assert.IsType<SolidColorBrush>(brush);
        return solid.Color;
    }

    private static Point Center(Control control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), window)!.Value;
        return new Point(
            topLeft.X + control.Bounds.Width / 2,
            topLeft.Y + control.Bounds.Height / 2);
    }

    private static void AssertPixelNear(Window window, Point point, Color expected, int tolerance)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        using var fb = frame.Lock();
        var cx = Math.Clamp((int)point.X, 0, frame.PixelSize.Width - 1);
        var cy = Math.Clamp((int)point.Y, 0, frame.PixelSize.Height - 1);
        var off = cy * fb.RowBytes + cx * 4;
        int r, g, b;
        if (fb.Format == Avalonia.Platform.PixelFormat.Rgba8888)
        {
            r = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, off);
            g = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, off + 1);
            b = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, off + 2);
        }
        else
        {
            b = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, off);
            g = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, off + 1);
            r = System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, off + 2);
        }
        Assert.True(
            Math.Abs(r - expected.R) <= tolerance
            && Math.Abs(g - expected.G) <= tolerance
            && Math.Abs(b - expected.B) <= tolerance,
            $"pixel at ({cx},{cy}) is rgb({r},{g},{b}), expected near #{expected.R:X2}{expected.G:X2}{expected.B:X2}");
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
