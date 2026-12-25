using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Accounting;
using Shiguang.Core.Entities;
using Shiguang.Core.Reports;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>One tappable 大事记 row in the local report.</summary>
public sealed class LocalReportHighlightItemViewModel
{
    public required Guid EntryId { get; init; }
    public required string DateText { get; init; }
    public required string Title { get; init; }
    public required string MoodText { get; init; }
}

/// <summary>One month group of 大事记 rows.</summary>
public sealed class LocalReportHighlightGroupViewModel
{
    public required string MonthText { get; init; }
    public required IReadOnlyList<LocalReportHighlightItemViewModel> Items { get; init; }
}

/// <summary>One stat card （汇总三卡 / 写作四格 / 年度六卡）.</summary>
public sealed class LocalReportStatViewModel
{
    public required string Label { get; init; }
    public required string Value { get; init; }
    public string Unit { get; init; } = string.Empty;
    public string Sub { get; init; } = string.Empty;
    public string IconGlyph { get; init; } = string.Empty;
    public string IconColorHex { get; init; } = "#9AA3B2";
    public bool IsAccent { get; init; }
    public bool IsGreen { get; init; }
    public bool IsSalmon { get; init; }

    /// <summary>Writing-cell hairline; first cell has none (mockup).</summary>
    public Thickness DividerThickness { get; init; } = new(1, 0, 0, 0);

    public IBrush IconBrush => new SolidColorBrush(Color.Parse(IconColorHex));
}

/// <summary>One column point: a day of the month report, or a month
/// of the year report (expense/income bars + writing words line).</summary>
public sealed class LocalReportPointViewModel
{
    public required string Label { get; init; }
    public required long ExpenseMinor { get; init; }
    public required long IncomeMinor { get; init; }
    public long Words { get; init; }
    public bool IsCurrent { get; init; }
    public string TooltipText { get; init; } = string.Empty;
}

/// <summary>One year mood bar row: name + bar + N篇 · P%.</summary>
public sealed class LocalReportMoodItemViewModel
{
    public required string Name { get; init; }
    public required string CountText { get; init; }
    public required string ColorHex { get; init; }
    public required double Percent { get; init; }

    public IBrush ColorBrush => new SolidColorBrush(Color.Parse(ColorHex));
}

/// <summary>One month mood dot: one entry; grey when untagged.</summary>
public sealed class LocalReportMoodDotViewModel
{
    public required string ColorHex { get; init; }
    public required bool IsTagged { get; init; }

    public IBrush ColorBrush => new SolidColorBrush(Color.Parse(ColorHex));
}

/// <summary>One 亮点 card, derived from the period data only.</summary>
public sealed class LocalReportInsightViewModel
{
    public required string Title { get; init; }
    public required string Value { get; init; }
    public required string Note { get; init; }
}

/// <summary>One writing-heatmap cell; Level 0..4 by word volume.</summary>
public sealed class LocalReportHeatCellViewModel
{
    public required DateOnly Date { get; init; }
    public required long Words { get; init; }
    public required int Level { get; init; }
}

/// <summary>
/// P0 本地年报/月报 surface, shared by the mobile overlay and the
/// desktop main-window report page. Purely local: amounts come from
/// the accounting analytics kernel (integer minor units), diary
/// facts from the repository, the vault never participates. Locked
/// book = zero amounts and no diary facts at all (cleared, not
/// covered); the global 隐藏金额 switch masks every amount exactly
/// like accounting. Layout follows the approved 2026-12-24 mockup:
/// centred 920 column, summary cards, writing stats, category
/// donut, daily/monthly columns, mood dots, insights, year heatmap.
/// </summary>
public sealed partial class LocalReportViewModel : LocalizedViewModelBase
{
    // Mockup multi-colour palette (category donut / mood dots),
    // assigned by rank so the largest slice is always amber.
    internal static readonly string[] Palette =
    [
        "#F6A609", "#5B8DEF", "#45C483", "#B388FF",
        "#E56B9A", "#3FB8A6", "#F26D6D", "#8A94A6",
    ];

    // Mockup semantic colours: 餐饮琥珀 / 购物蓝 / 交通绿 / 居住紫 / 其他灰.
    private static readonly Dictionary<string, string> CategoryColors = new()
    {
        ["food"] = "#F6A609",
        ["shopping"] = "#5B8DEF",
        ["transport"] = "#45C483",
        ["housing"] = "#B388FF",
        ["entertainment"] = "#E56B9A",
        ["health"] = "#3FB8A6",
        ["education"] = "#9A7BFF",
        ["other_expense"] = "#8A94A6",
    };

    // Mockup mood colours （平静蓝 / 开心亮琥珀 / 疲惫灰 / 难过紫 / 焦虑红）.
    private static readonly Dictionary<string, string> MoodColors = new()
    {
        ["平静"] = "#5B8DEF",
        ["开心"] = "#FFB92E",
        ["疲惫"] = "#8A94A6",
        ["难过"] = "#7C6BD9",
        ["焦虑"] = "#E06C5B",
        ["兴奋"] = "#E56B9A",
    };

    internal static string MoodColor(string mood, int rank) =>
        MoodColors.GetValueOrDefault(mood, Palette[(rank + 2) % Palette.Length]);

