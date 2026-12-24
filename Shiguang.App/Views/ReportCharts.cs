using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// Native chart primitives for the local year/month report
/// (2026-12-24 approved mockup, item-by-item contract): grouped
/// expense/income columns with a ¥ axis, zero-day ticks, the
/// highest day in bright amber, the current month outlined with
/// its value labelled, a blue words column chart, and the
/// 53×7 writing heatmap in the mockup's five absolute word
/// thresholds. Hover/tap shows the mockup tooltip. No chart
/// library; geometry and colours are the mockup's verbatim.
/// </summary>
public sealed class ReportColumnChart : Control
{
    public static readonly StyledProperty<IEnumerable<LocalReportPointViewModel>?> PointsProperty =
        AvaloniaProperty.Register<ReportColumnChart, IEnumerable<LocalReportPointViewModel>?>(
            nameof(Points));

    /// <summary>True: single blue words columns (year lower chart).
    /// False: expense/income column pairs.</summary>
    public static readonly StyledProperty<bool> WordsModeProperty =
        AvaloniaProperty.Register<ReportColumnChart, bool>(nameof(WordsMode));

    /// <summary>Daily style: dark-amber expense, brightest day in
    /// bright amber, value label over every non-zero column.</summary>
    public static readonly StyledProperty<bool> DailyStyleProperty =
        AvaloniaProperty.Register<ReportColumnChart, bool>(nameof(DailyStyle));

    /// <summary>Narrow axis: daily labels 1/10/20/月末， year
    /// labels odd months + December (mockup窄版横标更稀）.</summary>
    public static readonly StyledProperty<bool> NarrowAxisProperty =
        AvaloniaProperty.Register<ReportColumnChart, bool>(nameof(NarrowAxis));

    static ReportColumnChart()
    {
        AffectsRender<ReportColumnChart>(
            PointsProperty, WordsModeProperty, DailyStyleProperty, NarrowAxisProperty);
    }

    public bool NarrowAxis
    {
        get => GetValue(NarrowAxisProperty);
        set => SetValue(NarrowAxisProperty, value);
    }

    public ReportColumnChart()
    {
        PointerMoved += OnPointerMoved;
        PointerPressed += OnPointerMoved;
        PointerExited += (_, _) => SetHover(-1);
    }

    public IEnumerable<LocalReportPointViewModel>? Points
    {
        get => GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    public bool WordsMode
    {
        get => GetValue(WordsModeProperty);
        set => SetValue(WordsModeProperty, value);
    }

    public bool DailyStyle
    {
        get => GetValue(DailyStyleProperty);
        set => SetValue(DailyStyleProperty, value);
    }

    private int _hoverIndex = -1;
    private Point _hoverPoint;

    private static readonly Color ExpenseBrushColor = Color.Parse("#F6A609");
    private static readonly Color ExpenseDarkBrushColor = Color.Parse("#C47F06");
    private static readonly Color ExpenseBrightBrushColor = Color.Parse("#FFB92E");
    private static readonly Color IncomeBrushColor = Color.Parse("#45C483");
    private static readonly Color WordsBrushColor = Color.Parse("#5B8DEF");
    private static readonly Color AxisBrushColor = Color.Parse("#6E7787");
    private static readonly Color LabelBrushColor = Color.Parse("#9AA3B2");
    private static readonly Color GridBrushColor = Color.FromArgb(15, 255, 255, 255);
    private static readonly Color BaselineBrushColor = Color.FromArgb(56, 255, 255, 255);
    private static readonly Color ZeroTickBrushColor = Color.FromArgb(36, 255, 255, 255);
    private static readonly Color CurrentOutlineBrushColor = Color.Parse("#FFD98A");

    private double LeftPad => WordsMode ? 52 : DailyStyle ? 44 : 52;

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var points = Points?.ToList() ?? [];
        if (points.Count == 0 || Bounds.Width <= LeftPad)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var slot = (Bounds.Width - LeftPad - 8) / points.Count;
        var index = (int)((pos.X - LeftPad) / slot);
        _hoverPoint = pos;
        SetHover(index >= 0 && index < points.Count ? index : -1);
    }

