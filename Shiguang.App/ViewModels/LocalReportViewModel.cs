using System.Collections.ObjectModel;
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

/// <summary>
/// P0 本地年报/月报 surface, shared by the mobile overlay （我页磁贴 /
/// 记账统计页按钮） and the desktop independent window （工具菜单 /
/// 记账统计页按钮）. Purely local: amounts come from the accounting
/// analytics kernel (integer minor units), diary facts from the
/// repository, the vault never participates. Locked book = zero
/// amounts and no diary facts at all (cleared, not covered); the
/// global 隐藏金额 switch masks every amount exactly like accounting.
/// </summary>
public sealed partial class LocalReportViewModel : LocalizedViewModelBase
{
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
        IAccountingAnalyticsService? analytics = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _diaryRepository = diaryRepository
            ?? throw new ArgumentNullException(nameof(diaryRepository));
        _accounting = accounting ?? throw new ArgumentNullException(nameof(accounting));
        _reports = reports ?? new LocalReportService(analytics);
        var today = DateOnly.FromDateTime(DateTime.Now);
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

    public ObservableCollection<int> Years { get; } = [];
    public ObservableCollection<int> Months { get; } = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
    public ObservableCollection<AccountingBarViewModel> CategoryBars { get; } = [];
    public ObservableCollection<AccountingBarViewModel> TrendBars { get; } = [];
    public ObservableCollection<AccountingBarViewModel> MoodBars { get; } = [];
    public ObservableCollection<LocalReportHighlightGroupViewModel> HighlightGroups { get; } = [];

    public bool IsYear => Kind == LocalReportKind.Year;
    public bool IsMonth => Kind == LocalReportKind.Month;
    public bool HasCategories => CategoryBars.Count > 0;
    public bool HasTrend => TrendBars.Count > 0;
    public bool HasMoods => MoodBars.Count > 0;
    public bool HasHighlights => HighlightGroups.Count > 0;

    public string PeriodText => IsYear
        ? Localizer.GetFormatString("Report.YearTitle", Year)
        : Localizer.GetFormatString("Report.MonthTitle", Year, Month);

    public string TrendTitle => Localizer.GetString(
        IsYear ? "Report.MonthlyTrend" : "Report.DailyTrend");

    partial void OnKindChanged(LocalReportKind value)
    {
        OnPropertyChanged(nameof(IsYear));
        OnPropertyChanged(nameof(IsMonth));
        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(TrendTitle));
        if (!_suppressRebuild)
        {
            Rebuild();
        }
    }

    partial void OnYearChanged(int value)
    {
        OnPropertyChanged(nameof(PeriodText));
        if (!_suppressRebuild)
        {
            Rebuild();
        }
    }

    partial void OnMonthChanged(int value)
    {
        OnPropertyChanged(nameof(PeriodText));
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
        _entries = await _diaryRepository.ListAsync();
        _snapshot = await _accounting.LoadAsync();

        var today = DateOnly.FromDateTime(DateTime.Now);
        Years.Clear();
        foreach (var year in LocalReportService.AvailableYears(
                     _entries, _snapshot, today.Year))
        {
            Years.Add(year);
        }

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

        if (!Years.Contains(Year))
        {
            Years.Add(Year);
        }

        OnPropertyChanged(nameof(PeriodText));
        Rebuild();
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
        CategoryBars.Clear();
        TrendBars.Clear();
        MoodBars.Clear();
        HighlightGroups.Clear();
        IncomeText = ExpenseText = NetText = DiarySummaryText = string.Empty;
        IsEmpty = false;
        NotifyDerived();
    }

    private string Money(long minor) =>
        HideAmounts ? Localizer.GetString("Accounting.Hidden")
            : "¥" + AccountingAmount.Format(minor);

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

        CategoryBars.Clear();
        var maxCategory = report.CategoryRanking.Count == 0
            ? 1
            : Math.Max(1, report.CategoryRanking[0].ExpenseMinor);
        foreach (var total in report.CategoryRanking)
        {
            var category = _snapshot.Find(total.CategoryId);
            CategoryBars.Add(new AccountingBarViewModel
            {
                Name = Localizer.GetFormatString(
                    "Report.CategoryCount",
                    category is null
                        ? "?"
                        : AccountingViewModel.NameOfRecord(Localizer, category),
                    total.TransactionCount),
                AmountText = Money(total.ExpenseMinor),
                Percent = Math.Clamp(
                    (double)total.ExpenseMinor / maxCategory * 100, 0, 100),
            });
        }

        TrendBars.Clear();
        if (IsYear)
        {
            var maxTrend = Math.Max(1, report.MonthlyTrend.Max(
                point => Math.Max(point.ExpenseMinor, point.IncomeMinor)));
            foreach (var point in report.MonthlyTrend)
            {
                TrendBars.Add(new AccountingBarViewModel
                {
                    Name = point.Month,
                    AmountText = $"{Money(point.ExpenseMinor)} / {Money(point.IncomeMinor)}",
                    Percent = Math.Clamp(
                        (double)point.ExpenseMinor / maxTrend * 100, 0, 100),
                });
            }
        }
        else
        {
            // Daily trend: only days that moved money, so a quiet
            // month does not render thirty empty bars.
            var active = report.DailyTrend
                .Where(day => day.TransactionCount > 0)
                .ToList();
            var maxTrend = active.Count == 0
                ? 1
                : Math.Max(1, active.Max(
                    day => Math.Max(day.ExpenseMinor, day.IncomeMinor)));
            foreach (var day in active)
            {
                TrendBars.Add(new AccountingBarViewModel
                {
                    Name = day.Date,
                    AmountText = $"{Money(day.ExpenseMinor)} / {Money(day.IncomeMinor)}",
                    Percent = Math.Clamp(
                        (double)day.ExpenseMinor / maxTrend * 100, 0, 100),
                });
            }
        }

        MoodBars.Clear();
        var maxMood = report.MoodDistribution.Count == 0
            ? 1
            : report.MoodDistribution[0].Count;
        foreach (var mood in report.MoodDistribution)
        {
            MoodBars.Add(new AccountingBarViewModel
            {
                Name = UiFormat.Mood(Localizer, mood.Mood),
                AmountText = Localizer.GetFormatString("Report.MoodCount", mood.Count),
                Percent = (double)mood.Count / maxMood * 100,
            });
        }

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

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(HasCategories));
        OnPropertyChanged(nameof(HasTrend));
        OnPropertyChanged(nameof(HasMoods));
        OnPropertyChanged(nameof(HasHighlights));
    }

    protected override void OnLanguageChanged()
    {
        Rebuild();
        OnPropertyChanged(nameof(PeriodText));
        OnPropertyChanged(nameof(TrendTitle));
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