    private readonly Func<DateOnly> _today;
    private readonly IDiaryRepository _diaryRepository;
    private readonly AccountingService _accounting;
    private readonly ILocalReportService _reports;
    private IReadOnlyList<DiaryEntry> _entries = [];
    private AccountingSnapshot? _snapshot;
    private bool _suppressRebuild;

    public LocalReportViewModel(
        IDiaryRepository diaryRepository,
        AccountingService accounting,
        IFuXLocalizer? localizer = null,
        ILocalReportService? reports = null,
        IAccountingAnalyticsService? analytics = null,
        Func<DateOnly>? todayProvider = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository
            ?? throw new ArgumentNullException(nameof(diaryRepository));
        _accounting = accounting ?? throw new ArgumentNullException(nameof(accounting));
        _reports = reports ?? new LocalReportService(analytics);
        // Injectable so the year range/default prove they roll
        // over (2027 appears and becomes default) instead of
        // being pinned to the year this was written.
        _today = todayProvider
            ?? (() => DateOnly.FromDateTime(DateTime.Now));
        var today = _today();
        _year = today.Year;
        _month = today.Month;
    }

    public event EventHandler? CloseRequested;

    /// <summary>A 大事记 row was tapped; the shell opens that entry.</summary>
    public event EventHandler<Guid>? EntryOpenRequested;

    [ObservableProperty]
    private LocalReportKind _kind = LocalReportKind.Year;

    [ObservableProperty]
    private int _year;

    [ObservableProperty]
    private int _month;

    [ObservableProperty]
    private bool _isLocked = true;

    [ObservableProperty]
    private bool _hideAmounts;

    [ObservableProperty]
    private string _incomeText = string.Empty;

    [ObservableProperty]
    private string _expenseText = string.Empty;

    [ObservableProperty]
    private string _netText = string.Empty;

    [ObservableProperty]
    private string _diarySummaryText = string.Empty;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private string _donutCenterText = string.Empty;

    [ObservableProperty]
    private string _donutCenterSubText = string.Empty;

    [ObservableProperty]
    private string _writingSubtitleText = string.Empty;

    [ObservableProperty]
    private string _moodSummaryText = string.Empty;

    [ObservableProperty]
    private string _trendNoteText = string.Empty;

    [ObservableProperty]
    private string _heatmapSubtitleText = string.Empty;

    [ObservableProperty]
    private string _legendIncomeText = string.Empty;

    public ObservableCollection<int> Years { get; } = [];
    public ObservableCollection<int> Months { get; } = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    /// <summary>Month report: 总收入 / 总支出 / 结余 three cards.</summary>
    public ObservableCollection<LocalReportStatViewModel> MoneyStats { get; } = [];

    /// <summary>Month report: 篇数 / 字数 / 活跃天 / 日均字数 four cells.</summary>
    public ObservableCollection<LocalReportStatViewModel> WritingStats { get; } = [];

    /// <summary>Year report: six annual number cards.</summary>
    public ObservableCollection<LocalReportStatViewModel> YearStats { get; } = [];

    /// <summary>Category donut segments + legend rows (rank order).</summary>
    public ObservableCollection<AccountingBarViewModel> CategoryBars { get; } = [];

    /// <summary>Daily (month) or monthly (year) column points.</summary>
    public ObservableCollection<LocalReportPointViewModel> Points { get; } = [];

    public ObservableCollection<LocalReportMoodItemViewModel> MoodItems { get; } = [];
    public ObservableCollection<LocalReportMoodDotViewModel> MoodDots { get; } = [];
    public ObservableCollection<LocalReportInsightViewModel> Insights { get; } = [];
    public ObservableCollection<LocalReportHeatCellViewModel> HeatCells { get; } = [];
    public ObservableCollection<LocalReportHighlightGroupViewModel> HighlightGroups { get; } = [];

    public bool IsYear => Kind == LocalReportKind.Year;
    public bool IsMonth => Kind == LocalReportKind.Month;
    public bool HasCategories => CategoryBars.Count > 0;
    public bool HasMoods => MoodItems.Count > 0;
    public bool HasMoodDots => MoodDots.Count > 0;
    public bool HasHighlights => HighlightGroups.Count > 0;
    public bool HasHeatmap => IsYear && HeatCells.Any(cell => cell.Words > 0);
    public bool ShowContent => !IsLocked && !IsEmpty;

    /// <summary>Monday-first weekday offset of Jan 1 (heatmap grid).</summary>
    public int HeatmapOffset => ((int)new DateOnly(Year, 1, 1).DayOfWeek + 6) % 7;

    public string PeriodText => IsYear
        ? Localizer.GetFormatString("Report.YearTitle", Year)
        : Localizer.GetFormatString("Report.MonthTitle", Year, Month);

    public string CategoryTitle => Localizer.GetString(
        IsYear ? "Report.YearCategoryTitle" : "Report.SpendWhere");

    public string CategorySubtitle => Localizer.GetString(
        IsYear ? "Report.CategorySubtitleYear" : "Report.CategorySubtitleMonth");

    public string TrendTitle => Localizer.GetString(
        IsYear ? "Report.YearTrend" : "Report.DailyTrend");

