using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// Mockup-fidelity chart primitives for the accounting surface
/// (2026-12-24 approved mockups): rounded progress bars, the
/// statistics donut, the goal-detail progress ring, the asset
/// stacked share bar and the 6-month asset trend line. The stock
/// ProgressBar template (square track, system accent) is what made
/// the first implementation read as a different design, so these
/// draw exactly the mockup shapes: pill track #2a2e37, amber fill,
/// flat-cap donut segments in category colours.
/// </summary>
public sealed class AcctBar : Control
{
    public static readonly StyledProperty<double> PercentProperty =
        AvaloniaProperty.Register<AcctBar, double>(nameof(Percent));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<AcctBar, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<AcctBar, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> BarHeightProperty =
        AvaloniaProperty.Register<AcctBar, double>(nameof(BarHeight), 8);

    public static readonly StyledProperty<string?> FillHexProperty =
        AvaloniaProperty.Register<AcctBar, string?>(nameof(FillHex));

    /// <summary>Android mockup progress gradient end colour (goal colour → colour+cc).</summary>
    public static readonly StyledProperty<bool> GradientProperty =
        AvaloniaProperty.Register<AcctBar, bool>(nameof(Gradient));

    static AcctBar()
    {
        AffectsRender<AcctBar>(PercentProperty, FillProperty, TrackProperty, BarHeightProperty, FillHexProperty, GradientProperty);
        AffectsMeasure<AcctBar>(BarHeightProperty);
    }

    public double Percent
    {
        get => GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public double BarHeight
    {
        get => GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    public string? FillHex
    {
        get => GetValue(FillHexProperty);
        set => SetValue(FillHexProperty, value);
    }

    public bool Gradient
    {
        get => GetValue(GradientProperty);
        set => SetValue(GradientProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, BarHeight);

    public override void Render(DrawingContext context)
    {
        var h = BarHeight;
        var w = Bounds.Width;
        if (w <= 0 || h <= 0)
        {
            return;
        }

        var radius = h / 2;
        if (Track is not null)
        {
            context.DrawRectangle(Track, null, new RoundedRect(new Rect(0, 0, w, h), radius));
        }

        var fraction = Math.Clamp(Percent, 0, 100) / 100.0;
        IBrush? fill = FillHex is not null
            ? Gradient
                ? new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.Parse(FillHex), 0),
                        new GradientStop(
                            Color.Parse("#CC" + FillHex.TrimStart('#')), 1),
                    },
                }
                : new SolidColorBrush(Color.Parse(FillHex))
            : Fill;
        if (fraction > 0 && fill is not null)
        {
            var fillWidth = Math.Max(h, w * fraction);
            context.DrawRectangle(fill, null,
                new RoundedRect(new Rect(0, 0, Math.Min(fillWidth, w), h), radius));
        }
    }
}

/// <summary>Stacked share bar (asset overview): coloured segments, 2px gaps, pill ends.</summary>
public sealed class AcctStackedBar : Control
{
    public static readonly StyledProperty<IEnumerable<AccountingAssetItemViewModel>?> ItemsProperty =
        AvaloniaProperty.Register<AcctStackedBar, IEnumerable<AccountingAssetItemViewModel>?>(nameof(Items));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<AcctStackedBar, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> BarHeightProperty =
        AvaloniaProperty.Register<AcctStackedBar, double>(nameof(BarHeight), 12);

    public static readonly StyledProperty<bool> UsePhoneColorsProperty =
        AvaloniaProperty.Register<AcctStackedBar, bool>(nameof(UsePhoneColors));

    static AcctStackedBar()
    {
        AffectsRender<AcctStackedBar>(
            ItemsProperty, TrackProperty, BarHeightProperty, UsePhoneColorsProperty);
        AffectsMeasure<AcctStackedBar>(BarHeightProperty);
    }

    public double BarHeight
    {
        get => GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    public bool UsePhoneColors
    {
        get => GetValue(UsePhoneColorsProperty);
        set => SetValue(UsePhoneColorsProperty, value);
    }

    public IEnumerable<AccountingAssetItemViewModel>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsFinite(availableSize.Width) ? availableSize.Width : 0, BarHeight);