    private void SetHover(int index)
    {
        if (_hoverIndex != index)
        {
            _hoverIndex = index;
            InvalidateVisual();
        }
        else if (index >= 0)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Nice axis step (mockup: ¥10/25/40…, words 7,500…).</summary>
    internal static double NiceStep(double maxValue, int targetTicks = 3)
    {
        if (maxValue <= 0)
        {
            return 1;
        }

        var rough = maxValue / targetTicks;
        double[] steps =
        [
            1, 2, 2.5, 5, 10, 20, 25, 40, 50, 100, 200, 250, 400, 500,
            1000, 2000, 2500, 4000, 5000, 7500, 10000, 20000, 25000,
            50000, 100000,
        ];
        foreach (var step in steps)
        {
            if (step >= rough)
            {
                return step;
            }
        }

        return Math.Pow(10, Math.Ceiling(Math.Log10(rough)));
    }

    public override void Render(DrawingContext context)
    {
        var points = Points?.ToList() ?? [];
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (points.Count == 0 || w <= LeftPad + 20 || h <= 40)
        {
            return;
        }

        // Brushes are created per render: static brushes carry
        // thread affinity and break across headless sessions.
        IBrush ExpenseBrush = new SolidColorBrush(ExpenseBrushColor);
        IBrush ExpenseDarkBrush = new SolidColorBrush(ExpenseDarkBrushColor);
        IBrush ExpenseBrightBrush = new SolidColorBrush(ExpenseBrightBrushColor);
        IBrush IncomeBrush = new SolidColorBrush(IncomeBrushColor);
        IBrush WordsBrush = new SolidColorBrush(WordsBrushColor);
        IBrush AxisBrush = new SolidColorBrush(AxisBrushColor);
        IBrush LabelBrush = new SolidColorBrush(LabelBrushColor);
        IBrush GridBrush = new SolidColorBrush(GridBrushColor);
        IBrush BaselineBrush = new SolidColorBrush(BaselineBrushColor);
        IBrush ZeroTickBrush = new SolidColorBrush(ZeroTickBrushColor);
        IBrush CurrentOutlineBrush = new SolidColorBrush(CurrentOutlineBrushColor);

        const double topPad = 24;
        const double bottomPad = 26;
        var plotH = h - topPad - bottomPad;
        var plotW = w - LeftPad - 8;
        var baseline = topPad + plotH;

        // Values in display units: yuan for money, words for words.
        double ValueOf(LocalReportPointViewModel p, bool income) => WordsMode
            ? p.Words
            : (income ? p.IncomeMinor : p.ExpenseMinor) / 100.0;
        var maxValue = points.Max(p => Math.Max(ValueOf(p, false), ValueOf(p, true)));
        var step = NiceStep(Math.Max(maxValue, WordsMode ? 1 : 10));
        var axisMax = Math.Max(step, Math.Ceiling(maxValue / step) * step);
        double Y(double value) => baseline - plotH * value / axisMax;

        // Gridlines + axis labels.
        var gridPen = new Pen(GridBrush, 1);
        for (var tick = 0.0; tick <= axisMax + 0.001; tick += step)
        {
            var y = Y(tick);
            context.DrawLine(gridPen, new Point(LeftPad, y), new Point(w - 8, y));
            var label = WordsMode
                ? tick.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)
                : "¥" + tick.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
            var text = new FormattedText(
                label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                Typeface.Default, 11.5, AxisBrush);
            context.DrawText(text,
                new Point(LeftPad - 8 - text.Width, y - text.Height / 2));
        }

        context.DrawLine(new Pen(BaselineBrush, 1),
            new Point(LeftPad, baseline), new Point(w - 8, baseline));

        var slot = plotW / points.Count;
        var maxExpense = points.Max(p => p.ExpenseMinor);
        for (var i = 0; i < points.Count; i++)
        {
            var point = points[i];
            var center = LeftPad + slot * i + slot / 2;
            if (WordsMode)
            {
                var barWidth = Math.Clamp(slot * 0.58, 3, 17);
                DrawColumn(context, center - barWidth / 2, barWidth,
                    point.Words, baseline, Y(point.Words), WordsBrush,
                    point.IsCurrent, ZeroTickBrush, CurrentOutlineBrush);
                if (point.IsCurrent && point.Words > 0)
                {
                    DrawValueLabel(context, center, Y(point.Words),
                        point.Words.ToString("N0", System.Globalization.CultureInfo.InvariantCulture), ExpenseBrightBrush);
                }

                continue;
            }

            var hasIncome = point.IncomeMinor != 0;
            var pairWidth = Math.Clamp(slot * 0.58, 3, DailyStyle ? 15 : 17);
            var expenseWidth = hasIncome ? pairWidth : pairWidth;
            var expenseX = hasIncome
                ? center - expenseWidth - 1
                : center - expenseWidth / 2;
            var expenseBrush = DailyStyle
                ? point.ExpenseMinor == maxExpense && maxExpense > 0
                    ? ExpenseBrightBrush
                    : ExpenseDarkBrush
                : ExpenseBrush;
            DrawColumn(context, expenseX, expenseWidth,
                point.ExpenseMinor, baseline, Y(ValueOf(point, false)),
                expenseBrush, point.IsCurrent, ZeroTickBrush,
                CurrentOutlineBrush);
            if (hasIncome)
            {
                DrawColumn(context, center + 1, expenseWidth,
                    point.IncomeMinor, baseline, Y(ValueOf(point, true)),
                    IncomeBrush, point.IsCurrent, ZeroTickBrush,
                    CurrentOutlineBrush);
            }

            // Value labels: every non-zero day (daily), only the
            // outlined current month (year), integer yuan.
            // Adjacent equal-height columns on a narrow slot would
            // overprint their value labels; label the run once.
            var labelSuppressed = DailyStyle && slot < 18 && i > 0
                && points[i - 1].ExpenseMinor == point.ExpenseMinor;
            if (DailyStyle && point.ExpenseMinor != 0 && !labelSuppressed)
            {
                DrawValueLabel(context, expenseX + expenseWidth / 2,
                    Y(ValueOf(point, false)),
                    Math.Round(point.ExpenseMinor / 100.0).ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
                    point.ExpenseMinor == maxExpense
                        ? ExpenseBrightBrush
                        : LabelBrush);
            }

            if (DailyStyle && hasIncome)
            {
                DrawValueLabel(context, center + 1 + expenseWidth / 2,
                    Y(ValueOf(point, true)),
                    Math.Round(point.IncomeMinor / 100.0).ToString("N0", System.Globalization.CultureInfo.InvariantCulture),
                    IncomeBrush);
            }

            if (!DailyStyle && point.IsCurrent && point.ExpenseMinor != 0)
            {
                DrawValueLabel(context, expenseX + expenseWidth / 2,
                    Y(ValueOf(point, false)),
                    "¥" + (point.ExpenseMinor / 100.0).ToString("N2", System.Globalization.CultureInfo.InvariantCulture),
                    ExpenseBrightBrush);
            }
        }

        // Axis labels under the baseline (mockup 11.5px, current
        // month bright amber bold).
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].Label.Length == 0)
            {
                continue;
            }

            if (NarrowAxis && DailyStyle
                && int.TryParse(points[i].Label, out var dayLabel)
                && dayLabel is not (1 or 10 or 20)
                && i != points.Count - 1)
            {
                continue;
            }

            if (NarrowAxis && !DailyStyle
                && i % 2 == 1 && i != points.Count - 1)
            {
                continue;
            }

            var center = LeftPad + slot * i + slot / 2;
            var text = new FormattedText(
                points[i].Label, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                points[i].IsCurrent
                    ? new Typeface(Typeface.Default.FontFamily,
                        FontStyle.Normal, FontWeight.Bold)
                    : Typeface.Default,
                11.5,
                points[i].IsCurrent ? ExpenseBrightBrush : AxisBrush);
            context.DrawText(text,
                new Point(center - text.Width / 2, baseline + 6));
        }

        if (_hoverIndex >= 0 && _hoverIndex < points.Count
            && points[_hoverIndex].TooltipText.Length > 0)
        {
            ReportTooltip.Draw(context, points[_hoverIndex].TooltipText,
                _hoverPoint, Bounds.Size);
        }
    }

    private static void DrawColumn(
        DrawingContext context, double x, double width, long rawValue,
        double baseline, double top, IBrush brush, bool outlined,
        IBrush zeroTickBrush, IBrush outlineBrush)
    {
        if (rawValue == 0)
        {
            // Zero tick on the baseline — the axis never breaks.
            context.DrawRectangle(zeroTickBrush, null,
                new Rect(x, baseline - 2, width, 2));
            return;
        }

        var height = Math.Max(3, baseline - top);
        var rect = new Rect(x, baseline - height, width, height);
        context.DrawRectangle(brush,
            outlined ? new Pen(outlineBrush, 1.4) : null,
            new RoundedRect(rect, 2.5));
    }

    private static void DrawValueLabel(
        DrawingContext context, double centerX, double columnTop,
        string label, IBrush brush)
    {
        var text = new FormattedText(
            label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(Typeface.Default.FontFamily, FontStyle.Normal,
                FontWeight.Bold),
            11.5, brush);
        context.DrawText(text,
            new Point(centerX - text.Width / 2, columnTop - text.Height - 4));
    }
}