    public string HeatTooltipFormat => Localizer.GetString("Report.HeatTooltip");
    public string HeatTooltipNoneFormat => Localizer.GetString("Report.HeatTooltipNone");
    public string HeatWeekdays => Localizer.GetString("Report.HeatWeekdays");
    public string HeatMonthLabelFormat => Localizer.GetString("Report.HeatMonthLabel");

    public string InsightsTitle => Localizer.GetString(
        IsYear ? "Report.YearInsights" : "Report.MonthInsights");

    public string GoCurrentText
    {
        get
        {
            var today = _today();
            return IsYear
                ? Localizer.GetFormatString("Report.ViewYearReport", today.Year)
                : Localizer.GetFormatString(
                    "Report.ViewMonthReport", today.Year, today.Month);
        }
    }

    public string EmptyTitleText => IsYear
        ? Localizer.GetFormatString("Report.EmptyYearTitle", Year)
        : Localizer.GetFormatString("Report.EmptyMonthTitle", Year, Month);

    /// <summary>Arrows stop at the picker range / current period
    /// (mockup boundary-disabled arrows, opacity .32).</summary>
    public bool CanPrevious => Years.Count == 0 || Year > Years.Min()
        || (IsMonth && (Year > Years.Min() || Month > 1));

    public bool CanNext
    {
        get
        {
            var today = _today();
            return IsYear
                ? Year < today.Year
                : Year < today.Year || (Year == today.Year && Month < today.Month);
        }
    }

