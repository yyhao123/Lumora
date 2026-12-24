using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Accounting;

namespace Shiguang.App.ViewModels;

/// <summary>One savings-goal card （独立目标罐：存钱不扣账户、不进总资产）.</summary>
public sealed class AccountingGoalItemViewModel
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string SavedOfText { get; init; }
    public required string RemainingText { get; init; }
    public required string PercentText { get; init; }
    public required double Percent { get; init; }
    public required bool IsCompleted { get; init; }
    public string MonthlyText { get; init; } = string.Empty;
    public string EtaText { get; init; } = string.Empty;
    public string LinkedAssetText { get; init; } = string.Empty;

    /// <summary>Mockup goal icon tile (phone / plane / shield / target by name).</summary>
    public string IconPath { get; init; } = string.Empty;
    public string SavedText { get; init; } = string.Empty;
    public string TargetText { get; init; } = string.Empty;
    public string RemainingAmountText { get; init; } = string.Empty;

    /// <summary>Detail-page values without the label prefix (label is its own row).</summary>
    public string MonthlyAmountText { get; init; } = string.Empty;
    public string EtaDateText { get; init; } = string.Empty;

    /// <summary>Android mockup: each goal carries its own colour (icon/progress).</summary>
    public string ColorHex { get; init; } = "#F6A609";
    public IBrush ColorBrush => new SolidColorBrush(Color.Parse(ColorHex));
    public IBrush ColorTintBrush =>
        new SolidColorBrush(Color.Parse("#22" + ColorHex.TrimStart('#')));
    public bool IsArchived { get; init; }
    public long SavedMinor { get; init; }
    public long TargetMinor { get; init; }
    public long MonthlyMinor { get; init; }
    public string LinkedAssetName { get; init; } = string.Empty;
}

/// <summary>One 存取记录 row on the goal detail page.</summary>
public sealed class AccountingGoalEntryItemViewModel
{
    public required string LabelText { get; init; }
    public required string DateText { get; init; }
    public required string AmountText { get; init; }
    public required string BalanceAfterText { get; init; }
    public required bool IsPositive { get; init; }
}

/// <summary>
/// One asset bucket row （现金/银行存款/基金/股票/其他/自定义）.
/// Observable + mutable balance fields so an optimistic save can
/// update the row in place instead of clearing/rebuilding the
/// whole asset list (collection rebuild + drawer close landing in
/// the same frame was the visible jank, 2026-12-24 round 2).
/// </summary>
public sealed partial class AccountingAssetItemViewModel : ObservableObject
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }

    [ObservableProperty]
    private string _balanceText = string.Empty;

    [ObservableProperty]
    private string _shareText = string.Empty;

    [ObservableProperty]
    private double _sharePercent;

    [ObservableProperty]
    private string _updatedText = string.Empty;

    /// <summary>Desktop mockup asset colour: 现金绿 / 银行存款琥珀 / 基金蓝 / 股票红 / 其他紫.</summary>
    public string ColorHex { get; init; } = "#9A7BFF";

    public IBrush ColorBrush => new SolidColorBrush(Color.Parse(ColorHex));

    /// <summary>Android mockup asset colour: 现金琥珀 / 银行蓝 / 基金 teal / 股票紫 / 其他灰.</summary>
    public string PhoneColorHex { get; init; } = "#8A94A3";
    public IBrush PhoneColorBrush => new SolidColorBrush(Color.Parse(PhoneColorHex));
    public IBrush PhoneColorTintBrush =>
        new SolidColorBrush(Color.Parse("#22" + PhoneColorHex.TrimStart('#')));
    public string IconPath { get; init; } = string.Empty;

    [ObservableProperty]
    private long _balanceMinor;

    [ObservableProperty]
    private string _shareTextPhone = string.Empty;
}

/// <summary>Linked-asset picker row; Id null = 不关联.</summary>
public sealed class AccountingAssetChoiceViewModel
{
    public Guid? Id { get; init; }
    public required string Name { get; init; }
}

public sealed partial class AccountingViewModel
{
    // ---- savings goals + asset overview state ----------------------

    public ObservableCollection<AccountingGoalItemViewModel> Goals { get; } = [];
    public ObservableCollection<AccountingGoalItemViewModel> ArchivedGoals { get; } = [];
    public ObservableCollection<AccountingGoalEntryItemViewModel> GoalHistory { get; } = [];
    public ObservableCollection<AccountingAssetItemViewModel> AssetItems { get; } = [];
    public ObservableCollection<AccountingBarViewModel> AssetTrendBars { get; } = [];
    public ObservableCollection<AccountingAssetChoiceViewModel> AssetChoices { get; } = [];

    [ObservableProperty]
    private bool _showGoals;

    [ObservableProperty]
    private bool _showAssets;

    [ObservableProperty]
    private string _totalAssetsText = string.Empty;

    [ObservableProperty]
    private string _assetMonthChangeText = string.Empty;

    [ObservableProperty]
    private bool _assetMonthChangePositive = true;

    [ObservableProperty]
    private string _assetMonthChangeShortText = string.Empty;

    [ObservableProperty]
    private string _assetMonthChangeFullText = string.Empty;

    [ObservableProperty]
    private string _assetMonthChangeAmountText = string.Empty;

    [ObservableProperty]
    private bool _assetMonthChangeHasBaseline;

    [ObservableProperty]
    private string _assetTrendStartText = string.Empty;

    [ObservableProperty]
    private string _assetTrendEndText = string.Empty;

    [ObservableProperty]
    private string _goalsCountText = string.Empty;

    [ObservableProperty]
    private bool _isGoalMenuOpen;

    [ObservableProperty]
    private bool _isAssetMenuOpen;

    [ObservableProperty]
    private string _goalAdjustPreviewText = string.Empty;

    [ObservableProperty]
    private string _assetUpdatePreviewText = string.Empty;

    [ObservableProperty]
    private string _assetUpdateErrorText = string.Empty;

    [ObservableProperty]
    private bool _isAssetUpdateValid;

    [ObservableProperty]
    private bool _isAssetUpdateSaving;