/// <summary>Mockup tooltip: #0D0F12, radius 9, padding 7/11, 12.5px.</summary>
internal static class ReportTooltip
{
    public static void Draw(
        DrawingContext context, string label, Point anchor, Size bounds)
    {
        var text = new FormattedText(
            label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            Typeface.Default, 12.5, Brushes.White);
        var width = text.Width + 22;
        var height = text.Height + 14;
        var x = Math.Clamp(anchor.X - width / 2, 2, Math.Max(2, bounds.Width - width - 2));
        var y = anchor.Y - height - 10;
        if (y < 2)
        {
            y = anchor.Y + 14;
        }

        context.DrawRectangle(
            new SolidColorBrush(Color.Parse("#0D0F12")),
            new Pen(new SolidColorBrush(Color.FromArgb(31, 255, 255, 255)), 1),
            new RoundedRect(new Rect(x, y, width, height), 9));
        context.DrawText(text, new Point(x + 11, y + 7));
    }
}

/// <summary>Year writing heatmap: 53 week columns × 7 weekday rows
/// (Monday first), gap 2, radius 2.5, five absolute word levels.</summary>
public sealed class ReportHeatmapChart : Control
{
    public static readonly StyledProperty<IEnumerable<LocalReportHeatCellViewModel>?> CellsProperty =
        AvaloniaProperty.Register<ReportHeatmapChart, IEnumerable<LocalReportHeatCellViewModel>?>(
            nameof(Cells));