    partial void OnKindChanged(LocalReportKind value)
    {
        OnPropertyChanged(nameof(IsYear));
        OnPropertyChanged(nameof(IsMonth));
        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(TrendTitle));
        OnPropertyChanged(nameof(CategoryTitle));
        OnPropertyChanged(nameof(CategorySubtitle));
        OnPropertyChanged(nameof(InsightsTitle));
        OnPropertyChanged(nameof(GoCurrentText));
        OnPropertyChanged(nameof(EmptyTitleText));
        OnPropertyChanged(nameof(CanPrevious));
        OnPropertyChanged(nameof(CanNext));
        OnPropertyChanged(nameof(HasHeatmap));
        if (!_suppressRebuild)
        {
            Rebuild();
        }
    }

    partial void OnYearChanged(int value)
    {
        // Stepping past the picker range (arrows) must not leave the
        // ComboBox showing an empty selection — the old 空下拉框 bug.
        if (!Years.Contains(value))
        {
            SyncYears(Years.Append(value)
                .OrderByDescending(y => y).ToList());
        }

        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(EmptyTitleText));
        OnPropertyChanged(nameof(CanPrevious));
        OnPropertyChanged(nameof(CanNext));
        OnPropertyChanged(nameof(HeatmapOffset));
        if (!_suppressRebuild)
        {
            Rebuild();
        }
    }

    partial void OnMonthChanged(int value)
    {
        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(EmptyTitleText));
        OnPropertyChanged(nameof(CanPrevious));
        OnPropertyChanged(nameof(CanNext));
        if (!_suppressRebuild)
        {
            Rebuild();
        }
    }

    partial void OnHideAmountsChanged(bool value)
    {
        _ = _accounting.Store.SetKvAsync(
            AccountingKvKeys.HideAmounts, value ? "1" : "0");
        Rebuild();
    }

    partial void OnIsEmptyChanged(bool value) =>
        OnPropertyChanged(nameof(ShowContent));

    partial void OnIsLockedChanged(bool value) =>
        OnPropertyChanged(nameof(ShowContent));

    /// <summary>
    /// Loads (or, while locked, clears) the report. <paramref name="presetMonth"/>
    /// is the accounting surface's yyyy-MM when opened from its
    /// statistics button: the report opens as that month's 月报.
    /// </summary>
    public async Task PrepareAsync(string? presetMonth = null)
    {
        if (!_accounting.IsUnlocked)
        {
            ClearForLock();
            return;
        }

        IsLocked = false;
        HideAmounts = await _accounting.Store.GetKvAsync(
            AccountingKvKeys.HideAmounts) == "1";
        _entries = await _diaryRepository.ListDiaryEntriesAsync();
        _snapshot = await _accounting.LoadAsync();

        var today = _today();
        // Data years plus a few empty years either side, so the
        // picker can land on a no-data period (mockup empty state)
        // instead of only ever offering years that have content.
        // last is at least today.Year, so next year rolls into
        // the picker (and becomes the default) on its own.
        var dataYears = LocalReportService.AvailableYears(
            _entries, _snapshot, today.Year);
        var first = Math.Min(dataYears.Min(), today.Year - 4);
        var last = Math.Max(dataYears.Max(), today.Year);
        SyncYears(Enumerable.Range(first, last - first + 1)
            .OrderByDescending(y => y).ToList());

        if (!string.IsNullOrWhiteSpace(presetMonth)
            && presetMonth.Length >= 7
            && int.TryParse(presetMonth[..4], out var presetYear)
            && int.TryParse(presetMonth.AsSpan(5, 2), out var presetMonthNumber))
        {
            // Suppress per-property rebuilds so the three
            // changes rebuild once below.
            _suppressRebuild = true;
            Year = presetYear;
            Month = Math.Clamp(presetMonthNumber, 1, 12);
            Kind = LocalReportKind.Month;
            _suppressRebuild = false;
        }

        // Final sync also re-notifies Year: the view is usually
        // created (and the ComboBox bound, with Years still
        // empty, so its selection falls to null) before
        // PrepareAsync runs, and Year itself never changes
        // during load — without the re-notification the picker
        // stays blank even though Years now contains Year.
        SyncYears(Years.Append(Year).Distinct()
            .OrderByDescending(y => y).ToList(), forceNotify: true);

        OnPropertyChanged(nameof(PeriodText));
        Rebuild();
    }

    /// <summary>
    /// Replaces the picker years only when the set actually
    /// changes (Clear+refill drops the ComboBox selection),
    /// then re-notifies <see cref="Year"/> so a picker bound
    /// while the list was empty re-reads the selected year
    /// instead of showing blank.
    /// </summary>
    private void SyncYears(IReadOnlyList<int> desired, bool forceNotify = false)
    {
        if (!Years.SequenceEqual(desired))
        {
            Years.Clear();
            foreach (var year in desired)
            {
                Years.Add(year);
            }

            forceNotify = true;
        }

        if (forceNotify)
        {
            OnPropertyChanged(nameof(Year));
        }
    }

    /// <summary>
    /// Lock cleanup: every amount, title and count leaves memory,
    /// not just the screen (the accounting must-fix 5口径）.
    /// </summary>
    public void ClearForLock()
    {
        IsLocked = true;
        _entries = [];
        _snapshot = null;
        Years.Clear();
        MoneyStats.Clear();
        WritingStats.Clear();
        YearStats.Clear();
        CategoryBars.Clear();
        Points.Clear();
        MoodItems.Clear();
        MoodDots.Clear();
        Insights.Clear();
        HeatCells.Clear();
        HighlightGroups.Clear();
        IncomeText = ExpenseText = NetText = DiarySummaryText = string.Empty;
        DonutCenterText = DonutCenterSubText = WritingSubtitleText = string.Empty;
        MoodSummaryText = TrendNoteText = string.Empty;
        HeatmapSubtitleText = LegendIncomeText = string.Empty;
        IsEmpty = false;
        NotifyDerived();
    }

    private string Money(long minor) =>
        HideAmounts ? Localizer.GetString("Accounting.Hidden")
            : minor < 0
                ? "-¥" + AccountingAmount.Format(-minor)
                : "¥" + AccountingAmount.Format(minor);

    private string Count(long value) => value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);

    private void Rebuild()
    {
        if (IsLocked || _snapshot is null)
        {
            return;
        }

        var report = _reports.Build(Kind, Year, Month, _entries, _snapshot);
        IncomeText = Money(report.IncomeMinor);
        ExpenseText = Money(report.ExpenseMinor);
        NetText = Money(report.NetMinor);
        DiarySummaryText = Localizer.GetFormatString(
            "Report.DiarySummary",
            report.DiaryEntryCount,
            report.DiaryWordCount,
            report.DiaryActiveDays,
            report.TransactionCount);
        IsEmpty = report.IsEmpty;

        var daysInPeriod = IsYear
            ? (DateTime.IsLeapYear(Year) ? 366 : 365)
            : DateTime.DaysInMonth(Year, Month);
        var avgWords = daysInPeriod == 0
            ? 0
            : (long)Math.Round((double)report.DiaryWordCount / daysInPeriod);

        // Summary-card sub-copy + colouring per mockup: income
        // green when >0, net salmon when negative / green when
        // positive / plain at zero, subs name the笔数 or the gap.
        var netSub = report.NetMinor < 0
            ? Localizer.GetFormatString(
                IsYear ? "Report.NetNegativeYear" : "Report.NetNegativeMonth",
                Money(-report.NetMinor))
            : report.NetMinor > 0
                ? Localizer.GetFormatString(
                    IsYear ? "Report.NetPositiveYear" : "Report.NetPositiveMonth",
                    Money(report.NetMinor))
                : Localizer.GetString(
                    IsYear ? "Report.NetZeroYear" : "Report.NetZeroMonth");
        MoneyStats.Clear();
        MoneyStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.Income"),
            Value = IncomeText,
            IconGlyph = "\u2193",
            IconColorHex = "#45C483",
            IsGreen = report.IncomeMinor > 0,
            Sub = report.IncomeTransactionCount > 0
                ? Localizer.GetFormatString(
                    "Report.TxCount", report.IncomeTransactionCount)
                : Localizer.GetString(
                    IsYear ? "Report.NoIncomeYear" : "Report.NoIncomeMonth"),
        });
        MoneyStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.Expense"),
            Value = ExpenseText,
            IconGlyph = "\u2191",
            IconColorHex = "#F6A609",
            Sub = Localizer.GetFormatString(
                "Report.TxCount", report.ExpenseTransactionCount),
        });
        MoneyStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.Net"),
            Value = NetText,
            IconGlyph = "=",
            IconColorHex = "#9AA3B2",
            IsSalmon = report.NetMinor < 0,
            IsGreen = report.NetMinor > 0,
            Sub = netSub,
        });

        WritingSubtitleText = Localizer.GetFormatString(
            "Report.WritingSubtitle",
            report.DiaryEntryCount, report.TransactionCount);
        WritingStats.Clear();
        WritingStats.Add(new LocalReportStatViewModel
        {
            DividerThickness = new Thickness(0),
            Label = Localizer.GetString("Report.EntriesLabel"),
            Value = Count(report.DiaryEntryCount),
            Unit = Localizer.GetString("Report.EntriesUnit"),
            Sub = Localizer.GetString(
                IsYear ? "Report.EntriesNoteYear" : "Report.EntriesNoteMonth"),
        });
        WritingStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.Words"),
            Value = Count(report.DiaryWordCount),
            Unit = Localizer.GetString("Report.WordsUnit"),
            Sub = Localizer.GetString("Report.WordsNote"),
        });
        WritingStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.ActiveDaysLabel"),
            Value = Count(report.DiaryActiveDays),
            Unit = Localizer.GetString("Report.DaysUnit"),
            Sub = Localizer.GetString("Report.ActiveDaysNote"),
        });
        WritingStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.AvgWordsPerDayLabel"),
            Value = Count(avgWords),
            Unit = Localizer.GetString("Report.WordsPerDayUnit"),
            Sub = Localizer.GetFormatString(
                IsYear ? "Report.AvgNoteYear" : "Report.AvgNoteMonth",
                daysInPeriod),
        });

        YearStats.Clear();
        YearStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.YearEntries"),
            Value = Count(report.DiaryEntryCount),
            Unit = Localizer.GetString("Report.EntriesUnit"),
            IconGlyph = "\u25A4",
            IconColorHex = "#F6A609",
            Sub = Localizer.GetFormatString(
                "Report.YearEntriesSub",
                (long)Math.Round(report.DiaryEntryCount / 12.0)),
        });
        YearStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.Words"),
            Value = Count(report.DiaryWordCount),
            Unit = Localizer.GetString("Report.WordsUnit"),
            IconGlyph = "\u270E",
            IconColorHex = "#5B8DEF",
            IsAccent = true,
            Sub = report.DiaryActiveDays > 0
                ? Localizer.GetFormatString(
                    "Report.YearWordsSub",
                    Count((long)Math.Round(
                        (double)report.DiaryWordCount / report.DiaryActiveDays)))
                : Localizer.GetString("Report.InsightNoDiary"),
        });
        YearStats.Add(new LocalReportStatViewModel
        {
            Label = Localizer.GetString("Report.ActiveDaysLabel"),
            Value = Count(report.DiaryActiveDays),
            Unit = Localizer.GetString("Report.DaysUnit"),
            IconGlyph = "\u25A6",
            IconColorHex = "#45C483",
            Sub = Localizer.GetString("Report.YearActiveSub"),
        });
        YearStats.Add(MoneyStats[1]);
        YearStats.Add(MoneyStats[0]);
        YearStats.Add(MoneyStats[2]);

        // ---- category donut + legend ----
        CategoryBars.Clear();
        var categoryTotal = report.CategoryRanking.Sum(c => Math.Max(0, c.ExpenseMinor));
        var categoryShares = LargestRemainderPercents(
            report.CategoryRanking
                .Select(c => Math.Max(0, c.ExpenseMinor)).ToList());
        var maxCategory = report.CategoryRanking.Count == 0
            ? 1
            : Math.Max(1, report.CategoryRanking[0].ExpenseMinor);
        for (var i = 0; i < report.CategoryRanking.Count; i++)
        {
            var total = report.CategoryRanking[i];
            var category = _snapshot.Find(total.CategoryId);
            var share = categoryTotal <= 0
                ? 0
                : (double)Math.Max(0, total.ExpenseMinor) / categoryTotal * 100;
            var shareInt = categoryShares[i];
            CategoryBars.Add(new AccountingBarViewModel
            {
                Name = category is null
                    ? "?"
                    : AccountingViewModel.NameOfRecord(Localizer, category),
                SubText = Localizer.GetFormatString(
                    "Report.CategoryTxCount", total.TransactionCount),
                AmountText = Money(total.ExpenseMinor),
                Percent = Math.Clamp(
                    (double)total.ExpenseMinor / maxCategory * 100, 0, 100),
                SharePercent = share,
                ShareText = $"{shareInt}%",
                ColorHex = category is not null
                    && CategoryColors.TryGetValue(
                        category.Payload.SemanticCode, out var semantic)
                        ? semantic
                        : Palette[i % Palette.Length],
                ValueMinor = total.ExpenseMinor,
            });
        }

        DonutCenterText = ExpenseText;
        DonutCenterSubText = Localizer.GetFormatString(
            "Report.DonutCenterSub", report.ExpenseTransactionCount);

        // ---- column points ----
        Points.Clear();
        if (IsYear)
        {
            for (var m = 1; m <= 12; m++)
            {
                var summary = report.MonthlyTrend.FirstOrDefault(
                    point => point.Month.EndsWith($"-{m:00}", StringComparison.Ordinal));
                var writing = report.MonthlyWriting.FirstOrDefault(w => w.Month == m);
                Points.Add(new LocalReportPointViewModel
                {
                    Label = Localizer.GetFormatString("Report.MonthShort", m),
                    ExpenseMinor = summary?.ExpenseMinor ?? 0,
                    IncomeMinor = summary?.IncomeMinor ?? 0,
                    Words = writing?.WordCount ?? 0,
                    IsCurrent = Year == _today().Year && m == _today().Month,
                    TooltipText = Localizer.GetFormatString(
                        "Report.PointTooltipYear",
                        Localizer.GetFormatString("Report.MonthShort", m),
                        Money(summary?.ExpenseMinor ?? 0),
                        Money(summary?.IncomeMinor ?? 0),
                        Count(writing?.WordCount ?? 0)),
                });
            }
        }
        else
        {
            // Every day of the month is a column (mockup 31-day
            // chart); quiet days are simply empty columns.
            foreach (var day in report.DailyTrend)
            {
                var dayNumber = int.TryParse(day.Date.AsSpan(8, 2), out var parsed)
                    ? parsed
                    : 0;
                Points.Add(new LocalReportPointViewModel
                {
                    // Mockup axis: 1/5/10/15/20/25/月末.
                    Label = dayNumber == 1
                            || (dayNumber % 5 == 0
                                && dayNumber < report.DailyTrend.Count - 1)
                            || dayNumber == report.DailyTrend.Count
                        ? dayNumber.ToString()
                        : string.Empty,
                    ExpenseMinor = day.ExpenseMinor,
                    IncomeMinor = day.IncomeMinor,
                    TooltipText = Localizer.GetFormatString(
                        "Report.PointTooltipDay",
                        Localizer.GetFormatString(
                            "Report.MonthDayShort", Month, dayNumber),
                        Money(day.ExpenseMinor),
                        Money(day.IncomeMinor)),
                });
            }
        }

        // ---- mood: month dot-matrix / year bars ----
        MoodItems.Clear();
        MoodDots.Clear();
        var taggedCount = report.MoodDistribution.Sum(m => m.Count);
        var maxMood = report.MoodDistribution.Count == 0
            ? 1
            : report.MoodDistribution[0].Count;
        // Integer shares summing to 100 (largest remainder, mockup).
        var moodShares = LargestRemainderPercents(
            report.MoodDistribution.Select(m => (long)m.Count).ToList());
        for (var i = 0; i < report.MoodDistribution.Count; i++)
        {
            var mood = report.MoodDistribution[i];
            MoodItems.Add(new LocalReportMoodItemViewModel
            {
                Name = UiFormat.Mood(Localizer, mood.Mood),
                CountText = Localizer.GetFormatString(
                    "Report.MoodCountShare", mood.Count, moodShares[i]),
                ColorHex = MoodColor(mood.Mood, i),
                Percent = (double)mood.Count / maxMood * 100,
            });
        }

        foreach (var dot in report.MoodEntryDots)
        {
            MoodDots.Add(new LocalReportMoodDotViewModel
            {
                IsTagged = dot is not null,
                ColorHex = dot is null
                    ? "#171A1F"
                    : MoodColor(dot,
                        report.MoodDistribution
                            .Select((m, index) => (m, index))
                            .FirstOrDefault(item => item.m.Mood == dot).index),
            });
        }

        MoodSummaryText = IsYear
            ? Localizer.GetFormatString("Report.MoodYearSummary", taggedCount)
            : taggedCount == 0
                ? Localizer.GetFormatString(
                    "Report.MoodMonthNone", report.DiaryEntryCount)
                : Localizer.GetFormatString(
                    "Report.MoodMonthSummary",
                    taggedCount,
                    string.Join(Localizer.GetString("Report.ListSeparator"),
                        report.MoodDistribution.Select(m =>
                            UiFormat.Mood(Localizer, m.Mood)
                            + Localizer.GetFormatString(
                                "Report.MoodCount", m.Count))));

        // Trend note (mockup图注口径）.
        TrendNoteText = BuildTrendNote(report);
        HeatmapSubtitleText = Localizer.GetFormatString(
            "Report.HeatmapActiveSubtitle", report.DiaryActiveDays);
        LegendIncomeText = Localizer.GetString(
            report.IncomeMinor > 0
                ? "Report.LegendIncome"
                : "Report.LegendNoIncome");

        BuildInsights(report);
        BuildHeatmap(report);

        HighlightGroups.Clear();
        foreach (var group in report.Highlights)
        {
            HighlightGroups.Add(new LocalReportHighlightGroupViewModel
            {
                MonthText = group.Month,
                Items = group.Items.Select(item =>
                    new LocalReportHighlightItemViewModel
                    {
                        EntryId = item.EntryId,
                        DateText = item.Date.ToString("yyyy-MM-dd"),
                        Title = UiFormat.Title(Localizer, item.Title),
                        MoodText = string.IsNullOrWhiteSpace(item.Mood)
                            ? string.Empty
                            : UiFormat.Mood(Localizer, item.Mood),
                    }).ToList(),
            });
        }

        NotifyDerived();
    }

    private void BuildInsights(LocalReport report)
    {
        Insights.Clear();
        var perActiveDay = report.DiaryActiveDays > 0
            ? (long)Math.Round(
                (double)report.DiaryWordCount / report.DiaryActiveDays)
            : 0;
        if (IsMonth)
        {
            // 支出最高日： value names the day(s), note the amount.
            var activeDays = report.DailyTrend
                .Where(day => day.ExpenseMinor > 0)
                .ToList();
            if (activeDays.Count > 0)
            {
                var max = activeDays.Max(day => day.ExpenseMinor);
                var topDays = activeDays
                    .Where(day => day.ExpenseMinor == max)
                    .Select(day => Localizer.GetFormatString(
                        "Report.MonthDayShort",
                        Month, int.Parse(day.Date.AsSpan(8, 2))))
                    .ToList();
                Insights.Add(new LocalReportInsightViewModel
                {
                    Title = Localizer.GetString("Report.InsightTopSpendDay"),
                    Value = string.Join(
                        Localizer.GetString("Report.ListSeparator"),
                        topDays.Take(3)),
                    Note = topDays.Count == 1
                        ? Localizer.GetFormatString(
                            "Report.InsightTopSpendDayNoteOne", Money(max))
                        : Localizer.GetFormatString(
                            "Report.InsightTopSpendDayNoteMany",
                            topDays.Count, Money(max)),
                });
            }
            else
            {
                Insights.Add(EmptyInsight("Report.InsightTopSpendDay",
                    "Report.InsightNoExpense"));
            }

            Insights.Add(TopCategoryInsight(
                "Report.InsightTopCategoryMonth"));
            Insights.Add(new LocalReportInsightViewModel
            {
                Title = Localizer.GetString("Report.InsightActiveDays"),
                Value = Localizer.GetFormatString(
                    "Report.DaysValue", report.DiaryActiveDays),
                Note = Localizer.GetFormatString(
                    "Report.InsightActiveDaysNote",
                    DateTime.DaysInMonth(Year, Month),
                    report.DiaryActiveDays),
            });
            Insights.Add(report.DiaryActiveDays > 0
                ? new LocalReportInsightViewModel
                {
                    Title = Localizer.GetString(
                        "Report.InsightWordsPerActiveDay"),
                    Value = Localizer.GetFormatString(
                        "Report.AboutWordsValue", Count(perActiveDay)),
                    Note = Localizer.GetFormatString(
                        "Report.InsightWordsPerActiveDayNote",
                        Count(report.DiaryWordCount),
                        report.DiaryActiveDays),
                }
                : EmptyInsight("Report.InsightWordsPerActiveDay",
                    "Report.InsightNoDiary"));
        }
        else
        {
            var topWriting = report.MonthlyWriting
                .OrderByDescending(w => w.WordCount)
                .FirstOrDefault();
            Insights.Add(topWriting is { WordCount: > 0 }
                ? new LocalReportInsightViewModel
                {
                    Title = Localizer.GetString(
                        "Report.InsightTopWritingMonth"),
                    Value = Localizer.GetFormatString(
                        "Report.TopWritingMonthValue",
                        Localizer.GetFormatString(
                            "Report.MonthShort", topWriting.Month),
                        Count(topWriting.WordCount)),
                    Note = Localizer.GetFormatString(
                        "Report.InsightWritingMonthNote",
                        topWriting.EntryCount, topWriting.ActiveDays),
                }
                : EmptyInsight("Report.InsightTopWritingMonth",
                    "Report.InsightNoDiary"));

            var topSpend = Points
                .Select((point, index) => (point, Month: index + 1))
                .OrderByDescending(item => item.point.ExpenseMinor)
                .FirstOrDefault();
            Insights.Add(topSpend.point is { ExpenseMinor: > 0 }
                ? new LocalReportInsightViewModel
                {
                    Title = Localizer.GetString(
                        "Report.InsightTopSpendMonth"),
                    Value = Localizer.GetFormatString(
                        "Report.TopSpendMonthValue",
                        Localizer.GetFormatString(
                            "Report.MonthShort", topSpend.Month),
                        Money(topSpend.point.ExpenseMinor)),
                    Note = report.ExpenseMinor > 0
                        ? Localizer.GetFormatString(
                            "Report.InsightTopSpendMonthNote",
                            Math.Round((double)topSpend.point.ExpenseMinor
                                       / report.ExpenseMinor * 100))
                        : string.Empty,
                }
                : EmptyInsight("Report.InsightTopSpendMonth",
                    "Report.InsightNoExpense"));

            Insights.Add(TopCategoryInsight(
                "Report.InsightTopCategoryYear"));
            Insights.Add(report.DiaryActiveDays > 0
                ? new LocalReportInsightViewModel
                {
                    Title = Localizer.GetString(
                        "Report.InsightWordsPerActiveDay"),
                    Value = Localizer.GetFormatString(
                        "Report.AboutWordsValue", Count(perActiveDay)),
                    Note = Localizer.GetFormatString(
                        "Report.InsightWordsPerActiveDayNote",
                        Count(report.DiaryWordCount),
                        report.DiaryActiveDays),
                }
                : EmptyInsight("Report.InsightWordsPerActiveDay",
                    "Report.InsightNoDiary"));
        }
    }

    private LocalReportInsightViewModel TopCategoryInsight(string noteKey)
    {
        if (CategoryBars.Count == 0)
        {
            return EmptyInsight("Report.InsightTopCategory",
                "Report.InsightNoExpense");
        }

        var top = CategoryBars[0];
        return new LocalReportInsightViewModel
        {
            Title = Localizer.GetString("Report.InsightTopCategory"),
            Value = $"{top.Name} {top.AmountText}",
            Note = Localizer.GetFormatString(
                noteKey, top.ShareText, top.SubText),
        };
    }

    private LocalReportInsightViewModel EmptyInsight(string titleKey, string noteKey) =>
        new()
        {
            Title = Localizer.GetString(titleKey),
            Value = "—",
            Note = Localizer.GetString(noteKey),
        };

    private void BuildHeatmap(LocalReport report)
    {
        HeatCells.Clear();
        if (!IsYear)
        {
            return;
        }

        // Mockup absolute thresholds: 0 / <600 / <1100 / <1700 / >=1700字.
        foreach (var day in report.DailyWriting)
        {
            var level = day.WordCount switch
            {
                <= 0 => 0,
                < 600 => 1,
                < 1100 => 2,
                < 1700 => 3,
                _ => 4,
            };
            HeatCells.Add(new LocalReportHeatCellViewModel
            {
                Date = day.Date,
                Words = day.WordCount,
                Level = level,
            });
        }
    }

    /// <summary>Integer percents summing to exactly 100
    /// (largest-remainder, mockup占比口径）.</summary>
    public static IReadOnlyList<int> LargestRemainderPercents(
        IReadOnlyList<long> values)
    {
        var total = values.Sum();
        if (total <= 0)
        {
            return values.Select(_ => 0).ToList();
        }

        var exact = values.Select(v => (double)v / total * 100).ToList();
        var result = exact.Select(v => (int)Math.Floor(v)).ToList();
        var remainder = 100 - result.Sum();
        foreach (var index in exact
                     .Select((v, i) => (Fraction: v - Math.Floor(v), i))
                     .OrderByDescending(item => item.Fraction)
                     .Take(remainder)
                     .Select(item => item.i))
        {
            result[index]++;
        }

        return result;
    }

    private string BuildTrendNote(LocalReport report)
    {
        if (IsYear)
        {
            var today = _today();
            return Year == today.Year
                ? Localizer.GetFormatString(
                    "Report.YearTrendNoteCurrent",
                    Localizer.GetFormatString("Report.MonthShort", today.Month),
                    Money(Points.ElementAtOrDefault(today.Month - 1)?.ExpenseMinor ?? 0))
                : Localizer.GetString("Report.YearTrendNote");
        }

        var active = report.DailyTrend.Where(d => d.ExpenseMinor > 0).ToList();
        if (active.Count == 0)
        {
            return Localizer.GetString(
                report.IncomeMinor > 0
                    ? "Report.DailyNoteNoExpense"
                    : "Report.DailyNoteEmpty");
        }

        var max = active.Max(d => d.ExpenseMinor);
        var topDays = active.Where(d => d.ExpenseMinor == max)
            .Select(d => Localizer.GetFormatString(
                "Report.MonthDayShort", Month, int.Parse(d.Date.AsSpan(8, 2))))
            .ToList();
        var note = Localizer.GetFormatString(
            "Report.DailyNoteTop",
            string.Join(Localizer.GetString("Report.ListSeparator"), topDays),
            Money(max));
        note += report.IncomeMinor > 0
            ? Localizer.GetString("Report.DailyNoteHasIncome")
            : Localizer.GetString("Report.DailyNoteNoIncome");
        return note;
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(HasCategories));
        OnPropertyChanged(nameof(HasMoods));
        OnPropertyChanged(nameof(HasMoodDots));
        OnPropertyChanged(nameof(CanPrevious));
        OnPropertyChanged(nameof(CanNext));
        OnPropertyChanged(nameof(HasHighlights));
        OnPropertyChanged(nameof(HasHeatmap));
        OnPropertyChanged(nameof(ShowContent));
    }

    protected override void OnLanguageChanged()
    {
        Rebuild();
        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(TrendTitle));
        OnPropertyChanged(nameof(CategoryTitle));
        OnPropertyChanged(nameof(CategorySubtitle));
        OnPropertyChanged(nameof(InsightsTitle));
        OnPropertyChanged(nameof(GoCurrentText));
        base.OnLanguageChanged();
    }

    // ---- commands --------------------------------------------------

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void ShowYear() => Kind = LocalReportKind.Year;

    [RelayCommand]
    private void ShowMonth() => Kind = LocalReportKind.Month;

    [RelayCommand]
    private void PreviousPeriod()
    {
        if (IsYear)
        {
            Year--;
        }
        else if (Month == 1)
        {
            _suppressRebuild = true;
            Month = 12;
            _suppressRebuild = false;
            Year--;
        }
        else
        {
            Month--;
        }
    }

    [RelayCommand]
    private void NextPeriod()
    {
        if (IsYear)
        {
            Year++;
        }
        else if (Month == 12)
        {
            _suppressRebuild = true;
            Month = 1;
            _suppressRebuild = false;
            Year++;
        }
        else
        {
            Month++;
        }
    }

    /// <summary>Empty-state one-tap return to the current period.</summary>
    [RelayCommand]
    private void GoCurrent()
    {
        var today = _today();
        _suppressRebuild = true;
        Year = today.Year;
        Month = today.Month;
        _suppressRebuild = false;
        Rebuild();
    }

    [RelayCommand]
    private void ToggleHideAmounts() => HideAmounts = !HideAmounts;

    [RelayCommand]
    private void OpenEntry(LocalReportHighlightItemViewModel? item)
    {
        if (item is not null)
        {
            EntryOpenRequested?.Invoke(this, item.EntryId);
        }
    }
}