    public override void Render(DrawingContext context)
    {
        var h = BarHeight;
        var w = Bounds.Width;
        if (w <= 0)
        {
            return;
        }

        if (Track is not null)
        {
            context.DrawRectangle(Track, null, new RoundedRect(new Rect(0, 0, w, h), h / 2));
        }

        var items = Items?.Where(i => i.SharePercent > 0).ToList() ?? [];
        if (items.Count == 0)
        {
            return;
        }

        using (context.PushClip(new RoundedRect(new Rect(0, 0, w, h), h / 2)))
        {
            var x = 0.0;
            for (var i = 0; i < items.Count; i++)
            {
                var segWidth = w * Math.Clamp(items[i].SharePercent, 0, 100) / 100.0;
                if (i == items.Count - 1)
                {
                    segWidth = w - x;
                }

                var brush = new SolidColorBrush(Color.Parse(
                    UsePhoneColors ? items[i].PhoneColorHex : items[i].ColorHex));
                var gap = UsePhoneColors ? 0 : 2;
                var drawWidth = i == items.Count - 1 ? segWidth : Math.Max(0, segWidth - gap);
                if (drawWidth > 0)
                {
                    context.DrawRectangle(brush, null, new Rect(x, 0, drawWidth, h));
                }

                x += segWidth;
            }
        }
    }
}

/// <summary>Donut chart (statistics category share) with flat-cap coloured segments.</summary>
public sealed class AcctDonutChart : Control
{
    public static readonly StyledProperty<IEnumerable<AccountingBarViewModel>?> SegmentsProperty =
        AvaloniaProperty.Register<AcctDonutChart, IEnumerable<AccountingBarViewModel>?>(nameof(Segments));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<AcctDonutChart, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<AcctDonutChart, double>(nameof(Thickness), 26);

    /// <summary>Legend-hover highlight: other segments dim to
    /// opacity .22 (report mockup). -1 = no highlight.</summary>
    public static readonly StyledProperty<int> HighlightIndexProperty =
        AvaloniaProperty.Register<AcctDonutChart, int>(nameof(HighlightIndex), -1);

    static AcctDonutChart()
    {
        AffectsRender<AcctDonutChart>(
            SegmentsProperty, TrackProperty, ThicknessProperty, HighlightIndexProperty);
    }

    public int HighlightIndex
    {
        get => GetValue(HighlightIndexProperty);
        set => SetValue(HighlightIndexProperty, value);
    }

    public IEnumerable<AccountingBarViewModel>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= Thickness)
        {
            return;
        }

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (size - Thickness) / 2;
        if (Track is not null)
        {
            context.DrawEllipse(null, new Pen(Track, Thickness), center, radius, radius);
        }

        var segments = Segments?.Where(s => s.SharePercent > 0).ToList() ?? [];
        var total = segments.Sum(s => s.SharePercent);
        if (total <= 0)
        {
            return;
        }

        // Start at 12 o'clock, clockwise, 2° gap between segments
        // (mockup donut separates slices with the card colour).
        var angle = -90.0;
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var sweep = segment.SharePercent / total * 360.0;
            // ~2.5px arc gap between segments (mockup细缝）.
            var gapDegrees = segments.Count > 1
                ? 2.5 / (2 * Math.PI * radius) * 360.0
                : 0;
            var drawSweep = Math.Max(1, sweep - gapDegrees);
            var color = Color.Parse(segment.ColorHex);
            if (HighlightIndex >= 0 && HighlightIndex != i)
            {
                color = Color.FromArgb(56, color.R, color.G, color.B);
            }

            DrawArc(context, center, radius, angle, drawSweep,
                new Pen(new SolidColorBrush(color), Thickness));
            angle += sweep;
        }
    }

    internal static void DrawArc(
        DrawingContext context, Point center, double radius,
        double startDegrees, double sweepDegrees, Pen pen)
    {
        if (sweepDegrees >= 359.9)
        {
            context.DrawEllipse(null, pen, center, radius, radius);
            return;
        }

        var start = PointOnCircle(center, radius, startDegrees);
        var end = PointOnCircle(center, radius, startDegrees + sweepDegrees);
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, false);
            ctx.ArcTo(end, new Size(radius, radius), 0,
                sweepDegrees > 180, SweepDirection.Clockwise);
            ctx.EndFigure(false);
        }

        context.DrawGeometry(null, pen, geometry);
    }

    internal static Point PointOnCircle(Point center, double radius, double degrees)
    {
        var rad = degrees * Math.PI / 180.0;
        return new Point(center.X + radius * Math.Cos(rad), center.Y + radius * Math.Sin(rad));
    }
}