    public static readonly StyledProperty<int> OffsetProperty =
        AvaloniaProperty.Register<ReportHeatmapChart, int>(nameof(Offset));

    public static readonly StyledProperty<string?> TooltipFormatProperty =
        AvaloniaProperty.Register<ReportHeatmapChart, string?>(nameof(TooltipFormat));

    public static readonly StyledProperty<string?> TooltipNoneFormatProperty =
        AvaloniaProperty.Register<ReportHeatmapChart, string?>(nameof(TooltipNoneFormat));

    public static readonly StyledProperty<string?> WeekdayLabelsProperty =
        AvaloniaProperty.Register<ReportHeatmapChart, string?>(nameof(WeekdayLabels));

    public static readonly StyledProperty<string?> MonthLabelFormatProperty =
        AvaloniaProperty.Register<ReportHeatmapChart, string?>(nameof(MonthLabelFormat));

    static ReportHeatmapChart()
    {
        AffectsRender<ReportHeatmapChart>(
            CellsProperty, OffsetProperty, TooltipFormatProperty,
            TooltipNoneFormatProperty, WeekdayLabelsProperty, MonthLabelFormatProperty);
        AffectsMeasure<ReportHeatmapChart>(CellsProperty, OffsetProperty);
    }

    public ReportHeatmapChart()
    {
        PointerMoved += OnPointerMoved;
        PointerPressed += OnPointerMoved;
        PointerExited += (_, _) => SetHover(-1);
    }

