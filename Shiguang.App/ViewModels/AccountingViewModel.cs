using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Services;
using Shiguang.Core.Accounting;
using Shiguang.Core.Platform;

namespace Shiguang.App.ViewModels;

/// <summary>One流水 row. Amounts are tabular text, never red/green — amber is the only accent.</summary>
public sealed partial class AccountingTxItemViewModel : ViewModelBase
{
    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public required string Subtitle { get; init; }
    public required string AmountText { get; init; }
    public required string IconPath { get; init; }

    /// <summary>Positive expense that can take a refund (shows the refund entry).</summary>
    public bool CanRefund { get; init; }

    public bool IsRefund { get; init; }

    public bool IsIncome { get; init; }

    /// <summary>退款/删除默认隐藏：左滑/长按（手机）或悬停（桌面）露出，不常驻占行宽。</summary>
    [ObservableProperty]
    private bool _showActions;

    /// <summary>Row foreground X offset while swiping / actions revealed (0 or -128).</summary>
    [ObservableProperty]
    private double _swipeOffset;
}

/// <summary>日记阅读页「这一天」消费卡 data; null card = locked or no entries that day.</summary>
public sealed record AccountingDayCard(
    string TotalText,
    bool AmountsHidden,
    IReadOnlyList<AccountingTxItemViewModel> Items);

public sealed class AccountingDayGroupViewModel
{
    public required string DateText { get; init; }
    public required string TotalText { get; init; }
    public required IReadOnlyList<AccountingTxItemViewModel> Items { get; init; }
}

public sealed partial class AccountingChipViewModel : ViewModelBase
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string IconPath { get; init; }

    [ObservableProperty]
    private bool _isSelected;
}

public sealed class AccountingAccountItemViewModel
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string BalanceText { get; init; }
}

public sealed partial class AccountingBarViewModel : ObservableObject
{
    public required string Name { get; init; }

    [ObservableProperty]
    private string _amountText = string.Empty;

    /// <summary>0..100 relative to the largest bar.</summary>
    [ObservableProperty]
    private double _percent;

    /// <summary>Mockup category colour (donut segment / legend dot / thin bar).</summary>
    public string ColorHex { get; init; } = "#F6A91C";

    /// <summary>0..100 share of the whole (donut + legend percent).</summary>
    public double SharePercent { get; init; }

    public string ShareText { get; init; } = string.Empty;

    /// <summary>Secondary legend text (e.g. report category 笔数）.</summary>
    public string SubText { get; init; } = string.Empty;

    /// <summary>Raw minor units (trend line / column heights).</summary>
    [ObservableProperty]
    private long _valueMinor;

    public double ExpenseHeight { get; init; }
    public double IncomeHeight { get; init; }
    public string MonthLabel { get; init; } = string.Empty;
    public bool IsCurrent { get; init; }

    public IBrush ColorBrush => new SolidColorBrush(Color.Parse(ColorHex));
}

public sealed class AccountingConflictItemViewModel
{
    public required Guid Id { get; init; }

    /// <summary>Side-by-side summaries (must-fix 8): current winner vs inbox loser.</summary>
    public required string WinnerText { get; init; }
    public required string LoserText { get; init; }
    public string NoteText { get; init; } = string.Empty;
}

/// <summary>
/// 记账 surface view-model, shared by the mobile overlay (diary-page
/// expanding主按钮 + 我页磁贴） and the desktop independent window
/// （左月份账户 / 中流水 / 右统计）. Locked diary = zero amounts:
/// every collection and total is cleared, not merely covered.
/// </summary>
public sealed partial class AccountingViewModel : LocalizedViewModelBase
{
    private readonly AccountingService _service;
    private readonly IAccountingAnalyticsService _analytics;
    private readonly AccountingSyncCoordinator? _sync;
    private readonly UnifiedSyncCoordinator? _unifiedSync;
    private readonly IExportFileService? _export;
    private AccountingSnapshot? _snapshot;
    private Guid? _editingId;
    private Guid? _lastSavedId;
    private Guid? _refundOfId;
    private bool _largeConfirmed;

    public AccountingViewModel(
        AccountingService service,
        IFuXLocalizer? localizer = null,
        AccountingSyncCoordinator? sync = null,
        UnifiedSyncCoordinator? unifiedSync = null,
        IExportFileService? export = null,
        IAccountingAnalyticsService? analytics = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _sync = sync;
        _unifiedSync = unifiedSync;
        _export = export;
        _analytics = analytics ?? new AccountingAnalyticsService();
        var today = DateOnly.FromDateTime(DateTime.Now);
        _month = AccountingAnalyticsService.MonthOf(today);
        _quickDate = today.ToString("yyyy-MM-dd");
    }

    public event EventHandler? CloseRequested;

    /// <summary>Jump to the single sync center (settings page) — accounting has no switch of its own.</summary>
    public event EventHandler? SyncCenterRequested;

    /// <summary>Open the P0 local report （年报/月报） preset to this surface's month.</summary>
    public event EventHandler<string>? ReportRequested;

    [ObservableProperty]
    private string _month;

    [ObservableProperty]
    private bool _isLocked = true;

    [ObservableProperty]
    private bool _hideAmounts;

    [ObservableProperty]
    private bool _showStats;

    [ObservableProperty]
    private string _searchText = string.Empty;

    /// <summary>流水筛选胶囊：0 全部 / 1 支出 / 2 收入 (mockup filter).</summary>
    [ObservableProperty]
    private int _txFilter;

    public bool IsFilterAll => TxFilter == 0;
    public bool IsFilterExpense => TxFilter == 1;
    public bool IsFilterIncome => TxFilter == 2;

