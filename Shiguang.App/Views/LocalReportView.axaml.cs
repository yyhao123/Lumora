using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;

namespace Shiguang.App.Views;

/// <summary>
/// 本地年报/月报 host plumbing: forwards the view-model's close
/// request, applies the approved mockup's narrow (&lt;640) layout —
/// controls in two rows, summary stays 3 columns, writing 2×2,
/// year cards 2×3, dual card and donut stack, insights one
/// column, local pill hidden — and the legend-hover donut dim.
/// </summary>
public partial class LocalReportView : UserControl
{
    private LocalReportViewModel? _viewModel;
    private bool _narrow;

    public LocalReportView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnSizeChanged;
        // The view is sized (ApplyLayout runs) before
        // PrepareAsync populates the stat lists, so the
        // UniformGrid panels do not exist yet and the narrow
        // column count is silently skipped — writing stats
        // then stay 4-across on a phone and overlap. Re-apply
        // whenever a list lays out (items arriving included).
        WritingStatsList.LayoutUpdated += (_, _) => ApplyPanelColumns();
        YearStatsList.LayoutUpdated += (_, _) => ApplyPanelColumns();
        InsightsList.LayoutUpdated += (_, _) => ApplyPanelColumns();
        LegendList.AddHandler(PointerEnteredEvent, OnLegendPointerEntered,
            RoutingStrategies.Bubble, handledEventsToo: true);
        LegendList.PointerExited += (_, _) => CategoryDonut.HighlightIndex = -1;
    }

    public event EventHandler? CloseRequested;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnViewModelCloseRequested;
        }

        _viewModel = DataContext as LocalReportViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnViewModelCloseRequested;
        }
    }

    private void OnViewModelCloseRequested(object? sender, EventArgs e) =>
        CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnLegendPointerEntered(object? sender, PointerEventArgs e)
    {
        // Legend row hover dims the other donut segments to .22.
        for (var current = e.Source as Visual;
             current is not null;
             current = current.GetVisualParent())
        {
            if (current is Control { DataContext: AccountingBarViewModel item }
                && _viewModel is not null)
            {
                CategoryDonut.HighlightIndex =
                    _viewModel.CategoryBars.IndexOf(item);
                return;
            }
        }
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ApplyLayout(e.NewSize.Width);

    private static UniformGrid? PanelOf(ItemsControl list) =>
        list.GetVisualDescendants().OfType<UniformGrid>().FirstOrDefault();

    private void ApplyLayout(double width)
    {
        if (width <= 0)
        {
            return;
        }

        var narrow = width < 640;
        _narrow = narrow;
        Classes.Set("narrow", narrow);
        ReportPanel.Classes.Set("narrow", narrow);

        // Phone: the report surface is the full screen (mockup
        // 390 frame padding 20/16/18); desktop: centred panel.
        ReportPanel.Padding = narrow
            ? new Thickness(16, 20, 16, 18)
            : new Thickness(34, 26, 34, 22);
        ReportPanel.Margin = narrow
            ? new Thickness(0)
            : new Thickness(16, 18, 16, 28);
        ReportPanel.CornerRadius = narrow
            ? new CornerRadius(0)
            : new CornerRadius(20);
        ReportPanel.MaxWidth = narrow ? double.PositiveInfinity : 920;
        LocalPill.IsVisible = !narrow;
        DailySubtitle.IsVisible = !narrow;
        MoneyStatsList.Margin = narrow
            ? new Thickness(-4.5, 0)
            : new Thickness(-7, 0);
        YearStatsList.Margin = narrow
            ? new Thickness(-4.5)
            : new Thickness(-7);
        DailyChart.NarrowAxis = narrow;
        YearMoneyChart.NarrowAxis = narrow;
        YearWordsChart.NarrowAxis = narrow;

        // Controls: wide = segment left, pickers right on one row;
        // narrow = segment full width, pickers+arrows second row.
        if (narrow)
        {
            ControlsGrid.ColumnDefinitions = new ColumnDefinitions("*");
            ControlsGrid.RowDefinitions = new RowDefinitions("Auto,12,Auto");
            Grid.SetRow(SegmentBorder, 0);
            Grid.SetColumn(SegmentBorder, 0);
            SegmentBorder.HorizontalAlignment =
                Avalonia.Layout.HorizontalAlignment.Stretch;
            Grid.SetRow(PickerGrid, 2);
            Grid.SetColumn(PickerGrid, 0);
            PickerGrid.ColumnDefinitions = new ColumnDefinitions("*,*,40,40");
            YearPicker.MinWidth = 0;
            MonthPicker.MinWidth = 0;
        }
        else
        {
            ControlsGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto");
            ControlsGrid.RowDefinitions = new RowDefinitions("Auto,Auto");
            Grid.SetRow(SegmentBorder, 0);
            Grid.SetColumn(SegmentBorder, 0);
            SegmentBorder.HorizontalAlignment =
                Avalonia.Layout.HorizontalAlignment.Left;
            Grid.SetRow(PickerGrid, 0);
            Grid.SetColumn(PickerGrid, 2);
            PickerGrid.ColumnDefinitions =
                new ColumnDefinitions("Auto,Auto,40,40");
            YearPicker.MinWidth = 104;
            MonthPicker.MinWidth = 76;
        }

        ApplyPanelColumns();

        // Dual card: 1.45fr:1fr side by side, stacked when narrow.
        if (narrow)
        {
            DualGrid.ColumnDefinitions = new ColumnDefinitions("*");
            DualGrid.RowDefinitions = new RowDefinitions("Auto,16,Auto");
            Grid.SetRow(MoodCard, 2);
            Grid.SetColumn(MoodCard, 0);
        }
        else
        {
            DualGrid.ColumnDefinitions = new ColumnDefinitions("1.45*,16,1*");
            DualGrid.RowDefinitions = new RowDefinitions("Auto");
            Grid.SetRow(MoodCard, 0);
            Grid.SetColumn(MoodCard, 2);
        }

        // Donut: ring left + legend right; narrow ring centred
        // above the legend (164px ring).
        var donutHost = DonutGrid.Children[0] as Grid;
        if (narrow)
        {
            DonutGrid.ColumnDefinitions = new ColumnDefinitions("*");
            DonutGrid.RowDefinitions = new RowDefinitions("Auto,8,Auto");
            if (donutHost is not null)
            {
                donutHost.Width = 164;
                donutHost.Height = 164;
                donutHost.HorizontalAlignment =
                    Avalonia.Layout.HorizontalAlignment.Center;
                Grid.SetRow(donutHost, 0);
                Grid.SetColumn(donutHost, 0);
            }

            Grid.SetRow(LegendList, 2);
            Grid.SetColumn(LegendList, 0);
            LegendList.Margin = new Thickness(0);
        }
        else
        {
            DonutGrid.ColumnDefinitions = new ColumnDefinitions("Auto,*");
            DonutGrid.RowDefinitions = new RowDefinitions("Auto");
            if (donutHost is not null)
            {
                donutHost.Width = 176;
                donutHost.Height = 176;
                donutHost.HorizontalAlignment =
                    Avalonia.Layout.HorizontalAlignment.Stretch;
                Grid.SetRow(donutHost, 0);
                Grid.SetColumn(donutHost, 0);
            }

            Grid.SetRow(LegendList, 0);
            Grid.SetColumn(LegendList, 1);
            LegendList.Margin = new Thickness(26, 0, 0, 0);
        }

        DailyChart.Height = narrow ? 196 : 212;
        YearMoneyChart.Height = narrow ? 186 : 202;
        YearWordsChart.Height = narrow ? 186 : 202;
    }

    private void ApplyPanelColumns()
    {
        // Only touch Columns on a real change: this runs from
        // LayoutUpdated, and setting it unconditionally would
        // invalidate layout again every pass.
        if (PanelOf(WritingStatsList) is { } writing
            && writing.Columns != (_narrow ? 2 : 4))
        {
            writing.Columns = _narrow ? 2 : 4;
        }

        if (PanelOf(YearStatsList) is { } yearStats
            && yearStats.Columns != (_narrow ? 2 : 3))
        {
            yearStats.Columns = _narrow ? 2 : 3;
        }

        if (PanelOf(InsightsList) is { } insights
            && insights.Columns != (_narrow ? 1 : 4))
        {
            insights.Columns = _narrow ? 1 : 4;
        }
    }

    /// <summary>Current layout tier, for structure tests.</summary>
    public bool IsNarrowLayout => _narrow;
}