    public IEnumerable<LocalReportHeatCellViewModel>? Cells
    {
        get => GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    /// <summary>Monday-first weekday offset of the first cell.</summary>
    public int Offset
    {
        get => GetValue(OffsetProperty);
        set => SetValue(OffsetProperty, value);
    }

    public string? TooltipFormat
    {
        get => GetValue(TooltipFormatProperty);
        set => SetValue(TooltipFormatProperty, value);
    }

    public string? TooltipNoneFormat
    {
        get => GetValue(TooltipNoneFormatProperty);
        set => SetValue(TooltipNoneFormatProperty, value);
    }

    /// <summary>Comma list for Mon/Wed/Fri/Sun rows.</summary>
    public string? WeekdayLabels
    {
        get => GetValue(WeekdayLabelsProperty);
        set => SetValue(WeekdayLabelsProperty, value);
    }

    public string? MonthLabelFormat
    {
        get => GetValue(MonthLabelFormatProperty);
        set => SetValue(MonthLabelFormatProperty, value);
    }

    private int _hoverIndex = -1;
    private Point _hoverPoint;

    private const double LabelGutter = 20;
    private const double MonthLabelHeight = 20;
    private const double Gap = 2;

    private static readonly Color AxisBrushColor = Color.Parse("#6E7787");

    // Mockup five levels: 0 / <600 / <1100 / <1700 / >=1700字.
    private static readonly Color[] LevelColors =
    [
        Color.Parse("#171A1F"),
        Color.Parse("#3D2E12"),
        Color.Parse("#6E500D"),
        Color.Parse("#B97E08"),
        Color.Parse("#FFB92E"),
    ];

    private int Weeks(int cellCount) =>
        Math.Max(1, (Offset + cellCount + 6) / 7);

    private double CellSize(double width, int cellCount)
    {
        var weeks = Weeks(cellCount);
        return Math.Max(3, (width - LabelGutter - (weeks - 1) * Gap) / weeks);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var count = Cells?.Count() ?? 0;
        var width = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : 820;
        var cell = CellSize(width, count);
        return new Size(width, MonthLabelHeight + 7 * cell + 6 * Gap);
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var cells = Cells?.ToList() ?? [];
        if (cells.Count == 0)
        {
            return;
        }

        var pos = e.GetPosition(this);
        var cell = CellSize(Bounds.Width, cells.Count);
        var column = (int)((pos.X - LabelGutter) / (cell + Gap));
        var row = (int)((pos.Y - MonthLabelHeight) / (cell + Gap));
        var index = column * 7 + row - Offset;
        _hoverPoint = pos;
        SetHover(row is >= 0 and < 7 && index >= 0 && index < cells.Count
            ? index
            : -1);
    }

    private void SetHover(int index)
    {
        _hoverIndex = index;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var cells = Cells?.ToList() ?? [];
        var w = Bounds.Width;
        if (cells.Count == 0 || w <= LabelGutter)
        {
            return;
        }

        var cell = CellSize(w, cells.Count);
        var labels = (WeekdayLabels ?? "一,三,五,日").Split(',');
        int[] labelRows = [0, 2, 4, 6];
        for (var i = 0; cell >= 7 && i < Math.Min(4, labels.Length); i++)
        {
            var row = labelRows[i];
            var text = new FormattedText(
                labels[i], CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 10, new SolidColorBrush(Color.Parse("#6E7787")));
            context.DrawText(text, new Point(
                Math.Max(0, LabelGutter - 6 - text.Width),
                MonthLabelHeight + row * (cell + Gap) + (cell - text.Height) / 2));
        }

        var labelledMonths = new HashSet<int>();
        for (var i = 0; i < cells.Count; i++)
        {
            var index = Offset + i;
            var column = index / 7;
            var row = index % 7;
            var x = LabelGutter + column * (cell + Gap);
            var y = MonthLabelHeight + row * (cell + Gap);
            var brush = new SolidColorBrush(
                LevelColors[Math.Clamp(cells[i].Level, 0, 4)]);
            context.DrawRectangle(brush, null,
                new RoundedRect(new Rect(x, y, cell, cell),
                    Math.Min(2.5, cell / 3)));

            if (labelledMonths.Add(cells[i].Date.Month)
                && (cell >= 8 || cells[i].Date.Month % 2 == 1))
            {
                var label = MonthLabelFormat is null
                    ? $"{cells[i].Date.Month}月"
                    : string.Format(MonthLabelFormat, cells[i].Date.Month);
                var text = new FormattedText(
                    label, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, Typeface.Default, 11,
                    new SolidColorBrush(Color.Parse("#6E7787")));
                // Centred over the month's first week; January
                // left-aligned so it never clips (mockup).
                var labelX = cells[i].Date.Month == 1
                    ? x
                    : x + cell / 2 - text.Width / 2;
                context.DrawText(text, new Point(Math.Max(LabelGutter, labelX), 0));
            }
        }

        if (_hoverIndex >= 0 && _hoverIndex < cells.Count)
        {
            var hovered = cells[_hoverIndex];
            var label = hovered.Words > 0 && TooltipFormat is not null
                ? string.Format(TooltipFormat,
                    hovered.Date.Year, hovered.Date.Month, hovered.Date.Day,
                    hovered.Words.ToString("N0", System.Globalization.CultureInfo.InvariantCulture))
                : TooltipNoneFormat is not null
                    ? string.Format(TooltipNoneFormat,
                        hovered.Date.Year, hovered.Date.Month, hovered.Date.Day)
                    : string.Empty;
            if (label.Length > 0)
            {
                ReportTooltip.Draw(context, label, _hoverPoint, Bounds.Size);
            }
        }
    }
}