    // Saving no longer disables the sheet: confirm closes the
    // drawer optimistically and persists on a serial background
    // queue, so reopening (same or another bucket) and saving
    // again is safe — the queue preserves order.
    public bool CanConfirmAssetUpdate => IsAssetUpdateValid;

    public string AssetUpdateSaveText => Localizer.GetString("Accounting.Save");

    partial void OnIsAssetUpdateValidChanged(bool value) =>
        OnPropertyChanged(nameof(CanConfirmAssetUpdate));

    private long _totalAssetsMinor;
    private AccountingGoalItemViewModel? _goalAdjustItem;
    private AccountingAssetItemViewModel? _assetUpdateItem;

    [ObservableProperty]
    private bool _isAssetAddOpen;

    [RelayCommand]
    private void ToggleAssetAdd() => IsAssetAddOpen = !IsAssetAddOpen;

    [ObservableProperty]
    private string _assetUpdatedText = string.Empty;

    [ObservableProperty]
    private AccountingGoalItemViewModel? _primaryGoal;

    public bool HasGoals => Goals.Count > 0;
    public bool HasArchivedGoals => ArchivedGoals.Count > 0;
    public bool HasGoalHistory => GoalHistory.Count > 0;
    public bool ShowHomeList => !ShowStats && !ShowGoals && !ShowAssets && !ShowGoalDetail && !ShowManage;

    partial void OnShowStatsChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));
    partial void OnShowGoalsChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));
    partial void OnShowAssetsChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));
    partial void OnShowGoalDetailChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));
    partial void OnShowManageChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));

    // Goal detail screen （进度环 + 已存/剩余/月存/预计， mockup detail page)
    [ObservableProperty]
    private bool _showGoalDetail;

    // Accounts/categories/conflicts/recycle management screen.
    // Kept off the mockup home columns (desktop left = overview /
    // category / entry only); reached from the entry card on
    // desktop and the 更多 sheet on phone.
    [ObservableProperty]
    private bool _showManage;

    [ObservableProperty]
    private AccountingGoalItemViewModel? _selectedGoal;

    [RelayCommand]
    private void OpenGoalDetail(AccountingGoalItemViewModel? goal)
    {
        if (goal is null)
        {
            return;
        }

        SelectedGoal = goal;
        if (_snapshot is not null)
        {
            BuildGoalHistory(_snapshot, goal.Id);
        }

        ShowGoalDetail = true;
        ShowGoals = ShowAssets = ShowStats = ShowManage = false;
    }

    [RelayCommand]
    private void BackToGoals()
    {
        ShowGoalDetail = false;
        ShowGoals = true;
    }

    // Goal adjust sheet （存钱/取出）
    [ObservableProperty]
    private bool _isGoalAdjustOpen;

    [ObservableProperty]
    private string _goalAdjustTitle = string.Empty;

    [ObservableProperty]
    private string _goalAdjustAmount = string.Empty;

    private Guid? _goalAdjustId;
    private bool _goalAdjustIsDeposit = true;

    // Goal edit sheet （新建/编辑）
    [ObservableProperty]
    private bool _isGoalEditOpen;

    [ObservableProperty]
    private string _goalNameInput = string.Empty;

    [ObservableProperty]
    private string _goalTargetInput = string.Empty;

    [ObservableProperty]
    private string _goalSavedInput = string.Empty;

    [ObservableProperty]
    private string _goalMonthlyInput = string.Empty;

    [ObservableProperty]
    private AccountingAssetChoiceViewModel? _goalLinkedAsset;

    private Guid? _goalEditId;

    // Asset update sheet
    [ObservableProperty]
    private bool _isAssetUpdateOpen;

    [ObservableProperty]
    private string _assetUpdateTitle = string.Empty;

    [ObservableProperty]
    private string _assetBalanceInput = string.Empty;

    [ObservableProperty]
    private string _newAssetCategoryName = string.Empty;

    private Guid? _assetUpdateId;

    private void RebuildWealth(AccountingSnapshot snapshot)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        Goals.Clear();
        ArchivedGoals.Clear();
        var goalIndex = 0;
        foreach (var goal in snapshot.SavingsGoals)
        {
            var progress = AccountingWealth.Progress(goal.Payload, today);
            var linked = goal.Payload.LinkedAssetCategoryId is { } linkedId
                ? snapshot.AssetCategories.FirstOrDefault(c => c.Id == linkedId)
                : null;
            var item = new AccountingGoalItemViewModel
            {
                Id = goal.Id,
                Name = goal.Payload.Name,
                SavedOfText = Localizer.GetFormatString(
                    "Accounting.Goal.SavedOf",
                    MoneyTrim(progress.SavedMinor), MoneyTrim(progress.TargetMinor)),
                RemainingText = progress.IsCompleted
                    ? Localizer.GetString("Accounting.Goal.Completed")
                    : Localizer.GetFormatString(
                        "Accounting.Goal.Remaining", MoneyTrim(progress.RemainingMinor)),
                PercentText = HideAmounts
                    ? Localizer.GetString("Accounting.Hidden")
                    : $"{progress.Fraction * 100:0}%",
                Percent = progress.Fraction * 100,
                IsCompleted = progress.IsCompleted,
                MonthlyText = goal.Payload.MonthlyAmountMinor > 0
                    ? Localizer.GetFormatString(
                        "Accounting.Goal.Monthly", MoneyTrim(goal.Payload.MonthlyAmountMinor))
                    : string.Empty,
                EtaText = progress.EtaMonth is { } eta
                    ? Localizer.GetFormatString(
                        "Accounting.Goal.EtaShort", MonthTitleOf(eta))
                    : string.Empty,
                LinkedAssetText = linked is null
                    ? string.Empty
                    : Localizer.GetFormatString(
                        "Accounting.Goal.LinkedAssetRef", NameOf(linked)),
                IconPath = GoalIconFor(goal.Payload.Name),
                SavedText = MoneyTrim(progress.SavedMinor),
                TargetText = MoneyTrim(progress.TargetMinor),
                RemainingAmountText = MoneyTrim(progress.RemainingMinor),
                MonthlyAmountText = goal.Payload.MonthlyAmountMinor > 0
                    ? MoneyTrim(goal.Payload.MonthlyAmountMinor)
                    : "—",
                EtaDateText = progress.EtaMonth is { } etaMonth
                    ? MonthTitleOf(etaMonth)
                    : "—",
                ColorHex = GoalColorFor(goalIndex++),
                SavedMinor = progress.SavedMinor,
                TargetMinor = progress.TargetMinor,
                MonthlyMinor = goal.Payload.MonthlyAmountMinor,
                LinkedAssetName = linked is null ? string.Empty : NameOf(linked),
                IsArchived = goal.Payload.ArchivedAt is not null,
            };
            (item.IsArchived ? ArchivedGoals : Goals).Add(item);
        }

        PrimaryGoal = Goals.FirstOrDefault(g => !g.IsCompleted) ?? Goals.FirstOrDefault();
        if (SelectedGoal is not null)
        {
            SelectedGoal = Goals.Concat(ArchivedGoals)
                               .FirstOrDefault(g => g.Id == SelectedGoal.Id)
                           ?? SelectedGoal;
            BuildGoalHistory(snapshot, SelectedGoal.Id);
        }
        else
        {
            GoalHistory.Clear();
            OnPropertyChanged(nameof(HasGoalHistory));
        }

        OnPropertyChanged(nameof(HasGoals));
        OnPropertyChanged(nameof(HasArchivedGoals));
        GoalsCountText = Localizer.GetFormatString(
            "Accounting.Goal.AllCount", Goals.Count);

        var overview = AccountingWealth.Overview(snapshot, today);
        ApplyAssetOverviewTexts(overview);

        AssetItems.Clear();
        for (var assetIndex = 0; assetIndex < overview.Lines.Count; assetIndex++)
        {
            var line = overview.Lines[assetIndex];
            AssetItems.Add(new AccountingAssetItemViewModel
            {
                Id = line.Category.Id,
                Name = NameOf(line.Category),
                ColorHex = AssetColorFor(line.Category.Payload.SemanticCode, assetIndex),
                PhoneColorHex = AssetPhoneColorFor(
                    line.Category.Payload.SemanticCode, assetIndex),
                IconPath = AssetIconFor(line.Category.Payload.SemanticCode),
                BalanceMinor = line.BalanceMinor,
                BalanceText = MoneyTrim(line.BalanceMinor),
                ShareText = $"{line.ShareFraction * 100:0}%",
                ShareTextPhone = $"{line.ShareFraction * 100:0.0}%",
                SharePercent = line.ShareFraction * 100,
                UpdatedText = line.UpdatedAt is { } at
                    ? Localizer.GetFormatString(
                        "Accounting.Asset.Updated", at.LocalDateTime.ToString("MM-dd"))
                    : Localizer.GetString("Accounting.Asset.NotUpdated"),
            });
        }

        AssetTrendBars.Clear();
        var maxTrend = Math.Max(1, overview.Trend.Max(t => t.TotalMinor));
        foreach (var point in overview.Trend)
        {
            AssetTrendBars.Add(new AccountingBarViewModel
            {
                Name = point.Month,
                AmountText = MoneyTrim(point.TotalMinor),
                Percent = (double)point.TotalMinor / maxTrend * 100,
                ValueMinor = point.TotalMinor,
                MonthLabel = MonthLabelOf(point.Month),
            });
        }

        AssetTrendStartText = AssetTrendBars.Count > 0
            ? $"{AssetTrendBars[0].MonthLabel} {AssetTrendBars[0].AmountText}"
            : string.Empty;
        AssetTrendEndText = AssetTrendBars.Count > 0
            ? $"{AssetTrendBars[^1].MonthLabel} {AssetTrendBars[^1].AmountText}"
            : string.Empty;

        var selectedLinkedId = GoalLinkedAsset?.Id;
        AssetChoices.Clear();
        AssetChoices.Add(new AccountingAssetChoiceViewModel
        {
            Id = null,
            Name = Localizer.GetString("Accounting.Goal.None"),
        });
        foreach (var category in snapshot.AssetCategories)
        {
            AssetChoices.Add(new AccountingAssetChoiceViewModel
            {
                Id = category.Id,
                Name = NameOf(category),
            });
        }

        GoalLinkedAsset = AssetChoices.FirstOrDefault(c => c.Id == selectedLinkedId)
                          ?? AssetChoices[0];
    }