    partial void OnTxFilterChanged(int value)
    {
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterExpense));
        OnPropertyChanged(nameof(IsFilterIncome));
        Rebuild();
    }

    [RelayCommand]
    private void SetTxFilter(string? value)
    {
        if (int.TryParse(value, out var filter))
        {
            TxFilter = filter;
        }
    }

    [ObservableProperty]
    private string _monthTxCountText = string.Empty;

    [ObservableProperty]
    private string _dailyAverageText = string.Empty;

    [ObservableProperty]
    private string _largestText = string.Empty;

    [ObservableProperty]
    private string _activeDaysText = string.Empty;

    [ObservableProperty]
    private bool _isBudgetEditOpen;

    [RelayCommand]
    private void ToggleBudgetEdit() => IsBudgetEditOpen = !IsBudgetEditOpen;

    [ObservableProperty]
    private bool _isSearchOpen;

    [RelayCommand]
    private void ToggleSearch()
    {
        IsSearchOpen = !IsSearchOpen;
        if (!IsSearchOpen)
        {
            SearchText = string.Empty;
        }
    }

    [ObservableProperty]
    private string _monthExpenseText = string.Empty;

    [ObservableProperty]
    private string _monthIncomeText = string.Empty;

    [ObservableProperty]
    private string _monthNetText = string.Empty;

    [ObservableProperty]
    private string _budgetText = string.Empty;

    [ObservableProperty]
    private string _budgetHintText = string.Empty;

    [ObservableProperty]
    private double _budgetPercent;

    [ObservableProperty]
    private bool _hasBudget;

    [ObservableProperty]
    private string _budgetInput = string.Empty;

    [ObservableProperty]
    private string _toastText = string.Empty;

    [ObservableProperty]
    private bool _showUndo;

    [ObservableProperty]
    private string _syncStatusText = string.Empty;

    [ObservableProperty]
    private string _undecryptableText = string.Empty;

    [ObservableProperty]
    private bool _isSyncEnabled;

    [ObservableProperty]
    private string _newAccountName = string.Empty;

    [ObservableProperty]
    private string _newAccountInitial = string.Empty;

    [ObservableProperty]
    private string _newCategoryName = string.Empty;

    public ObservableCollection<AccountingDayGroupViewModel> Groups { get; } = [];
    public ObservableCollection<AccountingAccountItemViewModel> Accounts { get; } = [];
    public ObservableCollection<AccountingBarViewModel> CategoryBars { get; } = [];
    public ObservableCollection<AccountingBarViewModel> TrendBars { get; } = [];
    public ObservableCollection<AccountingBarViewModel> YearRows { get; } = [];
    public ObservableCollection<AccountingTxItemViewModel> Recycled { get; } = [];
    public ObservableCollection<AccountingConflictItemViewModel> Conflicts { get; } = [];
    public ObservableCollection<string> Months { get; } = [];

    public string MonthText =>
        Month.Length == 7
        && int.TryParse(Month.AsSpan(0, 4), out var year)
        && int.TryParse(Month.AsSpan(5, 2), out var month)
            ? Localizer.GetFormatString("Accounting.MonthTitle", year, month)
            : Month;
    public bool HasConflicts => Conflicts.Count > 0;
    public bool HasRecycled => Recycled.Count > 0;
    public bool IsEmptyMonth => Groups.Count == 0 && !IsLocked;

    // ---- quick entry sheet ---------------------------------------

    [ObservableProperty]
    private bool _isQuickOpen;

    /// <summary>0 expense / 1 income / 2 transfer.</summary>
    [ObservableProperty]
    private int _quickType;

    /// <summary>Refund mode: amount is entered positive, stored as a linked negative expense.</summary>
    [ObservableProperty]
    private bool _isRefundMode;

    [ObservableProperty]
    private string _amountExpression = string.Empty;

    [ObservableProperty]
    private string _quickNote = string.Empty;

    [ObservableProperty]
    private string _quickMerchant = string.Empty;

    [ObservableProperty]
    private string _quickDate;

    [ObservableProperty]
    private AccountingAccountItemViewModel? _quickAccount;

    [ObservableProperty]
    private AccountingAccountItemViewModel? _quickToAccount;

    public ObservableCollection<AccountingChipViewModel> QuickCategories { get; } = [];

    public bool IsQuickExpense => QuickType == 0;
    public bool IsQuickIncome => QuickType == 1;
    public bool IsQuickTransfer => QuickType == 2;

    public string AmountDisplay
    {
        get
        {
            var minor = AccountingAmount.EvaluateExpression(AmountExpression);
            return minor is null
                ? (AmountExpression.Length == 0 ? "0.00" : AmountExpression)
                : AccountingAmount.Format(minor.Value);
        }
    }

    partial void OnQuickTypeChanged(int value)
    {
        OnPropertyChanged(nameof(IsQuickExpense));
        OnPropertyChanged(nameof(IsQuickIncome));
        OnPropertyChanged(nameof(IsQuickTransfer));
        RebuildQuickCategories();
    }

    partial void OnAmountExpressionChanged(string value)
    {
        _largeConfirmed = false;
        OnPropertyChanged(nameof(AmountDisplay));
    }

    partial void OnMonthChanged(string value)
    {
        OnPropertyChanged(nameof(MonthText));
        Rebuild();
    }

    partial void OnSearchTextChanged(string value) => Rebuild();

    partial void OnHideAmountsChanged(bool value)
    {
        _ = _service.Store.SetKvAsync(AccountingKvKeys.HideAmounts, value ? "1" : "0");
        Rebuild();
    }

    // ---- lifecycle ------------------------------------------------

    /// <summary>The in-flight open-page auto-sync round, if any (test seam).</summary>
    public Task? PendingAutoSync { get; private set; }

    public async Task PrepareAsync(bool autoSync = true)
    {
        if (!_service.IsUnlocked)
        {
            ClearForLock();
            return;
        }

        IsLocked = false;
        HideAmounts = await _service.Store.GetKvAsync(AccountingKvKeys.HideAmounts) == "1";
        // No per-line switch state: the unified master switch
        // (plus its one-time disclosure) is the only gate. A
        // coordinator without a unified gate (standalone/test
        // wiring) is authorized by its presence.
        if (_unifiedSync is not null)
        {
            var unified = await _unifiedSync.RefreshAsync();
            IsSyncEnabled = _sync is not null
                && unified.IsLineAllowed(Shiguang.Core.Sync.SyncLine.Accounting);
            if (!unified.IsLineAllowed(Shiguang.Core.Sync.SyncLine.Accounting))
            {
                SyncStatusText = Localizer.GetString(
                    unified.MasterEnabled
                        ? "Accounting.SyncDisclosurePending"
                        : "Accounting.SyncMasterOff");
            }
        }
        else
        {
            IsSyncEnabled = _sync is not null;
        }

        if (IsSyncEnabled && SyncStatusText.Length == 0)
        {
            SyncStatusText = Localizer.GetString("Accounting.SyncOn");
        }

        await ReloadAsync();

        // Opening the accounting page runs one sync round when
        // enabled (should-fix), without blocking the page on the
        // network; the round reloads the surface when it lands.
        if (autoSync && _sync is not null && IsSyncEnabled)
        {
            PendingAutoSync = SyncNowCoreAsync();
        }
    }

    /// <summary>
    /// Lock cleanup: amounts are dropped, not covered. EVERY field
    /// that can carry an amount, a merchant/note, a search term or
    /// an account balance is zeroed (must-fix 5) — including the
    /// quick-entry sheet and the account combo selection, whose
    /// BalanceText would otherwise survive the lock.
    /// </summary>
    public void ClearForLock()
    {
        IsLocked = true;
        _snapshot = null;
        _editingId = null;
        _lastSavedId = null;
        _refundOfId = null;
        _largeConfirmed = false;
        Groups.Clear();
        Accounts.Clear();
        CategoryBars.Clear();
        TrendBars.Clear();
        YearRows.Clear();
        Recycled.Clear();
        Conflicts.Clear();
        QuickCategories.Clear();
        Months.Clear();
        MonthExpenseText = MonthIncomeText = MonthNetText = BudgetText = BudgetHintText = string.Empty;
        BudgetPercent = 0;
        HasBudget = false;
        BudgetInput = string.Empty;
        SearchText = string.Empty;
        AmountExpression = string.Empty;
        QuickNote = string.Empty;
        QuickMerchant = string.Empty;
        QuickDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        QuickType = 0;
        IsRefundMode = false;
        QuickAccount = null;
        QuickToAccount = null;
        NewAccountName = string.Empty;
        NewAccountInitial = string.Empty;
        NewCategoryName = string.Empty;
        SyncStatusText = string.Empty;
        UndecryptableText = string.Empty;
        ToastText = string.Empty;
        ShowUndo = false;
        ShowStats = false;
        IsQuickOpen = false;
        ClearWealthForLock();
        NotifyDerived();
        OnPropertyChanged(nameof(AmountDisplay));
    }

    private async Task ReloadAsync()
    {
        if (!_service.IsUnlocked)
        {
            ClearForLock();
            return;
        }

        _snapshot = await _service.LoadAsync();
        RebuildMonths();
        Rebuild();
        RebuildQuickCategories();
        if (QuickAccount is null && Accounts.Count > 0)
        {
            var lastId = await _service.GetLastAccountIdAsync();
            QuickAccount = Accounts.FirstOrDefault(a => a.Id == lastId)
                           ?? Accounts[0];
            QuickToAccount = Accounts.FirstOrDefault(a => a.Id != QuickAccount.Id)
                             ?? QuickAccount;
        }
    }

    private void RebuildMonths()
    {
        Months.Clear();
        var current = AccountingAnalyticsService.ParseMonth(
            AccountingAnalyticsService.MonthOf(DateOnly.FromDateTime(DateTime.Now)));
        for (var i = 0; i < 12; i++)
        {
            var m = current.AddMonths(-i);
            Months.Add(AccountingAnalyticsService.MonthKey(m.Year, m.Month));
        }
    }

    private string Money(long minor) =>
        HideAmounts ? Localizer.GetString("Accounting.Hidden")
            : minor < 0
                ? "-¥" + AccountingAmount.Format(-minor)
                : "¥" + AccountingAmount.Format(minor);

    /// <summary>Mockup big amounts drop a trailing .00 (¥86,420, not ¥86,420.00).</summary>
    private string MoneyTrim(long minor)
    {
        var text = Money(minor);
        return text.EndsWith(".00", StringComparison.Ordinal) ? text[..^3] : text;
    }

    public string NameOf(AccountingRecord record) => NameOfRecord(Localizer, record);

    /// <summary>Shared with the local report so category names never drift.</summary>
    public static string NameOfRecord(IFuXLocalizer Localizer, AccountingRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Payload.Name))
        {
            return record.Payload.Name;
        }

        var code = record.Payload.SemanticCode;
        // Full literal keys (localization coverage scan) for the
        // seeded semantic codes; renamed rows carry their own name.
        return (record.Kind, code) switch
        {
            (AccountingRecordKind.Category, "food") => Localizer.GetString("Accounting.Category.Food"),
            (AccountingRecordKind.Category, "transport") => Localizer.GetString("Accounting.Category.Transport"),
            (AccountingRecordKind.Category, "shopping") => Localizer.GetString("Accounting.Category.Shopping"),
            (AccountingRecordKind.Category, "housing") => Localizer.GetString("Accounting.Category.Housing"),
            (AccountingRecordKind.Category, "entertainment") => Localizer.GetString("Accounting.Category.Entertainment"),
            (AccountingRecordKind.Category, "health") => Localizer.GetString("Accounting.Category.Health"),
            (AccountingRecordKind.Category, "education") => Localizer.GetString("Accounting.Category.Education"),
            (AccountingRecordKind.Category, "other_expense") => Localizer.GetString("Accounting.Category.OtherExpense"),
            (AccountingRecordKind.Category, "salary") => Localizer.GetString("Accounting.Category.Salary"),
            (AccountingRecordKind.Category, "bonus") => Localizer.GetString("Accounting.Category.Bonus"),
            (AccountingRecordKind.Category, "investment") => Localizer.GetString("Accounting.Category.Investment"),
            (AccountingRecordKind.Category, "other_income") => Localizer.GetString("Accounting.Category.OtherIncome"),
            (AccountingRecordKind.Account, "cash") => Localizer.GetString("Accounting.Account.Cash"),
            (AccountingRecordKind.AssetCategory, "asset_cash") => Localizer.GetString("Accounting.Asset.Cash"),
            (AccountingRecordKind.AssetCategory, "asset_bank") => Localizer.GetString("Accounting.Asset.Bank"),
            (AccountingRecordKind.AssetCategory, "asset_fund") => Localizer.GetString("Accounting.Asset.Fund"),
            (AccountingRecordKind.AssetCategory, "asset_stock") => Localizer.GetString("Accounting.Asset.Stock"),
            (AccountingRecordKind.AssetCategory, "asset_other") => Localizer.GetString("Accounting.Asset.Other"),
            (AccountingRecordKind.Ledger, _) => Localizer.GetString("Accounting.Ledger.Default"),
            _ => code,
        };
    }

    private void Rebuild()
    {
        if (_snapshot is null)
        {
            return;
        }

        var snapshot = _snapshot;
        UndecryptableText = snapshot.UndecryptableCount > 0
            ? Localizer.GetFormatString(
                "Accounting.Undecryptable", snapshot.UndecryptableCount)
            : string.Empty;
        var summary = _analytics.MonthSummary(snapshot, Month);
        MonthExpenseText = Money(summary.ExpenseMinor);
        MonthIncomeText = Money(summary.IncomeMinor);
        MonthNetText = Money(summary.NetMinor);

        // 本月小结卡 + 概览卡头「共 N 笔」 (mockup summary card).
        var monthTxs = snapshot.Transactions
            .Where(t => t.Payload.OccurredOn.StartsWith(Month, StringComparison.Ordinal))
            .ToList();
        MonthTxCountText = Localizer.GetFormatString(
            "Accounting.MonthTxCount", monthTxs.Count);
        var monthDate = AccountingAnalyticsService.ParseMonth(Month);
        var daysInMonth = DateTime.DaysInMonth(monthDate.Year, monthDate.Month);
        DailyAverageText = Money(summary.ExpenseMinor / Math.Max(1, daysInMonth));
        var largest = monthTxs
            .Where(t => t.Payload.TxType == AccountingTxType.Expense && t.Payload.AmountMinor > 0)
            .OrderByDescending(t => t.Payload.AmountMinor)
            .FirstOrDefault();
        LargestText = largest is null ? Money(0) : Money(largest.Payload.AmountMinor);
        ActiveDaysText = Localizer.GetFormatString(
            "Accounting.Summary.ActiveDaysValue",
            monthTxs.Select(t => t.Payload.OccurredOn).Distinct().Count());

        var budget = _analytics.BudgetProgress(snapshot, Month);
        HasBudget = budget is not null;
        if (budget is not null)
        {
            BudgetPercent = Math.Min(100, budget.Fraction * 100);
            // Mockup budget row is one short line; the forecast
            // hint lives on the statistics budget card instead.
            BudgetText = budget.IsOver
                ? Localizer.GetFormatString(
                    "Accounting.BudgetOver", Money(-budget.RemainingMinor))
                : Localizer.GetFormatString(
                    "Accounting.BudgetRemaining", MoneyTrim(budget.RemainingMinor));
            BudgetHintText = string.Empty;
            var today = DateOnly.FromDateTime(DateTime.Now);
            if (AccountingAnalyticsService.MonthOf(today) == Month && today.Day > 1)
            {
                var projected = summary.ExpenseMinor * DateTime.DaysInMonth(today.Year, today.Month)
                                / today.Day;
                BudgetHintText = Localizer.GetFormatString(
                    "Accounting.BudgetHint", Money(projected));
            }
        }
        else
        {
            BudgetPercent = 0;
            BudgetHintText = string.Empty;
            BudgetText = Localizer.GetString("Accounting.BudgetNone");
        }

        // 流水： month view, or cross-month when searching.
        var searching = !string.IsNullOrWhiteSpace(SearchText);
        var txs = searching
            ? AccountingService.Search(snapshot, SearchText, NameOf)
            : snapshot.Transactions
                .Where(t => t.Payload.OccurredOn.StartsWith(Month, StringComparison.Ordinal))
                .ToList();
        if (TxFilter == 1)
        {
            txs = txs.Where(t => t.Payload.TxType == AccountingTxType.Expense).ToList();
        }
        else if (TxFilter == 2)
        {
            txs = txs.Where(t => t.Payload.TxType == AccountingTxType.Income).ToList();
        }
        Groups.Clear();
        foreach (var day in txs
                     .GroupBy(t => t.Payload.OccurredOn)
                     .OrderByDescending(g => g.Key))
        {
            // Day total = net of the shown rows (income day reads
            // +12,000.00, not -0.00; refunds net back in).
            var dayNet = day.Sum(t => t.Payload.TxType switch
            {
                AccountingTxType.Income => t.Payload.AmountMinor,
                AccountingTxType.Expense => -t.Payload.AmountMinor,
                _ => 0L,
            });
            Groups.Add(new AccountingDayGroupViewModel
            {
                DateText = DateOnly.TryParseExact(
                        day.Key, "yyyy-MM-dd", out var dayDate)
                    ? Localizer.GetFormatString(
                        "Accounting.DayTitle", dayDate.Month, dayDate.Day,
                        "日一二三四五六"[(int)dayDate.DayOfWeek].ToString())
                    : day.Key,
                TotalText = HideAmounts
                    ? Localizer.GetString("Accounting.Hidden")
                    : dayNet >= 0
                        ? $"+{AccountingAmount.Format(dayNet)}"
                        : $"-{AccountingAmount.Format(-dayNet)}",
                Items = day
                    .OrderByDescending(t => t.Envelope.LogicalClock)
                    .Select(t => ToItem(snapshot, t))
                    .ToList(),
            });
        }

        var quickAccountId = QuickAccount?.Id;
        var quickToAccountId = QuickToAccount?.Id;
        Accounts.Clear();
        var balances = _analytics.AccountBalances(snapshot);
        foreach (var account in snapshot.Accounts)
        {
            Accounts.Add(new AccountingAccountItemViewModel
            {
                Id = account.Id,
                Name = NameOf(account),
                BalanceText = Money(balances.GetValueOrDefault(account.Id)),
            });
        }

        // Rebind selections to the fresh rows so no stale
        // BalanceText survives a reload (or a lock cycle).
        QuickAccount = Accounts.FirstOrDefault(a => a.Id == quickAccountId);
        QuickToAccount = Accounts.FirstOrDefault(a => a.Id == quickToAccountId);

        CategoryBars.Clear();
        var ranking = _analytics.CategoryRanking(snapshot, Month);
        var maxCategory = ranking.Count == 0 ? 1 : Math.Max(1, ranking[0].ExpenseMinor);
        var totalExpense = Math.Max(1, ranking.Sum(r => r.ExpenseMinor));
        for (var i = 0; i < ranking.Count; i++)
        {
            var total = ranking[i];
            var category = snapshot.Find(total.CategoryId);
            var share = (double)total.ExpenseMinor / totalExpense * 100;
            CategoryBars.Add(new AccountingBarViewModel
            {
                Name = category is null ? "?" : NameOf(category),
                AmountText = MoneyTrim(total.ExpenseMinor),
                Percent = (double)total.ExpenseMinor / maxCategory * 100,
                ColorHex = CategoryColorFor(category?.Payload.SemanticCode, i),
                SharePercent = share,
                ShareText = $"{share:0}%",
                ValueMinor = total.ExpenseMinor,
            });
        }

        TrendBars.Clear();
        var trend = _analytics.Trend(snapshot, Month, 6);
        var maxTrend = Math.Max(1, trend.Max(t => t.ExpenseMinor));
        for (var trendIndex = 0; trendIndex < trend.Count; trendIndex++)
        {
            var point = trend[trendIndex];
            TrendBars.Add(new AccountingBarViewModel
            {
                Name = point.Month,
                AmountText = $"{Money(point.ExpenseMinor)} / {Money(point.IncomeMinor)}",
                Percent = (double)point.ExpenseMinor / maxTrend * 100,
                ValueMinor = point.ExpenseMinor,
                ExpenseHeight = Math.Max(3, (double)point.ExpenseMinor / maxTrend * 96),
                IncomeHeight = Math.Max(3, (double)point.IncomeMinor / maxTrend * 96),
                MonthLabel = MonthLabelOf(point.Month),
                IsCurrent = trendIndex == trend.Count - 1,
            });
        }

        YearRows.Clear();
        var year = AccountingAnalyticsService.ParseMonth(Month).Year;
        var yearRows = _analytics.Year(snapshot, year);
        var maxYear = Math.Max(1, yearRows.Max(t => t.ExpenseMinor));
        foreach (var point in yearRows)
        {
            YearRows.Add(new AccountingBarViewModel
            {
                Name = point.Month,
                AmountText = Money(point.ExpenseMinor),
                Percent = (double)point.ExpenseMinor / maxYear * 100,
                ValueMinor = point.ExpenseMinor,
                MonthLabel = MonthLabelOf(point.Month),
            });
        }

        Recycled.Clear();
        foreach (var tx in snapshot.RecycledTransactions)
        {
            Recycled.Add(ToItem(snapshot, tx));
        }

        Conflicts.Clear();
        foreach (var conflict in snapshot.UnresolvedConflicts)
        {
            Conflicts.Add(ToConflictItem(snapshot, conflict));
        }

        RebuildWealth(snapshot);
        NotifyDerived();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(HasConflicts));
        OnPropertyChanged(nameof(HasRecycled));
        OnPropertyChanged(nameof(IsEmptyMonth));
    }

    private AccountingTxItemViewModel ToItem(AccountingSnapshot snapshot, AccountingRecord tx)
    {
        var payload = tx.Payload;
        var category = snapshot.Find(payload.CategoryId);
        var account = snapshot.Find(payload.AccountId);
        var toAccount = payload.ToAccountId is { } toId ? snapshot.Find(toId) : null;
        var title = payload.TxType == AccountingTxType.Transfer
            ? Localizer.GetString("Accounting.Transfer")
            : !string.IsNullOrWhiteSpace(payload.Merchant)
                ? payload.Merchant
                : category is null ? "?" : NameOf(category);
        var subtitleParts = new List<string>();
        if (category is not null && payload.TxType != AccountingTxType.Transfer)
        {
            subtitleParts.Add(NameOf(category));
        }

        if (account is not null)
        {
            subtitleParts.Add(toAccount is null
                ? NameOf(account)
                : $"{NameOf(account)} → {NameOf(toAccount)}");
        }

        if (!string.IsNullOrWhiteSpace(payload.Note))
        {
            subtitleParts.Add(payload.Note);
        }

        // Signed display: expense -x, refund (negative expense)
        // +x — never "--5.00" (must-fix 7). Format() already
        // carries the sign of a negative amount, so prefix only
        // for the positive-expense / positive-income cases.
        var amount = HideAmounts
            ? Localizer.GetString("Accounting.Hidden")
            : payload.TxType switch
            {
                AccountingTxType.Expense when payload.AmountMinor < 0 =>
                    "+" + AccountingAmount.Format(-payload.AmountMinor),
                AccountingTxType.Expense =>
                    "-" + AccountingAmount.Format(payload.AmountMinor),
                AccountingTxType.Income =>
                    "+" + AccountingAmount.Format(payload.AmountMinor),
                _ => AccountingAmount.Format(payload.AmountMinor),
            };
        return new AccountingTxItemViewModel
        {
            Id = tx.Id,
            Title = title,
            Subtitle = string.Join(" · ", subtitleParts),
            AmountText = amount,
            IconPath = IconFor(category?.Payload.SemanticCode),
            CanRefund = payload.TxType == AccountingTxType.Expense
                        && payload.AmountMinor > 0
                        && payload.RecycledAt is null,
            IsRefund = payload.RefundOfId is not null,
            IsIncome = payload.TxType == AccountingTxType.Income
                       || (payload.TxType == AccountingTxType.Expense && payload.AmountMinor < 0),
        };
    }

    private AccountingConflictItemViewModel ToConflictItem(
        AccountingSnapshot snapshot, AccountingRecord conflict)
    {
        var winner = snapshot.Records.FirstOrDefault(
            r => r.Id == conflict.Payload.ConflictEntryId);
        var loser = conflict.Payload.ConflictLoser;
        AccountingRecord? loserRecord = null;
        if (loser is not null && !loser.Deleted
            && _service.TryDecrypt(loser, out var decrypted))
        {
            loserRecord = decrypted;
        }

        return new AccountingConflictItemViewModel
        {
            Id = conflict.Id,
            WinnerText = winner is null
                ? Localizer.GetString("Accounting.ConflictDeleted")
                : RecordSummary(snapshot, winner),
            LoserText = loser is null || loser.Deleted
                ? Localizer.GetString("Accounting.ConflictDeleted")
                : loserRecord is null
                    ? Localizer.GetString("Accounting.Hidden")
                    : RecordSummary(snapshot, loserRecord),
            NoteText = conflict.Payload.ConflictDeleteVsEdit
                ? Localizer.GetString("Accounting.ConflictDeleteVsEdit")
                : string.Empty,
        };
    }

    private string RecordSummary(AccountingSnapshot snapshot, AccountingRecord record)
    {
        if (record.Envelope.Deleted)
        {
            return Localizer.GetString("Accounting.ConflictDeleted");
        }

        if (record.Kind != AccountingRecordKind.Transaction)
        {
            return NameOf(record);
        }

        var payload = record.Payload;
        var category = snapshot.Find(payload.CategoryId);
        var parts = new List<string>
        {
            payload.OccurredOn,
            Money(payload.AmountMinor),
        };
        if (category is not null)
        {
            parts.Add(NameOf(category));
        }

        if (!string.IsNullOrWhiteSpace(payload.Merchant))
        {
            parts.Add(payload.Merchant);
        }

        if (!string.IsNullOrWhiteSpace(payload.Note))
        {
            parts.Add(payload.Note);
        }

        return string.Join(" · ", parts);
    }

    private void RebuildQuickCategories()
    {
        if (_snapshot is null)
        {
            return;
        }

        var kind = QuickType == 1
            ? AccountingCategoryKind.Income
            : AccountingCategoryKind.Expense;
        var selectedId = QuickCategories.FirstOrDefault(c => c.IsSelected)?.Id;
        QuickCategories.Clear();
        foreach (var category in _snapshot.Categories.Where(c => c.Payload.CategoryKind == kind))
        {
            QuickCategories.Add(new AccountingChipViewModel
            {
                Id = category.Id,
                Name = NameOf(category),
                IconPath = IconFor(category.Payload.SemanticCode),
                IsSelected = category.Id == selectedId,
            });
        }

        if (QuickCategories.All(c => !c.IsSelected) && QuickCategories.Count > 0)
        {
            QuickCategories[0].IsSelected = true;
        }
    }

    /// <summary>Mockup category colours: 餐饮琥珀 / 购物蓝 / 交通绿 / 工资绿 / 其他紫, rest cycle.</summary>
    public static string CategoryColorFor(string? semanticCode, int index = 0) => semanticCode switch
    {
        "food" => "#F6A91C",
        "shopping" => "#5B8DEF",
        "transport" => "#58B08C",
        "salary" or "bonus" or "other_income" => "#58B08C",
        "housing" => "#E0655A",
        "entertainment" => "#9A7BFF",
        "health" => "#E0655A",
        "education" => "#5B8DEF",
        "investment" => "#FFC14D",
        "other_expense" => "#9A7BFF",
        _ => new[] { "#F6A91C", "#5B8DEF", "#58B08C", "#9A7BFF", "#E0655A" }[Math.Abs(index) % 5],
    };

    private string MonthLabelOf(string monthKey)
    {
        var parts = monthKey.Split('-');
        return parts.Length == 2 && int.TryParse(parts[1], out var m)
            ? Localizer.GetFormatString("Accounting.MonthLabel", m)
            : monthKey;
    }

    /// <summary>Thin-line category icons (24×24 stroke paths); selected chip turns amber.</summary>
    public static string IconFor(string? semanticCode) => semanticCode switch
    {
        "food" => "M6,3 L6,10 M3.5,3 L3.5,7 A2.5,2.5 0 0 0 8.5,7 L8.5,3 M6,10 L6,21 M17,3 C14.5,6 14.5,11 17,13 L17,21",
        "transport" => "M4,16 L5.5,8 A2,2 0 0 1 7.5,6.5 L16.5,6.5 A2,2 0 0 1 18.5,8 L20,16 M4,16 L20,16 M4,16 L4,19 M20,16 L20,19 M7.5,13.5 L7.6,13.5 M16.4,13.5 L16.5,13.5",
        "shopping" => "M5,8 L19,8 L18,20 L6,20 Z M9,8 A3,3 0 0 1 15,8",
        "housing" => "M4,11 L12,4 L20,11 M6,9.5 L6,20 L18,20 L18,9.5 M10,20 L10,14 L14,14 L14,20",
        "entertainment" => "M7,4.5 L19,12 L7,19.5 Z",
        "health" => "M12,20 C6,16 4,12.5 4,9 A4.5,4.5 0 0 1 12,6 A4.5,4.5 0 0 1 20,9 C20,12.5 18,16 12,20 Z",
        "education" => "M5,4 L19,4 L19,20 L5,20 Z M5,4 L5,20 M9,8 L15,8 M9,12 L15,12",
        "salary" => "M4,7 L20,7 L20,18 L4,18 Z M4,11 L20,11 M16.5,15 L16.6,15",
        "bonus" => "M5,11 L19,11 L19,20 L5,20 Z M12,11 L12,20 M12,11 C9,11 7.5,9.5 8,7.5 C8.5,5.8 11,6 12,11 C13,6 15.5,5.8 16,7.5 C16.5,9.5 15,11 12,11",
        "investment" => "M4,19 L9,12 L13,15 L20,6 M15,6 L20,6 L20,11",
        "cash" => "M3,7 L21,7 L21,17 L3,17 Z M12,10 A2.5,2.5 0 1 0 12,15 A2.5,2.5 0 1 0 12,10",
        _ => "M6,9.8 C7.2,9.8 8.2,10.8 8.2,12 C8.2,13.2 7.2,14.2 6,14.2 C4.8,14.2 3.8,13.2 3.8,12 C3.8,10.8 4.8,9.8 6,9.8 Z M12,9.8 C13.2,9.8 14.2,10.8 14.2,12 C14.2,13.2 13.2,14.2 12,14.2 C10.8,14.2 9.8,13.2 9.8,12 C9.8,10.8 10.8,9.8 12,9.8 Z M18,9.8 C19.2,9.8 20.2,10.8 20.2,12 C20.2,13.2 19.2,14.2 18,14.2 C16.8,14.2 15.8,13.2 15.8,12 C15.8,10.8 16.8,9.8 18,9.8 Z",
    };

    // ---- commands --------------------------------------------------

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void PreviousMonth() =>
        Month = AccountingAnalyticsService.MonthKey(
            AccountingAnalyticsService.ParseMonth(Month).AddMonths(-1).Year,
            AccountingAnalyticsService.ParseMonth(Month).AddMonths(-1).Month);

    [RelayCommand]
    private void NextMonth() =>
        Month = AccountingAnalyticsService.MonthKey(
            AccountingAnalyticsService.ParseMonth(Month).AddMonths(1).Year,
            AccountingAnalyticsService.ParseMonth(Month).AddMonths(1).Month);

    [RelayCommand]
    private void SelectMonth(string? month)
    {
        if (!string.IsNullOrWhiteSpace(month))
        {
            Month = month;
        }
    }

    [RelayCommand]
    private void ToggleStats()
    {
        ShowStats = !ShowStats;
        if (ShowStats)
        {
            ShowGoals = ShowAssets = ShowGoalDetail = ShowManage = false;
        }
    }

    [RelayCommand]
    private void OpenReport() => ReportRequested?.Invoke(this, Month);

    [RelayCommand]
    private void ToggleHideAmounts() => HideAmounts = !HideAmounts;

    [RelayCommand]
    public async Task OpenQuickAsync()
    {
        if (!_service.IsUnlocked)
        {
            ClearForLock();
            return;
        }

        _editingId = null;
        _refundOfId = null;
        IsRefundMode = false;
        QuickType = 0;
        AmountExpression = string.Empty;
        QuickNote = string.Empty;
        QuickMerchant = string.Empty;
        QuickDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        IsQuickOpen = true;
        await PrepareAsync(autoSync: false);
        var lastCategory = await _service.GetLastCategoryIdAsync();
        foreach (var chip in QuickCategories)
        {
            chip.IsSelected = chip.Id == lastCategory;
        }

        if (QuickCategories.All(c => !c.IsSelected) && QuickCategories.Count > 0)
        {
            QuickCategories[0].IsSelected = true;
        }
    }

    [RelayCommand]
    private void CloseQuick() => IsQuickOpen = false;

    [RelayCommand]
    private void SetQuickType(string? type)
    {
        if (int.TryParse(type, out var value))
        {
            QuickType = value;
        }
    }

    [RelayCommand]
    private void SelectCategory(AccountingChipViewModel? chip)
    {
        if (chip is null)
        {
            return;
        }

        foreach (var item in QuickCategories)
        {
            item.IsSelected = item.Id == chip.Id;
        }
    }

    /// <summary>Self-built amount keyboard: digits, dot, 00, +/-, backspace, clear.</summary>
    [RelayCommand]
    private void Keypad(string? key)
    {
        switch (key)
        {
            case "back":
                AmountExpression = AmountExpression.Length > 0
                    ? AmountExpression[..^1]
                    : string.Empty;
                break;
            case "clear":
                AmountExpression = string.Empty;
                break;
            case null:
                break;
            default:
                if (AmountExpression.Length + key.Length
                    <= AccountingAmount.MaxExpressionLength)
                {
                    AmountExpression += key;
                }

                break;
        }
    }

    [RelayCommand]
    private async Task SaveQuickAsync() => await SaveQuickCoreAsync(keepOpen: false);

    [RelayCommand]
    private async Task SaveQuickAndNewAsync() => await SaveQuickCoreAsync(keepOpen: true);

    private async Task SaveQuickCoreAsync(bool keepOpen)
    {
        if (_snapshot is null || QuickAccount is null)
        {
            return;
        }

        var minor = AccountingAmount.EvaluateExpression(AmountExpression);
        if (minor is null || minor.Value == 0)
        {
            return;
        }

        // Negative results are never saved directly: money back
        // goes through the refund entry linked to its original.
        if (minor.Value < 0)
        {
            ToastText = Localizer.GetString("Accounting.NegativeNotAllowed");
            ShowUndo = false;
            return;
        }

        if (minor.Value >= AccountingAmount.LargeAmountMinor && !_largeConfirmed)
        {
            _largeConfirmed = true;
            ToastText = Localizer.GetFormatString(
                "Accounting.LargeAmountConfirm", Money(minor.Value));
            ShowUndo = false;
            return;
        }

        var category = QuickCategories.FirstOrDefault(c => c.IsSelected);
        var ledger = _snapshot.DefaultLedger;
        var isRefund = _refundOfId is not null;
        var original = isRefund ? _snapshot.Find(_refundOfId!.Value) : null;
        if (isRefund && original is null)
        {
            ToastText = Localizer.GetString("Accounting.RefundInvalid");
            ShowUndo = false;
            return;
        }

        var payload = new AccountingPayloadDto
        {
            LedgerId = ledger?.Id ?? AccountingService.DefaultLedgerId,
            TxType = isRefund ? AccountingTxType.Expense : (AccountingTxType)QuickType,
            AmountMinor = isRefund ? -minor.Value : minor.Value,
            // A refund stays in the original category/account.
            CategoryId = isRefund
                ? original!.Payload.CategoryId
                : category?.Id ?? Guid.Empty,
            AccountId = isRefund ? original!.Payload.AccountId : QuickAccount.Id,
            ToAccountId = !isRefund && QuickType == 2 ? QuickToAccount?.Id : null,
            OccurredOn = QuickDate,
            Note = QuickNote.Trim(),
            Merchant = QuickMerchant.Trim(),
            RefundOfId = _refundOfId,
        };

        // 2-minute same-amount same-category duplicate hint (never blocks).
        var duplicate = _editingId is null && _snapshot.Transactions.Any(t =>
            t.Payload.AmountMinor == payload.AmountMinor
            && t.Payload.CategoryId == payload.CategoryId
            && t.Payload.TxType == payload.TxType
            && DateTimeOffset.Now - t.Envelope.UpdatedAt < TimeSpan.FromMinutes(2));

        AccountingRecord saved;
        try
        {
            saved = await _service.SaveAsync(
                AccountingRecordKind.Transaction, _editingId, payload);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ToastText = Localizer.GetString(
                isRefund ? "Accounting.RefundInvalid" : "Accounting.SaveFailed");
            ShowUndo = false;
            return;
        }

        _lastSavedId = saved.Id;
        if (category is not null && !isRefund)
        {
            await _service.SetLastCategoryIdAsync(category.Id);
        }

        await _service.SetLastAccountIdAsync(QuickAccount.Id);

        ToastText = duplicate
            ? Localizer.GetString("Accounting.DuplicateHint")
            : Localizer.GetString("Accounting.Saved");
        ShowUndo = true;
        _editingId = null;
        _refundOfId = null;
        IsRefundMode = false;
        AmountExpression = string.Empty;
        QuickNote = string.Empty;
        QuickMerchant = string.Empty;
        if (!keepOpen)
        {
            IsQuickOpen = false;
        }

        await ReloadAsync();
    }

    /// <summary>Refund entry: opens the sheet prefilled from the original expense.</summary>
    [RelayCommand]
    private void OpenRefund(AccountingTxItemViewModel? item)
    {
        if (item is null || _snapshot?.Find(item.Id) is not { } record
            || record.Payload.TxType != AccountingTxType.Expense
            || record.Payload.AmountMinor <= 0)
        {
            return;
        }

        _editingId = null;
        _refundOfId = item.Id;
        IsRefundMode = true;
        QuickType = 0;
        AmountExpression = AccountingAmount.FormatPlain(record.Payload.AmountMinor);
        QuickNote = string.Empty;
        QuickMerchant = record.Payload.Merchant;
        QuickDate = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd");
        QuickAccount = Accounts.FirstOrDefault(a => a.Id == record.Payload.AccountId)
                       ?? QuickAccount;
        RebuildQuickCategories();
        foreach (var chip in QuickCategories)
        {
            chip.IsSelected = chip.Id == record.Payload.CategoryId;
        }

        IsQuickOpen = true;
    }

    [RelayCommand]
    private async Task UndoLastAsync()
    {
        if (_lastSavedId is { } id)
        {
            await _service.RecycleTransactionAsync(id);
            _lastSavedId = null;
            ShowUndo = false;
            ToastText = Localizer.GetString("Accounting.DeletedToast");
            await ReloadAsync();
        }
    }

    [RelayCommand]
    private void EditTransaction(AccountingTxItemViewModel? item)
    {
        if (item is null || _snapshot?.Find(item.Id) is not { } record)
        {
            return;
        }

        _editingId = item.Id;
        _refundOfId = record.Payload.RefundOfId;
        IsRefundMode = _refundOfId is not null;
        QuickType = (int)record.Payload.TxType;
        AmountExpression = AccountingAmount.FormatPlain(
            Math.Abs(record.Payload.AmountMinor));
        QuickNote = record.Payload.Note;
        QuickMerchant = record.Payload.Merchant;
        QuickDate = record.Payload.OccurredOn;
        QuickAccount = Accounts.FirstOrDefault(a => a.Id == record.Payload.AccountId)
                       ?? QuickAccount;
        QuickToAccount = Accounts.FirstOrDefault(a => a.Id == record.Payload.ToAccountId)
                         ?? QuickToAccount;
        RebuildQuickCategories();
        foreach (var chip in QuickCategories)
        {
            chip.IsSelected = chip.Id == record.Payload.CategoryId;
        }

        IsQuickOpen = true;
    }

    [RelayCommand]
    private async Task DeleteTransactionAsync(AccountingTxItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            await _service.RecycleTransactionAsync(item.Id);
        }
        catch (InvalidOperationException)
        {
            ToastText = Localizer.GetString("Accounting.HasRefunds");
            ShowUndo = false;
            return;
        }

        _lastSavedId = item.Id;
        ToastText = Localizer.GetString("Accounting.DeletedToast");
        ShowUndo = true;
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task RestoreRecycledAsync(AccountingTxItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _service.RestoreTransactionAsync(item.Id);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task PurgeRecycledAsync(AccountingTxItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _service.DeleteAsync(item.Id);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task SetBudgetAsync()
    {
        if (_snapshot?.DefaultLedger is not { } ledger)
        {
            return;
        }

        var minor = AccountingAmount.EvaluateExpression(BudgetInput) ?? 0;
        await _service.SetBudgetAsync(ledger.Id, Month, minor);
        BudgetInput = string.Empty;
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task AddAccountAsync()
    {
        if (string.IsNullOrWhiteSpace(NewAccountName) || _snapshot?.DefaultLedger is not { } ledger)
        {
            return;
        }

        await _service.SaveAsync(AccountingRecordKind.Account, null, new AccountingPayloadDto
        {
            Name = NewAccountName.Trim(),
            LedgerId = ledger.Id,
            InitialBalanceMinor = AccountingAmount.EvaluateExpression(NewAccountInitial) ?? 0,
        });
        NewAccountName = string.Empty;
        NewAccountInitial = string.Empty;
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteAccountAsync(AccountingAccountItemViewModel? account)
    {
        if (account is null || _snapshot is null)
        {
            return;
        }

        if (_snapshot.Accounts.Count <= 1)
        {
            ToastText = Localizer.GetString("Accounting.LastAccount");
            ShowUndo = false;
            return;
        }

        var referencing = _snapshot.Records.Count(r =>
            r.Kind == AccountingRecordKind.Transaction
            && !r.Envelope.Deleted
            && (r.Payload.AccountId == account.Id
                || r.Payload.ToAccountId == account.Id));
        if (referencing > 0)
        {
            ToastText = Localizer.GetFormatString(
                "Accounting.AccountInUse", referencing);
            ShowUndo = false;
            return;
        }

        try
        {
            await _service.DeleteAsync(account.Id);
        }
        catch (InvalidOperationException)
        {
            ToastText = Localizer.GetString("Accounting.SaveFailed");
            ShowUndo = false;
            return;
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task AddCategoryAsync()
    {
        if (string.IsNullOrWhiteSpace(NewCategoryName) || _snapshot?.DefaultLedger is not { } ledger)
        {
            return;
        }

        await _service.SaveAsync(AccountingRecordKind.Category, null, new AccountingPayloadDto
        {
            Name = NewCategoryName.Trim(),
            LedgerId = ledger.Id,
            CategoryKind = QuickType == 1
                ? AccountingCategoryKind.Income
                : AccountingCategoryKind.Expense,
            SortOrder = 100 + _snapshot.Categories.Count,
        });
        NewCategoryName = string.Empty;
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteCategoryAsync(AccountingChipViewModel? chip)
    {
        if (chip is null || _snapshot is null)
        {
            return;
        }

        var referencing = _snapshot.Records.Count(r =>
            r.Kind == AccountingRecordKind.Transaction
            && !r.Envelope.Deleted
            && r.Payload.CategoryId == chip.Id);
        if (referencing > 0)
        {
            ToastText = Localizer.GetFormatString(
                "Accounting.CategoryInUse", referencing);
            ShowUndo = false;
            return;
        }

        try
        {
            await _service.DeleteAsync(chip.Id);
        }
        catch (InvalidOperationException)
        {
            ToastText = Localizer.GetString("Accounting.LastCategory");
            ShowUndo = false;
            return;
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task ResolveConflictKeepWinnerAsync(AccountingConflictItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _service.ResolveConflictAsync(item.Id, keepLoser: false);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task ResolveConflictKeepLoserAsync(AccountingConflictItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _service.ResolveConflictAsync(item.Id, keepLoser: true);
        await ReloadAsync();
    }

    [RelayCommand]
    private void OpenSyncCenter() =>
        SyncCenterRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private async Task SyncNowAsync() => await SyncNowCoreAsync();

    private async Task SyncNowCoreAsync()
    {
        if (_sync is null)
        {
            return;
        }

        // Re-check the unified gate at round time: the master
        // switch may have closed since the page prepared, and
        // the coordinator itself holds no switch state.
        if (_unifiedSync is not null)
        {
            var unified = await _unifiedSync.RefreshAsync();
            IsSyncEnabled = unified.IsLineAllowed(
                Shiguang.Core.Sync.SyncLine.Accounting);
            if (!IsSyncEnabled)
            {
                SyncStatusText = Localizer.GetString(
                    unified.MasterEnabled
                        ? "Accounting.SyncDisclosurePending"
                        : "Accounting.SyncMasterOff");
                return;
            }
        }

        try
        {
            var result = await _sync.SyncNowAsync();
            SyncStatusText = result is null
                ? Localizer.GetString("Accounting.SyncNotConfigured")
                : Localizer.GetFormatString(
                      "Accounting.SyncDone",
                      result.UploadedMirrors,
                      result.DownloadedMirrors,
                      result.UnresolvedConflicts)
                  + (result.SkippedRemoteRecords > 0
                      ? Localizer.GetFormatString(
                          "Accounting.SyncSkipped", result.SkippedRemoteRecords)
                      : string.Empty);
            await ReloadAsync();
        }
        catch (AccountingSyncSchemaException)
        {
            SyncStatusText = Localizer.GetString("Accounting.SyncSchemaGate");
        }
        catch (AccountingSyncFingerprintException)
        {
            SyncStatusText = Localizer.GetString("Accounting.SyncFingerprintGate");
        }
        catch (AccountingSyncManifestException)
        {
            SyncStatusText = Localizer.GetString("Accounting.SyncSchemaGate");
        }
        catch (Exception ex)
        {
            SyncStatusText = ex.Message;
        }
    }

    [RelayCommand]
    private async Task ExportCsvAsync()
    {
        if (_snapshot is null || _export is null)
        {
            return;
        }

        var csv = AccountingService.ExportCsv(_snapshot, NameOf);
        var path = await _export.SaveTextFileAsync(
            $"shiguang-accounting-{DateTime.Now:yyyyMMdd}.csv", csv);
        if (path is not null)
        {
            ToastText = Localizer.GetFormatString("Accounting.ExportDone", path);
            ShowUndo = false;
        }
    }

    // ---- diary linkage / profile tile ------------------------------

    /// <summary>
    /// 我页磁贴副标题 from the already-loaded snapshot, with ZERO
    /// store access: opening/leaving the accounting page must never
    /// queue behind the sync merge on the service gate just to
    /// render a subtitle (2026-12-23 exit-freeze: Close awaited a
    /// full LoadAsync while the merge held the gate for seconds,
    /// and the still-running open command left the 记账 tile grey).
    /// Locked returns the unlock hint (zero amounts); null means
    /// "no snapshot yet" and the caller may refresh in background.
    /// HideAmounts is the in-memory switch PrepareAsync loaded from
    /// kv, so the hidden-amounts masking is preserved.
    /// </summary>
    public string? TryProfileSubtitleFromSnapshot()
    {
        if (!_service.IsUnlocked)
        {
            return Localizer.GetString("Accounting.ProfileSubtitleLocked");
        }

        return _snapshot is null ? null : FormatProfileSubtitle(_snapshot, HideAmounts);
    }

    private string FormatProfileSubtitle(AccountingSnapshot snapshot, bool hide)
    {
        var month = AccountingAnalyticsService.MonthOf(DateOnly.FromDateTime(DateTime.Now));
        var summary = _analytics.MonthSummary(snapshot, month);
        return Localizer.GetFormatString(
            "Accounting.ProfileSubtitle",
            hide ? Localizer.GetString("Accounting.Hidden")
                : "¥" + AccountingAmount.Format(summary.ExpenseMinor));
    }

    /// <summary>我页磁贴副标题； locked = zero amounts, just the unlock hint.</summary>
    public async Task<string> ProfileSubtitleAsync()
    {
        if (TryProfileSubtitleFromSnapshot() is { } cached)
        {
            return cached;
        }

        var snapshot = await _service.LoadAsync();
        var hide = await _service.Store.GetKvAsync(AccountingKvKeys.HideAmounts) == "1";
        // Keep the snapshot + hide switch so the next subtitle is
        // the zero-load path above. Backing field directly: the
        // property setter would rewrite kv and rebuild the surface.
        _snapshot = snapshot;
#pragma warning disable MVVMTK0034 // intentional: no kv rewrite / surface rebuild
        _hideAmounts = hide;
#pragma warning restore MVVMTK0034
        return FormatProfileSubtitle(snapshot, hide);
    }

    /// <summary>日记「这一天」消费卡 text for a diary date; null while locked.</summary>
    public async Task<string?> DayCardTextAsync(DateOnly date)
    {
        if (!_service.IsUnlocked)
        {
            return null;
        }

        var snapshot = await _service.LoadAsync();
        var day = _analytics.DaySummary(snapshot, date.ToString("yyyy-MM-dd"));
        if (day.TransactionCount == 0)
        {
            return Localizer.GetString("Accounting.ThisDayEmpty");
        }

        // The diary 这一天 card respects 隐藏金额 like every
        // other surface (must-fix 5).
        var hide = await _service.Store.GetKvAsync(AccountingKvKeys.HideAmounts) == "1";
        var hidden = Localizer.GetString("Accounting.Hidden");
        return Localizer.GetFormatString(
            "Accounting.ThisDaySummary",
            hide ? hidden : "¥" + AccountingAmount.Format(day.ExpenseMinor),
            hide ? hidden : "¥" + AccountingAmount.Format(day.IncomeMinor),
            day.TransactionCount);
    }

    /// <summary>
    /// 阅读页正文底部消费卡 (效果图口径): 当日支出汇总 + 明细.
    /// Null while locked or when the day has no entries (card hidden).
    /// Amounts respect the global 隐藏金额 switch.
    /// </summary>
    public async Task<AccountingDayCard?> DayCardAsync(DateOnly date)
    {
        if (!_service.IsUnlocked)
        {
            return null;
        }

        var snapshot = await _service.LoadAsync();
        var key = date.ToString("yyyy-MM-dd");
        var day = _analytics.DaySummary(snapshot, key);
        if (day.TransactionCount == 0)
        {
            return null;
        }

        // Raw amounts + initial hidden flag: the card's eye toggle
        // masks locally, starting from the global 隐藏金额 switch.
        var hidden = await _service.Store.GetKvAsync(AccountingKvKeys.HideAmounts) == "1";
        var previous = HideAmounts;
        HideAmounts = false;
        try
        {
            var items = snapshot.Transactions
                .Where(t => t.Payload.OccurredOn == key)
                .OrderByDescending(t => t.Envelope.LogicalClock)
                .Select(t => ToItem(snapshot, t))
                .ToList();
            return new AccountingDayCard(Money(day.ExpenseMinor), hidden, items);
        }
        finally
        {
            HideAmounts = previous;
        }
    }
}
