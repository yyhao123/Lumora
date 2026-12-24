using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Shiguang.App.Views;
using Shiguang.Core.Entries;

namespace Shiguang.Tests;

/// <summary>
/// The application builder for the card-press startup probe: the
/// REAL production <see cref="Shiguang.App.App"/> (its own App.axaml:
/// FluentTheme + RequestedThemeVariant=Dark + app-global styles),
/// not a hand-assembled Fluent-only shell like the round-1 probe
/// used. Whatever differs between "first presses after cold start"
/// and "after a few interactions" lives in the production startup
/// sequence, so the probe replays that sequence and samples after
/// every candidate settling event.
/// </summary>
public static class ProductionShellAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Shiguang.App.App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

/// <summary>
/// Evidence probe for the card-press flash remnant (device report
/// after e98b4ec): the pale pressed card still appears on the first
/// presses after a cold start, then "heals" after a few
/// interactions; a long-press on blank diary-page area (outside any
/// card) also shows a grayish-white background while held, with the
/// same early-session-only pattern. The probe records, per phase,
/// the actually-resolved Background of every layer in the press path
/// (card Button presenter, month ListBoxItem presenter, ListBox,
/// its ScrollViewer/ScrollContentPresenter, shell root) plus
/// rendered pixels at the card and at a blank point, while a
/// press-and-hold is simulated through the real input pipeline.
/// Between phases it applies one candidate "settling" event at a
/// time (data refresh, container recycling via scroll, theme-variant
/// flips, a second view instance, detach/reattach) so the report
/// shows exactly which event flips a pale brush to the pinned dark
/// one — or that none does, which is evidence too.
/// The probe asserts nothing about the bug; it writes a structured
/// report to /tmp/cardpress-probe/report.txt.
/// </summary>
public sealed class CardPressStartupProbeTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(ProductionShellAppBuilder));

    private static readonly string ReportPath = "/tmp/cardpress-probe/report.txt";
    private static readonly StringBuilder Report = new();
    private static bool _reportWritten;

    [HostedFact]
    public void DiaryFirstFrame_DefersOtherPagesAndLoadsVisibleThumbnails()
    {
        Session.Dispatch(() =>
        {
            var fixture = MobileShellFixture.Create();
            for (var day = 20; day >= 1; day--)
            {
                Seed(fixture, new DateOnly(2026, 7, day), "Photo");
            }
            var path = Path.GetTempFileName();
            var window = new Window { Width = 400, Height = 800 };
            try
            {
                using (var bitmap = new RenderTargetBitmap(new PixelSize(32, 32)))
                {
                    bitmap.Save(path, PngBitmapEncoderOptions.Default);
                }
                foreach (var day in fixture.TimelineService.Days)
                {
                    var attachment = new Shiguang.Core.Entities.DiaryAttachment
                    {
                        DiaryEntryId = day.Entries.Single().EntryId,
                        ContentType = "image/png",
                        LocalPath = path,
                    };
                    fixture.Attachments.ById.Add(attachment.Id, attachment);
                }
                fixture.Shell.Diary.RefreshDiaryAsync().GetAwaiter().GetResult();
                var days = fixture.Shell.Diary.DiaryMonths.Single().Days;
                var first = days.First().Entries.Single();
                var last = days.Last().Entries.Single();
                Assert.Empty(first.Thumbnails);

                var view = new MobileMainView { DataContext = fixture.Shell };
                window.Content = view;
                window.Show();
                Assert.True(WaitFor(() => first.HasThumbnails, 5000));
                Assert.Single(first.Thumbnails);
                Assert.Empty(last.Thumbnails);
                var list = view.FindControl<ListBox>("DiaryListBox")!;
                var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
                scroll.ScrollToEnd();
                Assert.True(WaitFor(() => last.HasThumbnails, 5000));
                Assert.All(view.GetVisualDescendants().OfType<DeferredPage>(), page => Assert.Null(page.Child));

                fixture.Shell.OpenReaderCommand.Execute(null);
                Assert.True(WaitFor(() => view.GetVisualDescendants().OfType<ReaderShelfView>().Any(), 2000));
                var shelf = view.GetVisualDescendants().OfType<ReaderShelfView>().Single();
                Assert.Same(fixture.Shelf, shelf.DataContext);
                fixture.Shell.CloseReaderCommand.Execute(null);
                fixture.Shell.OpenReaderCommand.Execute(null);
                Assert.Same(shelf, view.GetVisualDescendants().OfType<ReaderShelfView>().Single());
            }
            finally
            {
                window.Close();
                File.Delete(path);
            }
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [HostedFact]
    public void Probe_StartupSequence()
    {
        Session.Dispatch(() =>
        {
            RunProbe();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();

        Assert.True(_reportWritten && File.Exists(ReportPath), "probe report was written");
    }

    /// <summary>
    /// The regression pin distilled from the probe: on the FIRST
    /// populated realization of the production shell (no prior
    /// interaction of any kind), a touch press-and-hold on blank
    /// area (date rail) — while the month item is still unselected,
    /// the state the device is in after every cold start — leaves
    /// the month item's presenter transparent over the dark page
    /// background (the theme's ListBoxItem :pressed brush #33FFFFFF
    /// showed here before the strip existed, and "healed" once any
    /// tap selected the item), and a touch press-and-hold on a diary
    /// card resolves the pinned dark pressed brush. If anyone
    /// removes or outranks the card pins / ListBoxItem strips, this
    /// goes red in the hosted invocation.
    /// </summary>
    [HostedFact]
    public void FirstTouchHolds_AreDark_FromFirstRealization()
    {
        Session.Dispatch(() =>
        {
            RunFirstTouchAssertions();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void RunFirstTouchAssertions()
    {
        var fixture = MobileShellFixture.Create();
        var today = DateOnly.FromDateTime(DateTime.Today);
        Seed(fixture, today, "断言用日记一");
        Seed(fixture, today.AddDays(-1), "断言用日记二");

        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        window.Measure(new Size(400, 800));
        window.Arrange(new Rect(0, 0, 400, 800));
        PumpDispatcher(300);

        var listBox = view.FindControl<ListBox>("DiaryListBox")!;
        var surface = new Surface { Window = window, View = view, ListBox = listBox };
        _ = fixture.Shell.Diary.RefreshDiaryAsync();
        Assert.True(WaitFor(() => FindCard(view) is not null, 10_000), "diary stream populated");
        PumpDispatcher(300);

        // Blank area FIRST, while the month item is still
        // unselected — the device order. Touch selection is deferred
        // to release, so throughout this hold the item is in the
        // theme's :pressed state: its presenter must nevertheless
        // stay transparent and the rendered patch dark (before the
        // :pressed strip existed, this read #33FFFFFF and the patch
        // composited to (85,89,90) — the pale wash).
        var card = FindCard(view)!;
        var blankPoint = BlankPoint(surface, card);
        var blankPointer = window.TouchBegin(blankPoint, RawInputModifiers.None);
        PumpDispatcher(250);
        var item = FindMonthItem(listBox);
        Assert.False(item?.IsSelected ?? true, "precondition: month item starts unselected");
        var itemPresenter = item is null ? null : OwnPresenter(item);
        Assert.True(
            itemPresenter?.Background is null || BrushText(itemPresenter.Background).Contains("Transparent"),
            $"blank hold: month item presenter must stay transparent, was {BrushText(itemPresenter?.Background)}");
        var pixel = SamplePixel(window, blankPoint);
        Assert.True(IsDarkPixel(pixel), $"blank hold: rendered patch must stay dark, was {pixel}");
        if (blankPointer is not null)
        {
            window.TouchEnd(blankPointer, blankPoint, RawInputModifiers.None);
        }

        PumpDispatcher(150);

        // Card: touch hold resolves the pinned dark pressed brush,
        // and the surrounding month item stays transparent too.
        var cardPoint = CenterInWindow(card, window);
        var pointer = window.TouchBegin(cardPoint, RawInputModifiers.None);
        PumpDispatcher(250);
        var presenter = OwnPresenter(card);
        var pressed = Assert.IsAssignableFrom<ISolidColorBrush>(presenter?.Background);
        Assert.Equal(Color.Parse("#50565A"), pressed.Color);
        var border = Assert.IsAssignableFrom<ISolidColorBrush>(presenter?.BorderBrush);
        Assert.Equal(Color.Parse("#4A4F52"), border.Color);
        var itemPresenter2 = item is null ? null : OwnPresenter(item);
        Assert.True(
            itemPresenter2?.Background is null || BrushText(itemPresenter2.Background).Contains("Transparent"),
            $"card hold: month item presenter must stay transparent, was {BrushText(itemPresenter2?.Background)}");
        if (pointer is not null)
        {
            window.TouchEnd(pointer, cardPoint, RawInputModifiers.None);
        }

        PumpDispatcher(120);
        window.Close();
    }

    private static bool IsDarkPixel(string pixel)
    {
        // SamplePixel returns "rgba(r,g,b,a)" region averages.
        var inner = pixel.AsSpan(pixel.IndexOf('(') + 1, pixel.IndexOf(')') - pixel.IndexOf('(') - 1);
        var parts = inner.ToString().Split(',');
        return parts.Length == 4
            && int.Parse(parts[0]) < 100 && int.Parse(parts[1]) < 100 && int.Parse(parts[2]) < 110;
    }

    private static void Log(string line)
    {
        Report.AppendLine(line);
    }

    private static void RunProbe()
    {
        Directory.CreateDirectory("/tmp/cardpress-probe");
        try
        {
            DumpStyleInventory();
            RunBareControlPhase();
            RunTouchFirstSequence();
            RunViewPhases();
        }
        catch (Exception ex)
        {
            Log("PROBE CRASHED: " + ex);
        }

        Log("PROBE DONE");
        File.WriteAllText(ReportPath, Report.ToString());
        _reportWritten = true;
    }

    // ---------------------------------------------------------- style inventory

    private static void DumpStyleInventory()
    {
        Log("=== STYLE INVENTORY (Application.Styles, recursive) ===");
        var app = Application.Current!;
        Log($"App RequestedThemeVariant={app.RequestedThemeVariant} Actual={app.ActualThemeVariant}");
        DumpStyles(app.Styles, "app");
        Log("--- theme resource keys (resolved per variant) ---");
        foreach (var key in new[]
        {
            "ListBoxItemBackgroundPressed", "ListBoxItemBackgroundPointerOver", "ListBoxItemBackgroundSelected",
            "ListBoxItemBackgroundSelectedPressed", "ListBoxItemBackgroundSelectedPointerOver",
            "ButtonBackgroundPressed", "ButtonBackgroundPointerOver", "ButtonBorderBrushPressed",
        })
        {
            Log($"RES {key}: dark={ResolveResource(key, ThemeVariant.Dark)} light={ResolveResource(key, ThemeVariant.Light)}");
        }

        Log("=== END INVENTORY ===");
    }

    private static void DumpStyles(Styles styles, string path)
    {
        var index = 0;
        foreach (var child in styles)
        {
            var childPath = $"{path}[{index++}]";
            if (child is Styles nested)
            {
                DumpStyles(nested, childPath + nested.GetType().Name);
            }
            else if (child is Style style)
            {
                var selector = style.Selector?.ToString() ?? "?";
                var interesting = selector.Contains("pressed", StringComparison.OrdinalIgnoreCase)
                    || selector.Contains("pointerover", StringComparison.OrdinalIgnoreCase)
                    || selector.Contains("ListBoxItem", StringComparison.OrdinalIgnoreCase);
                if (!interesting)
                {
                    continue;
                }

                foreach (var setter in style.Setters.OfType<Setter>())
                {
                    var prop = setter.Property.Name;
                    if (prop is not ("Background" or "Foreground" or "BorderBrush" or "Opacity"))
                    {
                        continue;
                    }

                    Log($"STYLE {childPath} [{selector}] {prop} = {DescribeSetterValue(setter.Value)}");
                }
            }
        }
    }

    private static string DescribeSetterValue(object? value)
    {
        switch (value)
        {
            case null:
                return "<null>";
            case ISolidColorBrush solid:
                return $"solid {solid.Color} opacity={solid.Opacity}";
            case IBrush brush:
                return brush.GetType().Name;
            case DynamicResourceExtension dre:
                var dark = ResolveResource(dre.ResourceKey, ThemeVariant.Dark);
                var light = ResolveResource(dre.ResourceKey, ThemeVariant.Light);
                return $"dynres key={dre.ResourceKey} dark={dark} light={light}";
            default:
                return $"{value.GetType().Name}: {value}";
        }
    }

    private static string ResolveResource(object? key, ThemeVariant variant)
    {
        if (key is null)
        {
            return "?";
        }

        return Application.Current!.TryFindResource(key, variant, out var value)
            ? DescribeSetterValue(value)
            : "<not found>";
    }

    // ---------------------------------------------------------- bare controls

    /// <summary>
    /// Theme behavior in isolation: a plain Button and a plain ListBox
    /// under the production App (app-global styles only, no
    /// MobileMainView styles), pressed through the real input
    /// pipeline under each theme variant. Whatever presenter brush
    /// shows up here is the theme's own doing.
    /// </summary>
    private static void RunBareControlPhase()
    {
        Log("=== BARE CONTROLS (production App, no view-local styles) ===");
        var button = new Button { Content = "bare button", Width = 220, Height = 60 };
        var list = new ListBox { Width = 320, Height = 320, ItemsSource = new[] { "item-one", "item-two", "item-three" } };
        var panel = new StackPanel { Children = { button, list } };
        var window = new Window { Content = panel, Width = 400, Height = 800 };
        window.Show();
        window.Measure(new Size(400, 800));
        window.Arrange(new Rect(0, 0, 400, 800));
        PumpDispatcher(300);

        foreach (var variant in new ThemeVariant?[] { null, ThemeVariant.Dark, ThemeVariant.Light })
        {
            window.RequestedThemeVariant = variant;
            PumpDispatcher(250);
            var tag = variant?.ToString() ?? "inherit";
            var item = list.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault();
            Log($"[bare-{tag}] variants: window Act={window.ActualThemeVariant}; button Act={button.ActualThemeVariant}; item Act={item?.ActualThemeVariant.ToString() ?? "<none>"}");
            Log($"[bare-{tag}] REST button presenter BG={BrushText(button is null ? null : OwnPresenter(button)?.Background)}; item presenter BG={BrushText(item is null ? null : OwnPresenter(item)?.Background)}");

            var buttonPoint = CenterInWindow(button, window);
            window.MouseDown(buttonPoint, MouseButton.Left);
            PumpDispatcher(200);
            Log($"[bare-{tag}] BUTTON PRESSED presenter BG={BrushText(OwnPresenter(button)?.Background)} border={BrushText(OwnPresenter(button)?.BorderBrush)}; pixel={SamplePixel(window, buttonPoint)}");
            window.MouseUp(buttonPoint, MouseButton.Left);
            PumpDispatcher(120);

            if (item is not null)
            {
                var itemPoint = CenterInWindow(item, window);
                window.MouseDown(itemPoint, MouseButton.Left);
                PumpDispatcher(200);
                Log($"[bare-{tag}] ITEM PRESSED presenter BG={BrushText(OwnPresenter(item)?.Background)}; pixel={SamplePixel(window, itemPoint)}");
                PumpDispatcher(700);
                Log($"[bare-{tag}] ITEM HELD 900ms presenter BG={BrushText(OwnPresenter(item)?.Background)}; pixel={SamplePixel(window, itemPoint)}");
                window.MouseUp(itemPoint, MouseButton.Left);
                PumpDispatcher(120);
            }
        }

        window.Close();
        Log("=== END BARE CONTROLS ===");
    }

    // ---------------------------------------------------------- touch-first sequence

    /// <summary>
    /// The sequence the device actually produces and the earlier
    /// phases masked: a FRESH view whose first-ever interactions are
    /// TOUCH holds (the mouse phases selected the month item first,
    /// and a selected item's presenter is stripped by the app's
    /// :selected style). Touch selection is deferred to release, so
    /// during a touch hold on an unselected month item the theme's
    /// own :pressed presenter brush is what shows — this phase
    /// records it, then records the same hold after the item has
    /// become selected (the device "healing").
    /// </summary>
    private static void RunTouchFirstSequence()
    {
        Log("=== TOUCH-FIRST SEQUENCE (fresh view, no mouse ever) ===");
        var fixture = MobileShellFixture.Create();
        var today = DateOnly.FromDateTime(DateTime.Today);
        Seed(fixture, today, "触摸先行一");
        Seed(fixture, today.AddDays(-1), "触摸先行二");

        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        window.Measure(new Size(400, 800));
        window.Arrange(new Rect(0, 0, 400, 800));
        PumpDispatcher(300);
        var listBox = view.FindControl<ListBox>("DiaryListBox")!;
        var surface = new Surface { Window = window, View = view, ListBox = listBox };
        _ = fixture.Shell.Diary.RefreshDiaryAsync();
        WaitFor(() => FindCard(view) is not null, 10_000);
        PumpDispatcher(300);

        var item = FindMonthItem(listBox);
        Log($"[TF] before any touch: itemSelected={item?.IsSelected}; itemPresenter BG={BrushText(item is null ? null : OwnPresenter(item)?.Background)}");

        // 1) First-ever interaction: touch hold on blank (rail).
        TouchHoldAndSample(surface, onCard: false, tag: "TF1-blank-unselected");
        item = FindMonthItem(listBox);
        Log($"[TF] after blank touch release: itemSelected={item?.IsSelected}");

        // 2) Same hold again — now the item is selected.
        TouchHoldAndSample(surface, onCard: false, tag: "TF2-blank-selected");

        // 3) Card hold (item already selected by now).
        TouchHoldAndSample(surface, onCard: true, tag: "TF3-card-selected");

        window.Close();
        Log("=== END TOUCH-FIRST SEQUENCE ===");
    }

    // ---------------------------------------------------------- view phases

    private sealed class Surface
    {
        public required Window Window { get; init; }
        public required MobileMainView View { get; init; }
        public required ListBox ListBox { get; init; }
    }

    private static void RunViewPhases()
    {
        var fixture = MobileShellFixture.Create();

        // Seed the timeline service BEFORE the first populated
        // refresh (the stream is built from its Days): three days in
        // the current month, two in the previous month (two month
        // containers, several cards).
        var today = DateOnly.FromDateTime(DateTime.Today);
        Seed(fixture, today, "今天的日记");
        Seed(fixture, today.AddDays(-1), "昨天的日记");
        Seed(fixture, today.AddDays(-2), "前天的日记");
        var prevMonth = today.AddMonths(-1);
        Seed(fixture, new DateOnly(prevMonth.Year, prevMonth.Month, 15), "上月十五");
        Seed(fixture, new DateOnly(prevMonth.Year, prevMonth.Month, 3), "上月三号");

        var view = new MobileMainView { DataContext = fixture.Shell };
        var window = new Window { Content = view, Width = 400, Height = 800 };
        window.Show();
        window.Measure(new Size(400, 800));
        window.Arrange(new Rect(0, 0, 400, 800));
        PumpDispatcher(300);

        var listBox = view.FindControl<ListBox>("DiaryListBox")!;
        var surface = new Surface { Window = window, View = view, ListBox = listBox };

        Log("=== PHASE 0: attached, before populated refresh settles ===");
        LogVariants(surface, "P0");
        SampleRest(surface, "P0");

        // The shell VM's own InitializeAsync refresh may already have
        // run against the seeded repo; drive one explicit refresh
        // through the production path anyway and wait for containers.
        _ = fixture.Shell.Diary.RefreshDiaryAsync();
        var populated = WaitFor(() => FindCard(view) is not null, 10_000);
        PumpDispatcher(300);
        Log($"populated={populated}");
        Log("=== PHASE 1: first populated realization ===");
        LogVariants(surface, "P1");
        SampleRest(surface, "P1");
        HoldAndSample(surface, onCard: true, tag: "P1-card");
        HoldAndSample(surface, onCard: false, tag: "P1-blank");

        Log("=== PHASE 1T: TOUCH holds on the first realization (device input kind) ===");
        TouchHoldAndSample(surface, onCard: true, tag: "P1T-card");
        TouchHoldAndSample(surface, onCard: false, tag: "P1T-blank");

        Log("=== PHASE 2: after scrolling (container recycling) ===");
        var scroller = listBox.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroller is not null)
        {
            scroller.Offset = new Vector(0, Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height));
            PumpDispatcher(300);
            scroller.Offset = new Vector(0, 0);
            PumpDispatcher(300);
        }

        SampleRest(surface, "P2");
        HoldAndSample(surface, onCard: true, tag: "P2-card");
        HoldAndSample(surface, onCard: false, tag: "P2-blank");

        Log("=== PHASE 3: after a second data refresh ===");
        _ = fixture.Shell.Diary.RefreshDiaryAsync();
        WaitFor(() => FindCard(view) is not null, 10_000);
        PumpDispatcher(300);
        SampleRest(surface, "P3");
        HoldAndSample(surface, onCard: true, tag: "P3-card");

        Log("=== PHASE 4: theme-variant flips on the window ===");
        window.RequestedThemeVariant = ThemeVariant.Light;
        PumpDispatcher(300);
        LogVariants(surface, "P4-light");
        SampleRest(surface, "P4-light");
        HoldAndSample(surface, onCard: true, tag: "P4-light-card");
        HoldAndSample(surface, onCard: false, tag: "P4-light-blank");
        window.RequestedThemeVariant = ThemeVariant.Dark;
        PumpDispatcher(300);
        LogVariants(surface, "P4-dark");
        SampleRest(surface, "P4-dark");
        HoldAndSample(surface, onCard: true, tag: "P4-dark-card");
        window.RequestedThemeVariant = null;
        PumpDispatcher(300);
        LogVariants(surface, "P4-inherit");
        SampleRest(surface, "P4-inherit");
        HoldAndSample(surface, onCard: true, tag: "P4-inherit-card");

        Log("=== PHASE 5: second MobileMainView instance (factory re-run) ===");
        var view2 = new MobileMainView { DataContext = fixture.Shell };
        var window2 = new Window { Content = view2, Width = 400, Height = 800 };
        window2.Show();
        window2.Measure(new Size(400, 800));
        window2.Arrange(new Rect(0, 0, 400, 800));
        PumpDispatcher(300);
        var listBox2 = view2.FindControl<ListBox>("DiaryListBox")!;
        var surface2 = new Surface { Window = window2, View = view2, ListBox = listBox2 };
        LogVariants(surface2, "P5");
        SampleRest(surface2, "P5");
        HoldAndSample(surface2, onCard: true, tag: "P5-card");
        window2.Close();

        Log("=== PHASE 6: detach / reattach the first view ===");
        window.Content = null;
        PumpDispatcher(200);
        window.Content = view;
        PumpDispatcher(300);
        SampleRest(surface, "P6");
        HoldAndSample(surface, onCard: true, tag: "P6-card");

        window.Close();
    }

    private static void Seed(MobileShellFixture fixture, DateOnly date, string title)
    {
        fixture.TimelineService.Days.Add(new DiaryTimelineDay(
            date,
            [new DiaryTimelineEntry(
                Guid.NewGuid(),
                title,
                title + " 的正文内容，用来撑起卡片高度。",
                null,
                null,
                [],
                false,
                false,
                new DateTimeOffset(date, new TimeOnly(10, 0), TimeSpan.Zero))]));
    }

    // ---------------------------------------------------------- sampling

    private static Button? FindCard(Control root) =>
        root.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("diary-card"));

    private static ListBoxItem? FindMonthItem(ListBox listBox) =>
        listBox.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault();

    private static ContentPresenter? OwnPresenter(TemplatedControl control) =>
        control.GetVisualChildren().OfType<ContentPresenter>().FirstOrDefault()
        ?? control.GetVisualDescendants().OfType<ContentPresenter>().FirstOrDefault();

    private static string BrushText(IBrush? brush) => brush switch
    {
        null => "<null>",
        ISolidColorBrush solid => $"solid {solid.Color} op={solid.Opacity:0.##}",
        _ => brush.GetType().Name,
    };

    private static void LogVariants(Surface s, string tag)
    {
        var card = FindCard(s.View);
        Log($"[{tag}] variants: app Req={Application.Current!.RequestedThemeVariant} Act={Application.Current.ActualThemeVariant}; "
            + $"window Req={s.Window.RequestedThemeVariant} Act={s.Window.ActualThemeVariant}; "
            + $"view Act={s.View.ActualThemeVariant}; card Act={card?.ActualThemeVariant.ToString() ?? "<no card>"}");
    }

    private static void SampleRest(Surface s, string tag)
    {
        var card = FindCard(s.View);
        var item = FindMonthItem(s.ListBox);
        Log($"[{tag}] REST cardBtn BG={BrushText(card?.Background)} presenter BG={BrushText(card is null ? null : OwnPresenter(card)?.Background)}; "
            + $"item BG={BrushText(item?.Background)} itemPresenter BG={BrushText(item is null ? null : OwnPresenter(item)?.Background)}; "
            + $"listBox BG={BrushText(s.ListBox.Background)}");
    }

    private static Point BlankPoint(Surface s, Control card)
    {
        // The date rail: the 54-wide column left of the card button,
        // inside the month ListBoxItem but outside any card — at the
        // card's vertical center the rail is empty background.
        var cardTopLeft = card.TranslatePoint(new Point(0, 0), s.Window) ?? new Point();
        var item = FindMonthItem(s.ListBox);
        var itemTopLeft = item?.TranslatePoint(new Point(0, 0), s.Window) ?? new Point();
        return new Point(itemTopLeft.X + 30, cardTopLeft.Y + card.Bounds.Height / 2);
    }

    private static void HoldAndSample(Surface s, bool onCard, string tag)
    {
        var card = FindCard(s.View);
        if (card is null)
        {
            Log($"[{tag}] no card realized; skipped");
            return;
        }

        var point = onCard ? CenterInWindow(card, s.Window) : BlankPoint(s, card);
        Log($"[{tag}] MOUSE hold at {(onCard ? "card" : "blank")} point={point}");

        s.Window.MouseDown(point, MouseButton.Left);
        SampleDuringHold(s, tag + "@120ms", point);
        PumpDispatcher(600);
        SampleDuringHold(s, tag + "@720ms", point);
        PumpDispatcher(700);
        SampleDuringHold(s, tag + "@1420ms", point);
        s.Window.MouseUp(point, MouseButton.Left);
        PumpDispatcher(120);
    }

    private static void TouchHoldAndSample(Surface s, bool onCard, string tag)
    {
        var card = FindCard(s.View);
        if (card is null)
        {
            Log($"[{tag}] no card realized; skipped");
            return;
        }

        var point = onCard ? CenterInWindow(card, s.Window) : BlankPoint(s, card);
        Log($"[{tag}] TOUCH hold at {(onCard ? "card" : "blank")} point={point}");

        var pointer = s.Window.TouchBegin(point, RawInputModifiers.None);
        SampleDuringHold(s, tag + "@120ms", point);
        PumpDispatcher(600);
        SampleDuringHold(s, tag + "@720ms", point);
        PumpDispatcher(700);
        SampleDuringHold(s, tag + "@1420ms", point);
        if (pointer is not null)
        {
            s.Window.TouchEnd(pointer, point, RawInputModifiers.None);
        }

        PumpDispatcher(120);
    }

    private static void SampleDuringHold(Surface s, string tag, Point point)
    {
        var card = FindCard(s.View);
        var item = FindMonthItem(s.ListBox);
        var cardPresenter = card is null ? null : OwnPresenter(card);
        var itemPresenter = item is null ? null : OwnPresenter(item);
        var scp = s.ListBox.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault();
        var pixelAtPoint = SamplePixel(s.Window, point);
        Log($"[{tag}] cardPresenter BG={BrushText(cardPresenter?.Background)} border={BrushText(cardPresenter?.BorderBrush)}; "
            + $"itemPresenter BG={BrushText(itemPresenter?.Background)} itemSelected={item?.IsSelected}; "
            + $"scp BG={BrushText(scp?.Background)}; pixelAvg@point={pixelAtPoint}");
    }

    private static Point CenterInWindow(Control control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), window) ?? new Point();
        return new Point(topLeft.X + control.Bounds.Width / 2, topLeft.Y + control.Bounds.Height / 2);
    }

    private static string SamplePixel(Window window, Point point)
    {
        try
        {
            using var frame = window.CaptureRenderedFrame();
            if (frame is null)
            {
                return "<no frame>";
            }

            using var fb = frame.Lock();
            // Region average (13x13) around the point: single pixels
            // land on text glyphs and antialiasing edges, which made
            // the first run's pixel column unreadable.
            const int radius = 6;
            var cx = Math.Clamp((int)point.X, 0, frame.PixelSize.Width - 1);
            var cy = Math.Clamp((int)point.Y, 0, frame.PixelSize.Height - 1);
            long sum0 = 0, sum1 = 0, sum2 = 0, sum3 = 0;
            var count = 0;
            for (var yy = Math.Max(0, cy - radius); yy <= Math.Min(frame.PixelSize.Height - 1, cy + radius); yy++)
            {
                for (var xx = Math.Max(0, cx - radius); xx <= Math.Min(frame.PixelSize.Width - 1, cx + radius); xx++)
                {
                    var offset = yy * fb.RowBytes + xx * 4;
                    sum0 += System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset);
                    sum1 += System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset + 1);
                    sum2 += System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset + 2);
                    sum3 += System.Runtime.InteropServices.Marshal.ReadByte(fb.Address, offset + 3);
                    count++;
                }
            }

            var avg0 = sum0 / count;
            var avg1 = sum1 / count;
            var avg2 = sum2 / count;
            var avg3 = sum3 / count;
            return fb.Format == Avalonia.Platform.PixelFormat.Rgba8888
                ? $"rgba({avg0},{avg1},{avg2},{avg3})"
                : $"rgba({avg2},{avg1},{avg0},{avg3})";
        }
        catch (Exception ex)
        {
            return "<pixel failed: " + ex.GetType().Name + ": " + ex.Message + ">";
        }
    }

    // ---------------------------------------------------------- plumbing

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            PumpDispatcher(60);
        }

        return condition();
    }

    private static void PumpDispatcher(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }
}