/// <summary>Total / month-change / updated texts from an overview (shared by full rebuild and incremental optimistic apply).</summary>
    private void ApplyAssetOverviewTexts(AccountingWealth.AssetOverview overview)
    {
        _totalAssetsMinor = overview.TotalMinor;
        TotalAssetsText = MoneyTrim(overview.TotalMinor);
        AssetMonthChangeShortText = overview.HasMonthBaseline
            ? Localizer.GetFormatString(
                "Accounting.Asset.MonthChange",
                (overview.MonthChangeMinor >= 0 ? "+" : "-")
                + MoneyTrim(Math.Abs(overview.MonthChangeMinor)))
            : Localizer.GetString("Accounting.Asset.MonthChangeNone");
        AssetMonthChangeHasBaseline = overview.HasMonthBaseline;
        AssetMonthChangeAmountText = overview.HasMonthBaseline
            ? (overview.MonthChangeMinor >= 0 ? "+" : "-")
              + MoneyTrim(Math.Abs(overview.MonthChangeMinor))
            : "—";
        AssetMonthChangeFullText = overview.HasMonthBaseline
            ? AssetMonthChangeShortText
              + (overview.TotalMinor - overview.MonthChangeMinor > 0
                  ? $"（{(overview.MonthChangeMinor >= 0 ? "+" : "-")}"
                    + $"{Math.Abs((double)overview.MonthChangeMinor / (overview.TotalMinor - overview.MonthChangeMinor)) * 100:0.0}%）"
                  : string.Empty)
            : Localizer.GetString("Accounting.Asset.NoBaseline");
        AssetMonthChangePositive = overview.MonthChangeMinor >= 0;
        AssetMonthChangeText = overview.HasMonthBaseline
            ? Localizer.GetFormatString(
                "Accounting.Asset.MonthChange",
                (overview.MonthChangeMinor >= 0 ? "+" : "-")
                + Money(Math.Abs(overview.MonthChangeMinor)))
            : Localizer.GetString("Accounting.Asset.NoBaseline");
        AssetUpdatedText = overview.LastUpdatedAt is { } updated
            ? Localizer.GetFormatString(
                "Accounting.Asset.Updated", updated.LocalDateTime.ToString("MM-dd HH:mm"))
            : Localizer.GetString("Accounting.Asset.NotUpdated");
    }

    /// <summary>
    /// Incremental asset apply after an optimistic save (or its
    /// rollback / persist confirmation): updates the existing row
    /// view-models and trend bars IN PLACE — no collection
    /// Clear/Add, no goal/list rebuild — so the frame that closes
    /// the drawer stays cheap. Falls back to a full wealth rebuild
    /// only when the row set no longer matches the overview.
    /// </summary>
    private void ApplyAssetOverviewInPlace(AccountingSnapshot snapshot)
    {
        var overview = AccountingWealth.Overview(
            snapshot, DateOnly.FromDateTime(DateTime.Now));
        ApplyAssetOverviewTexts(overview);

        if (AssetItems.Count != overview.Lines.Count
            || overview.Lines.Any(line =>
                AssetItems.All(item => item.Id != line.Category.Id)))
        {
            RebuildWealth(snapshot);
            return;
        }

        foreach (var line in overview.Lines)
        {
            var item = AssetItems.First(i => i.Id == line.Category.Id);
            item.BalanceMinor = line.BalanceMinor;
            item.BalanceText = MoneyTrim(line.BalanceMinor);
            item.ShareText = $"{line.ShareFraction * 100:0}%";
            item.ShareTextPhone = $"{line.ShareFraction * 100:0.0}%";
            item.SharePercent = line.ShareFraction * 100;
            item.UpdatedText = line.UpdatedAt is { } at
                ? Localizer.GetFormatString(
                    "Accounting.Asset.Updated", at.LocalDateTime.ToString("MM-dd"))
                : Localizer.GetString("Accounting.Asset.NotUpdated");
        }

        if (AssetTrendBars.Count == overview.Trend.Count)
        {
            var maxTrend = Math.Max(1, overview.Trend.Max(t => t.TotalMinor));
            for (var i = 0; i < overview.Trend.Count; i++)
            {
                AssetTrendBars[i].AmountText = MoneyTrim(overview.Trend[i].TotalMinor);
                AssetTrendBars[i].Percent =
                    (double)overview.Trend[i].TotalMinor / maxTrend * 100;
                AssetTrendBars[i].ValueMinor = overview.Trend[i].TotalMinor;
            }

            AssetTrendStartText = AssetTrendBars.Count > 0
                ? $"{AssetTrendBars[0].MonthLabel} {AssetTrendBars[0].AmountText}"
                : string.Empty;
            AssetTrendEndText = AssetTrendBars.Count > 0
                ? $"{AssetTrendBars[^1].MonthLabel} {AssetTrendBars[^1].AmountText}"
                : string.Empty;
        }
    }

    private void BuildGoalHistory(AccountingSnapshot snapshot, Guid goalId)
    {
        GoalHistory.Clear();
        foreach (var entry in snapshot.SavingsGoalEntriesFor(goalId))
        {
            var delta = entry.Payload.GoalEntryDeltaMinor;
            GoalHistory.Add(new AccountingGoalEntryItemViewModel
            {
                LabelText = entry.Payload.SemanticCode switch
                {
                    "deposit" => Localizer.GetString("Accounting.Goal.Deposit"),
                    "withdraw" => Localizer.GetString("Accounting.Goal.Withdraw"),
                    "opening" => Localizer.GetString("Accounting.Goal.HistoryOpening"),
                    "adjustment" => Localizer.GetString("Accounting.Goal.HistoryAdjustment"),
                    _ => Localizer.GetString("Accounting.Goal.HistoryReconcile"),
                },
                DateText = entry.Payload.OccurredOn,
                AmountText = HideAmounts
                    ? Localizer.GetString("Accounting.Hidden")
                    : (delta > 0 ? "+" : "-") + MoneyTrim(Math.Abs(delta)),
                BalanceAfterText = Localizer.GetFormatString(
                    "Accounting.Goal.HistoryBalanceAfter",
                    MoneyTrim(entry.Payload.GoalBalanceAfterMinor)),
                IsPositive = delta > 0,
            });
        }

        OnPropertyChanged(nameof(HasGoalHistory));
    }

    /// <summary>Mockup asset colours by seeded semantic code; custom categories cycle.</summary>
    public static string AssetColorFor(string? semanticCode, int index = 0) => semanticCode switch
    {
        "asset_cash" => "#58B08C",
        "asset_bank" => "#F6A91C",
        "asset_fund" => "#5B8DEF",
        "asset_stock" => "#E0655A",
        "asset_other" => "#9A7BFF",
        _ => new[] { "#58B08C", "#F6A91C", "#5B8DEF", "#E0655A", "#9A7BFF" }[Math.Abs(index) % 5],
    };

    /// <summary>Android mockup asset colours (differ from desktop mockup).</summary>
    public static string AssetPhoneColorFor(string? semanticCode, int index = 0) =>
        semanticCode switch
        {
            "asset_cash" => "#F6A609",
            "asset_bank" => "#5B8DEF",
            "asset_fund" => "#3FB8A6",
            "asset_stock" => "#9A7BFF",
            "asset_other" => "#8A94A3",
            _ => new[] { "#F6A609", "#5B8DEF", "#3FB8A6", "#9A7BFF", "#E56B9A" }
                [Math.Abs(index) % 5],
        };

    /// <summary>Android mockup asset row icons (linear, category colour).</summary>
    public static string AssetIconFor(string? semanticCode) => semanticCode switch
    {
        "asset_cash" => "M3,7 L21,7 L21,17 L3,17 Z M12,10.2 A1.8,1.8 0 1 0 12,13.8 A1.8,1.8 0 1 0 12,10.2 M6,10 L6.01,10 M18,14 L18.01,14",
        "asset_bank" => "M3,9.5 L12,4 L21,9.5 M5,9.5 L5,18 M9.5,9.5 L9.5,18 M14.5,9.5 L14.5,18 M19,9.5 L19,18 M3,20.5 L21,20.5",
        "asset_fund" => "M4,19 L9,12.5 L13,15.5 L20,6.5 M15,6.5 L20,6.5 L20,11.5",
        "asset_stock" => "M5,20 L5,11 M10,20 L10,5 M15,20 L15,14 M20,20 L20,8",
        _ => "M4,8 L12,4 L20,8 L20,16 L12,20 L4,16 Z M4,8 L12,12 L20,8 M12,12 L12,20",
    };

    /// <summary>Android mockup goal colours cycle per goal.</summary>
    public static string GoalColorFor(int index) =>
        new[] { "#F6A609", "#3FB8A6", "#45C483", "#5B8DEF", "#9A7BFF", "#E56B9A" }
            [Math.Abs(index) % 6];

    private string MonthTitleOf(string monthKey) =>
        monthKey.Length == 7
        && int.TryParse(monthKey.AsSpan(0, 4), out var y)
        && int.TryParse(monthKey.AsSpan(5, 2), out var m)
            ? Localizer.GetFormatString("Accounting.MonthTitle", y, m)
            : monthKey;

    /// <summary>Mockup goal icons: phone / paper plane / shield-check / target fallback.</summary>
    public static string GoalIconFor(string name)
    {
        if (name.Contains('机') || name.Contains("phone", StringComparison.OrdinalIgnoreCase))
        {
            return "M7,3 L17,3 A1,1 0 0 1 18,4 L18,20 A1,1 0 0 1 17,21 L7,21 A1,1 0 0 1 6,20 L6,4 A1,1 0 0 1 7,3 M10.5,18.5 L13.5,18.5";
        }

        if (name.Contains('旅') || name.Contains('游') || name.Contains('行'))
        {
            return "M21,3 L10.5,13.5 M21,3 L14,21 L10.5,13.5 L3,10 Z";
        }

        if (name.Contains('应') || name.Contains('备') || name.Contains('保'))
        {
            return "M12,3 L19,5.5 L19,11 C19,16 16,19.5 12,21 C8,19.5 5,16 5,11 L5,5.5 Z M9,11.5 L11.2,13.7 L15,9.8";
        }

        return "M12,21 A9,9 0 1 0 12,3 A9,9 0 1 0 12,21 M12,16.5 A4.5,4.5 0 1 0 12,7.5 A4.5,4.5 0 1 0 12,16.5 M12,12 L12.01,12";
    }

    private void ClearWealthForLock()
    {
        Goals.Clear();
        ArchivedGoals.Clear();
        GoalHistory.Clear();
        AssetItems.Clear();
        AssetTrendBars.Clear();
        AssetChoices.Clear();
        PrimaryGoal = null;
        SelectedGoal = null;
        ShowGoalDetail = false;
        ShowManage = false;
        IsGoalMenuOpen = false;
        TotalAssetsText = AssetMonthChangeText = AssetUpdatedText = string.Empty;
        ShowGoals = ShowAssets = false;
        IsMoreOpen = false;
        IsGoalAdjustOpen = IsGoalEditOpen = IsAssetUpdateOpen = false;
        GoalAdjustTitle = GoalAdjustAmount = string.Empty;
        GoalNameInput = GoalTargetInput = GoalSavedInput = GoalMonthlyInput = string.Empty;
        GoalLinkedAsset = null;
        AssetUpdateTitle = AssetBalanceInput = NewAssetCategoryName = string.Empty;
        _goalAdjustId = _goalEditId = _assetUpdateId = null;
        OnPropertyChanged(nameof(HasGoals));
        OnPropertyChanged(nameof(HasArchivedGoals));
        OnPropertyChanged(nameof(HasGoalHistory));
        OnPropertyChanged(nameof(ShowHomeList));
    }

    // ---- navigation -------------------------------------------------

    [RelayCommand]
    private void OpenGoals()
    {
        ShowGoals = true;
        ShowGoalDetail = false;
        ShowAssets = false;
        ShowStats = false;
        ShowManage = false;
    }

    [RelayCommand]
    private void OpenAssets()
    {
        ShowAssets = true;
        ShowGoals = false;
        ShowGoalDetail = false;
        ShowStats = false;
        ShowManage = false;
    }

    [RelayCommand]
    private void BackToList()
    {
        ShowGoals = ShowAssets = ShowStats = ShowGoalDetail = ShowManage = false;
    }

    [RelayCommand]
    private void OpenManage()
    {
        ShowManage = true;
        ShowGoals = ShowAssets = ShowStats = ShowGoalDetail = false;
        IsMoreOpen = false;
    }

    [RelayCommand]
    private void MenuManage() => OpenManage();

    [RelayCommand]
    private void MenuHideAmounts()
    {
        IsMoreOpen = false;
        ToggleHideAmounts();
    }

    [RelayCommand]
    private void ToggleGoalMenu() => IsGoalMenuOpen = !IsGoalMenuOpen;

    [RelayCommand]
    private void ToggleAssetMenu() => IsAssetMenuOpen = !IsAssetMenuOpen;

    [ObservableProperty]
    private bool _isMoreOpen;

    [RelayCommand]
    private void ToggleMore() => IsMoreOpen = !IsMoreOpen;

    [RelayCommand]
    private void MenuStats() { IsMoreOpen = false; ToggleStats(); }

    [RelayCommand]
    private void MenuGoals() { IsMoreOpen = false; OpenGoals(); }

    [RelayCommand]
    private void MenuAssets() { IsMoreOpen = false; OpenAssets(); }

    [RelayCommand]
    private async Task MenuExportAsync() { IsMoreOpen = false; await ExportCsvAsync(); }

    [RelayCommand]
    private void MenuReport() { IsMoreOpen = false; OpenReport(); }

    [RelayCommand]
    private async Task MenuSyncNowAsync() { IsMoreOpen = false; await SyncNowAsync(); }

    [RelayCommand]
    private void MenuSyncCenter() { IsMoreOpen = false; OpenSyncCenter(); }

    [RelayCommand]
    private void ToggleTxActions(AccountingTxItemViewModel? item)
    {
        if (item is not null)
        {
            item.ShowActions = !item.ShowActions;
        }
    }

    // ---- goal commands ----------------------------------------------

    [RelayCommand]
    private void OpenGoalDeposit(AccountingGoalItemViewModel? goal) =>
        OpenGoalAdjust(goal, deposit: true);

    [RelayCommand]
    private void OpenGoalWithdraw(AccountingGoalItemViewModel? goal) =>
        OpenGoalAdjust(goal, deposit: false);

    private void OpenGoalAdjust(AccountingGoalItemViewModel? goal, bool deposit)
    {
        if (goal is null)
        {
            return;
        }

        _goalAdjustId = goal.Id;
        _goalAdjustItem = goal;
        _goalAdjustIsDeposit = deposit;
        GoalAdjustTitle = Localizer.GetFormatString(
            deposit ? "Accounting.Goal.DepositTitle" : "Accounting.Goal.WithdrawTitle",
            goal.Name);
        GoalAdjustAmount = string.Empty;
        UpdateGoalAdjustPreview();
        IsGoalAdjustOpen = true;
    }

    [RelayCommand]
    private void SetGoalAdjustQuick(string? yuan)
    {
        if (!string.IsNullOrWhiteSpace(yuan))
        {
            GoalAdjustAmount = yuan;
        }
    }

    partial void OnGoalAdjustAmountChanged(string value) => UpdateGoalAdjustPreview();

    private void UpdateGoalAdjustPreview()
    {
        if (_goalAdjustItem is not { } goal)
        {
            GoalAdjustPreviewText = string.Empty;
            return;
        }

        var minor = AccountingAmount.EvaluateExpression(GoalAdjustAmount) ?? 0;
        var saved = Math.Max(0,
            goal.SavedMinor + (_goalAdjustIsDeposit ? minor : -minor));
        var percent = goal.TargetMinor > 0
            ? Math.Min(100, (double)saved / goal.TargetMinor * 100)
            : 0;
        var remaining = Math.Max(0, goal.TargetMinor - saved);
        GoalAdjustPreviewText = Localizer.GetFormatString(
            "Accounting.Goal.AdjustPreview",
            MoneyTrim(saved), $"{percent:0}%", MoneyTrim(remaining));
    }

    [RelayCommand]
    private void CloseGoalAdjust() => IsGoalAdjustOpen = false;

    [RelayCommand]
    private async Task ConfirmGoalAdjustAsync()
    {
        var minor = AccountingAmount.EvaluateExpression(GoalAdjustAmount) ?? 0;
        if (_goalAdjustId is not { } id || minor <= 0)
        {
            return;
        }

        try
        {
            await _service.AdjustSavingsGoalAsync(
                id, _goalAdjustIsDeposit ? minor : -minor);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ToastText = Localizer.GetString("Accounting.SaveFailed");
            ShowUndo = false;
            return;
        }

        IsGoalAdjustOpen = false;
        await ReloadAsync();
    }

    [RelayCommand]
    private void OpenGoalNew()
    {
        _goalEditId = null;
        GoalNameInput = GoalTargetInput = GoalSavedInput = GoalMonthlyInput = string.Empty;
        GoalLinkedAsset = AssetChoices.FirstOrDefault();
        IsGoalEditOpen = true;
    }

    [RelayCommand]
    private void OpenGoalEdit(AccountingGoalItemViewModel? goal)
    {
        IsGoalMenuOpen = false;
        var record = goal is null
            ? null
            : _snapshot?.SavingsGoals.FirstOrDefault(g => g.Id == goal.Id);
        if (record is null)
        {
            return;
        }

        _goalEditId = record.Id;
        GoalNameInput = record.Payload.Name;
        GoalTargetInput = AccountingAmount.FormatPlain(record.Payload.TargetAmountMinor);
        GoalSavedInput = AccountingAmount.FormatPlain(record.Payload.SavedAmountMinor);
        GoalMonthlyInput = record.Payload.MonthlyAmountMinor > 0
            ? AccountingAmount.FormatPlain(record.Payload.MonthlyAmountMinor)
            : string.Empty;
        GoalLinkedAsset = AssetChoices.FirstOrDefault(
                              c => c.Id == record.Payload.LinkedAssetCategoryId)
                          ?? AssetChoices.FirstOrDefault();
        IsGoalEditOpen = true;
    }

    [RelayCommand]
    private void CloseGoalEdit() => IsGoalEditOpen = false;

    [RelayCommand]
    private async Task SaveGoalAsync()
    {
        var target = AccountingAmount.EvaluateExpression(GoalTargetInput) ?? 0;
        if (string.IsNullOrWhiteSpace(GoalNameInput) || target <= 0)
        {
            ToastText = Localizer.GetString("Accounting.Goal.Invalid");
            ShowUndo = false;
            return;
        }

        try
        {
            await _service.SaveSavingsGoalAsync(
                _goalEditId,
                GoalNameInput,
                target,
                Math.Max(0, AccountingAmount.EvaluateExpression(GoalSavedInput) ?? 0),
                Math.Max(0, AccountingAmount.EvaluateExpression(GoalMonthlyInput) ?? 0),
                GoalLinkedAsset?.Id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            ToastText = Localizer.GetString("Accounting.Goal.Invalid");
            ShowUndo = false;
            return;
        }

        IsGoalEditOpen = false;
        ShowGoals = true;
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteGoalAsync(AccountingGoalItemViewModel? goal)
    {
        IsGoalMenuOpen = false;
        if (goal is null)
        {
            return;
        }

        await _service.DeleteSavingsGoalAsync(goal.Id);
        if (SelectedGoal?.Id == goal.Id)
        {
            SelectedGoal = null;
            ShowGoalDetail = false;
            ShowGoals = true;
        }

        await ReloadAsync();
    }

    [RelayCommand]
    private async Task ArchiveGoalAsync(AccountingGoalItemViewModel? goal)
    {
        IsGoalMenuOpen = false;
        if (goal is null)
        {
            return;
        }

        await _service.SetSavingsGoalArchivedAsync(goal.Id, archived: true);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task RestoreGoalAsync(AccountingGoalItemViewModel? goal)
    {
        IsGoalMenuOpen = false;
        if (goal is null)
        {
            return;
        }

        await _service.SetSavingsGoalArchivedAsync(goal.Id, archived: false);
        await ReloadAsync();
    }

    // ---- asset commands ---------------------------------------------

    [RelayCommand]
    private void OpenAssetUpdate(AccountingAssetItemViewModel? item)
    {
        // Reopening while a previous save still persists is fine:
        // the snapshot already carries the optimistic value and
        // the persist queue serialises writes in tap order.

        var record = item is null
            ? null
            : _snapshot?.AssetCategories.FirstOrDefault(c => c.Id == item.Id);
        if (record is null)
        {
            return;
        }

        _assetUpdateId = record.Id;
        _assetUpdateItem = item;
        // A stale toast from an earlier failed attempt must not
        // sit over the sheet (or the assets page after success)
        // claiming this update failed too.
        ToastText = string.Empty;
        ShowUndo = false;
        AssetUpdateTitle = Localizer.GetFormatString(
            "Accounting.Asset.UpdateTitle", NameOf(record));
        AssetBalanceInput = AccountingAmount.FormatPlain(record.Payload.BalanceMinor);
        UpdateAssetUpdatePreview();
        IsAssetUpdateOpen = true;
    }

    partial void OnAssetBalanceInputChanged(string value) =>
        UpdateAssetUpdatePreview();

    private void UpdateAssetUpdatePreview()
    {
        var minor = AccountingAmount.EvaluateExpression(AssetBalanceInput);
        IsAssetUpdateValid = _assetUpdateItem is not null
            && minor is >= 0;
        if (!IsAssetUpdateValid)
        {
            AssetUpdatePreviewText = string.Empty;
            // Say what is wrong while typing, in asset terms —
            // never the generic quick-entry "check amount and
            // account" toast after the fact.
            AssetUpdateErrorText = minor is < 0
                ? Localizer.GetString("Accounting.Asset.AmountNegative")
                : Localizer.GetString("Accounting.Asset.AmountInvalid");
            return;
        }

        AssetUpdateErrorText = string.Empty;
        AssetUpdatePreviewText = Localizer.GetFormatString(
            "Accounting.Asset.UpdatePreview",
            MoneyTrim(_totalAssetsMinor - _assetUpdateItem!.BalanceMinor + minor!.Value));
    }

    [RelayCommand]
    private void CloseAssetUpdate() => IsAssetUpdateOpen = false;

    // ---- optimistic asset save queue --------------------------------
    // Round 2 (2026-12-24 video: still ~1s, sometimes fast
    // sometimes slow): the old confirm awaited the whole persist
    // before closing — and Microsoft.Data.Sqlite's async APIs run
    // synchronously on the calling (UI) thread, each store op
    // opening a fresh connection. Gate contention with a sync
    // merge / full load made it variable. Now: tap -> optimistic
    // in-place update + drawer closes in the same frame; persist
    // starts immediately on a serial background queue (order
    // preserved across rapid re-saves). Kill-window: if the
    // process dies before the queued write commits, that one
    // edit is lost — the write is not debounced or delayed, so
    // the window is queue-wait + one transaction (see the
    // asset-save timing log lines), typically well under the old
    // tap-to-close time the user already waited through.
    private readonly object _assetSaveLock = new();
    private Task _assetSaveQueue = Task.CompletedTask;
    private int _assetSaveSeq;
    private int _assetSavesPending;
    private readonly Dictionary<Guid, int> _assetLatestSaveSeq = [];

    /// <summary>Completes when every queued optimistic asset save has persisted (tests / shutdown flush).</summary>
    public Task PendingAssetSaves
    {
        get { lock (_assetSaveLock) { return _assetSaveQueue; } }
    }

    [RelayCommand]
    private Task ConfirmAssetUpdateAsync()
    {
        var click = System.Diagnostics.Stopwatch.StartNew();
        // Re-entry guard: the first tap closes the drawer
        // synchronously below, so a repeat tap lands here with
        // the sheet already closed and is silently ignored —
        // never a bogus "save failed" over a saved balance.
        if (!IsAssetUpdateOpen)
        {
            return Task.CompletedTask;
        }

        var minor = AccountingAmount.EvaluateExpression(AssetBalanceInput);
        if (minor is null || minor < 0)
        {
            // Format problem: inline hint + disabled Save; stay open.
            UpdateAssetUpdatePreview();
            return Task.CompletedTask;
        }

        if (_assetUpdateId is not { } id)
        {
            ToastText = Localizer.GetString("Accounting.Asset.UpdateFailed");
            ShowUndo = false;
            return Task.CompletedTask;
        }

        // Optimistic apply + close FIRST, in this frame. The
        // snapshot records are swapped for optimistic clones so
        // total/shares/trend recompute from the same source the
        // persist confirmation will later replace with the real
        // envelopes; rollback state is the previous record pair.
        var rollback = ApplyOptimisticAssetBalance(id, minor.Value);
        _assetUpdateId = null;
        _assetUpdateItem = null;
        IsAssetUpdateOpen = false;
        ToastText = string.Empty;
        ShowUndo = false;
        CrashLog.Step(
            $"asset-save click-close={click.ElapsedMilliseconds}ms");

        int seq;
        Task persist;
        lock (_assetSaveLock)
        {
            seq = ++_assetSaveSeq;
            _assetLatestSaveSeq[id] = seq;
            _assetSavesPending++;
            var previous = _assetSaveQueue;
            persist = PersistAssetUpdateAsync(
                previous, seq, id, minor.Value, rollback);
            _assetSaveQueue = persist;
        }

        IsAssetUpdateSaving = true;
        return persist;
    }

    private sealed record AssetSaveRollback(
        AccountingRecord? PreviousCategory,
        AccountingRecord? PreviousPoint,
        Guid PointId);

    /// <summary>Swaps optimistic category + today-point records into the snapshot and applies them in place. Returns rollback state.</summary>
    private AssetSaveRollback ApplyOptimisticAssetBalance(Guid id, long minor)
    {
        var now = DateTimeOffset.Now;
        var day = now.ToString("yyyy-MM-dd");
        var pointId = AccountingDeterministicId.For($"asset-balance:{id}:{day}");
        if (_snapshot?.Records is not List<AccountingRecord> records)
        {
            return new AssetSaveRollback(null, null, pointId);
        }

        var categoryIndex = records.FindIndex(r => r.Id == id);
        var previousCategory = categoryIndex >= 0 ? records[categoryIndex] : null;
        if (previousCategory is not null)
        {
            var payload = previousCategory.Payload.Clone();
            payload.BalanceMinor = minor;
            payload.BalanceUpdatedAt = now;
            records[categoryIndex] =
                new AccountingRecord(previousCategory.Envelope, payload);
        }

        var pointIndex = records.FindIndex(r => r.Id == pointId);
        var previousPoint = pointIndex >= 0 ? records[pointIndex] : null;
        var pointPayload = new AccountingPayloadDto
        {
            LedgerId = AccountingService.DefaultLedgerId,
            AssetCategoryId = id,
            BalanceMinor = minor,
            BalanceUpdatedAt = now,
            OccurredOn = day,
        };
        // Placeholder envelope until persist returns the real one:
        // clone with the point's own id/kind — reusing the
        // category envelope as-is would make the overview count
        // the point as another asset bucket (double total).
        var pointEnvelope = (previousPoint?.Envelope
                             ?? previousCategory!.Envelope).Clone();
        pointEnvelope.Id = pointId;
        pointEnvelope.Kind = AccountingRecordKind.AssetBalance;
        pointEnvelope.Deleted = false;
        var pointRecord = new AccountingRecord(pointEnvelope, pointPayload);
        if (pointIndex >= 0)
        {
            records[pointIndex] = pointRecord;
        }
        else if (previousCategory is not null)
        {
            records.Add(pointRecord);
        }

        ApplyAssetOverviewInPlace(_snapshot);
        return new AssetSaveRollback(previousCategory, previousPoint, pointId);
    }

    private async Task PersistAssetUpdateAsync(
        Task previous, int seq, Guid id, long minor, AssetSaveRollback rollback)
    {
        var queued = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Serial queue: rapid re-saves persist in tap order,
            // each minting its version from the previous write.
            // No ConfigureAwait(false): continuations must land
            // back on the UI context captured at tap time.
            try { await previous; }
            catch { /* previous save already reported its own failure */ }

            CrashLog.Step(
                $"asset-save queue-wait={queued.ElapsedMilliseconds}ms seq={seq}");
            // IO + crypto off the UI thread: Sqlite async APIs are
            // synchronous under the hood, so Task.Run is what
            // actually moves them.
            var saved = await Task.Run(() => _service.UpdateAssetBalanceAsync(
                id, minor, timingLog: CrashLog.Step));

            // Back on the caller's context for VM state. A
            // superseded save (newer tap for the same bucket
            // already optimistic) must not merge its older
            // envelopes over the newer display; the newer queued
            // persist merges its own when it lands.
            if (IsLatestAssetSave(id, seq)
                && _snapshot?.Records is List<AccountingRecord> records)
            {
                foreach (var record in saved)
                {
                    var index = records.FindIndex(r => r.Id == record.Id);
                    if (index >= 0)
                    {
                        records[index] = record;
                    }
                    else
                    {
                        records.Add(record);
                    }
                }

                ApplyAssetOverviewInPlace(_snapshot);
            }
        }
        catch (Exception ex)
        {
            CrashLog.Step(
                $"asset-save failed seq={seq}: {ex.GetType().Name}: {ex.Message}");
            if (IsLatestAssetSave(id, seq))
            {
                RollbackOptimisticAssetBalance(id, rollback);
                ToastText = Localizer.GetFormatString(
                    "Accounting.Asset.UpdateFailedReason", ex.Message);
                ShowUndo = false;
            }
        }
        finally
        {
            lock (_assetSaveLock)
            {
                if (--_assetSavesPending <= 0)
                {
                    _assetSavesPending = 0;
                    IsAssetUpdateSaving = false;
                }
            }
        }
    }

    private bool IsLatestAssetSave(Guid id, int seq)
    {
        lock (_assetSaveLock)
        {
            return _assetLatestSaveSeq.TryGetValue(id, out var latest)
                   && latest == seq;
        }
    }

    private void RollbackOptimisticAssetBalance(Guid id, AssetSaveRollback rollback)
    {
        if (_snapshot?.Records is not List<AccountingRecord> records
            || rollback.PreviousCategory is null)
        {
            return;
        }

        var categoryIndex = records.FindIndex(r => r.Id == id);
        if (categoryIndex >= 0)
        {
            records[categoryIndex] = rollback.PreviousCategory;
        }

        var pointIndex = records.FindIndex(r => r.Id == rollback.PointId);
        if (rollback.PreviousPoint is not null && pointIndex >= 0)
        {
            records[pointIndex] = rollback.PreviousPoint;
        }
        else if (rollback.PreviousPoint is null && pointIndex >= 0)
        {
            records.RemoveAt(pointIndex);
        }

        ApplyAssetOverviewInPlace(_snapshot);
    }

    [RelayCommand]
    private async Task AddAssetCategoryAsync()
    {
        if (string.IsNullOrWhiteSpace(NewAssetCategoryName))
        {
            return;
        }

        await _service.AddAssetCategoryAsync(NewAssetCategoryName);
        NewAssetCategoryName = string.Empty;
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteAssetCategoryFromSheetAsync()
    {
        if (_assetUpdateId is not { } id)
        {
            return;
        }

        IsAssetUpdateOpen = false;
        _assetUpdateId = null;
        await _service.DeleteAsync(id);
        await ReloadAsync();
    }

    [RelayCommand]
    private async Task DeleteAssetCategoryAsync(AccountingAssetItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _service.DeleteAsync(item.Id);
        await ReloadAsync();
    }
}