/// <summary>Goal-detail progress ring: amber arc on track, percent text overlaid in XAML.</summary>
public sealed class AcctRingChart : Control
{
    public static readonly StyledProperty<double> PercentProperty =
        AvaloniaProperty.Register<AcctRingChart, double>(nameof(Percent));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<AcctRingChart, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<IBrush?> TrackProperty =
        AvaloniaProperty.Register<AcctRingChart, IBrush?>(nameof(Track));

    public static readonly StyledProperty<double> ThicknessProperty =
        AvaloniaProperty.Register<AcctRingChart, double>(nameof(Thickness), 14);

    static AcctRingChart()
    {
        AffectsRender<AcctRingChart>(PercentProperty, FillProperty, TrackProperty, ThicknessProperty);
    }

    public double Percent
    {
        get => GetValue(PercentProperty);
        set => SetValue(PercentProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public double Thickness
    {
        get => GetValue(ThicknessProperty);
        set => SetValue(ThicknessProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= Thickness)
        {
            return;
        }

        var center = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = (size - Thickness) / 2;
        if (Track is not null)
        {
            context.DrawEllipse(null, new Pen(Track, Thickness), center, radius, radius);
        }

        var fraction = Math.Clamp(Percent, 0, 100) / 100.0;
        if (fraction > 0 && Fill is not null)
        {
            var pen = new Pen(Fill, Thickness, lineCap: PenLineCap.Round);
            AcctDonutChart.DrawArc(context, center, radius, -90, fraction * 360.0, pen);
        }
    }
}

/// <summary>Asset 6-month trend: amber 2.4px line, 13% area fill, solid last point.</summary>
public sealed class AcctTrendChart : Control
{
    public static readonly StyledProperty<IEnumerable<AccountingBarViewModel>?> PointsProperty =
        AvaloniaProperty.Register<AcctTrendChart, IEnumerable<AccountingBarViewModel>?>(nameof(Points));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<AcctTrendChart, IBrush?>(nameof(Stroke));

    /// <summary>Android mockup: hollow dots on every point, larger last dot.</summary>
    public static readonly StyledProperty<bool> DotsProperty =
        AvaloniaProperty.Register<AcctTrendChart, bool>(nameof(Dots));

    static AcctTrendChart()
    {
        AffectsRender<AcctTrendChart>(PointsProperty, StrokeProperty, DotsProperty);
    }

    public bool Dots
    {
        get => GetValue(DotsProperty);
        set => SetValue(DotsProperty, value);
    }

    public IEnumerable<AccountingBarViewModel>? Points
    {
        get => GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var points = Points?.ToList() ?? [];
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (points.Count == 0 || w <= 0 || h <= 0 || Stroke is null)
        {
            return;
        }

        var max = Math.Max(1, points.Max(p => p.ValueMinor));
        var min = Math.Min(0, points.Min(p => p.ValueMinor));
        var range = Math.Max(1, max - min);
        const double pad = 6;
        Point At(int i)
        {
            var x = points.Count == 1 ? w / 2 : pad + (w - pad * 2) * i / (points.Count - 1);
            var y = h - pad - (h - pad * 2) * (points[i].ValueMinor - min) / range;
            return new Point(x, y);
        }

        var coords = Enumerable.Range(0, points.Count).Select(At).ToList();
        if (Stroke is SolidColorBrush solid)
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(coords[0].X, h), true);
                foreach (var c in coords)
                {
                    ctx.LineTo(c);
                }

                ctx.LineTo(new Point(coords[^1].X, h));
                ctx.EndFigure(true);
            }

            var fillColor = solid.Color;
            context.DrawGeometry(
                new SolidColorBrush(Color.FromArgb(33, fillColor.R, fillColor.G, fillColor.B)),
                null, area);
        }

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(coords[0], false);
            foreach (var c in coords.Skip(1))
            {
                ctx.LineTo(c);
            }

            ctx.EndFigure(false);
        }

        context.DrawGeometry(null,
            new Pen(Stroke, 2.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), line);
        if (Dots)
        {
            var dotFill = new SolidColorBrush(Color.Parse("#1A1D22"));
            for (var i = 0; i < coords.Count; i++)
            {
                var r = i == coords.Count - 1 ? 4.5 : 3.0;
                context.DrawEllipse(dotFill, new Pen(Stroke, 2.5), coords[i], r, r);
            }
        }
        else
        {
            context.DrawEllipse(Stroke, null, coords[^1], 3.5, 3.5);
        }
    }
}
