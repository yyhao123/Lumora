using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
}

/// <summary>One asset bucket row （现金/银行存款/基金/股票/其他/自定义）.</summary>
public sealed class AccountingAssetItemViewModel
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string BalanceText { get; init; }
    public required string ShareText { get; init; }
    public required double SharePercent { get; init; }
    public string UpdatedText { get; init; } = string.Empty;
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
    private string _assetUpdatedText = string.Empty;

    [ObservableProperty]
    private AccountingGoalItemViewModel? _primaryGoal;

    public bool HasGoals => Goals.Count > 0;
    public bool ShowHomeList => !ShowStats && !ShowGoals && !ShowAssets;

    partial void OnShowStatsChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));
    partial void OnShowGoalsChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));
    partial void OnShowAssetsChanged(bool value) => OnPropertyChanged(nameof(ShowHomeList));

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
        foreach (var goal in snapshot.SavingsGoals)
        {
            var progress = AccountingWealth.Progress(goal.Payload, today);
            var linked = goal.Payload.LinkedAssetCategoryId is { } linkedId
                ? snapshot.AssetCategories.FirstOrDefault(c => c.Id == linkedId)
                : null;
            Goals.Add(new AccountingGoalItemViewModel
            {
                Id = goal.Id,
                Name = goal.Payload.Name,
                SavedOfText = Localizer.GetFormatString(
                    "Accounting.Goal.SavedOf",
                    Money(progress.SavedMinor), Money(progress.TargetMinor)),
                RemainingText = progress.IsCompleted
                    ? Localizer.GetString("Accounting.Goal.Completed")
                    : Localizer.GetFormatString(
                        "Accounting.Goal.Remaining", Money(progress.RemainingMinor)),
                PercentText = HideAmounts
                    ? Localizer.GetString("Accounting.Hidden")
                    : $"{progress.Fraction * 100:0}%",
                Percent = progress.Fraction * 100,
                IsCompleted = progress.IsCompleted,
                MonthlyText = goal.Payload.MonthlyAmountMinor > 0
                    ? Localizer.GetFormatString(
                        "Accounting.Goal.Monthly", Money(goal.Payload.MonthlyAmountMinor))
                    : string.Empty,
                EtaText = progress.EtaMonth is { } eta
                    ? Localizer.GetFormatString("Accounting.Goal.Eta", eta)
                    : string.Empty,
                LinkedAssetText = linked is null
                    ? string.Empty
                    : Localizer.GetFormatString(
                        "Accounting.Goal.LinkedAssetRef", NameOf(linked)),
            });
        }

        PrimaryGoal = Goals.FirstOrDefault(g => !g.IsCompleted) ?? Goals.FirstOrDefault();
        OnPropertyChanged(nameof(HasGoals));

        var overview = AccountingWealth.Overview(snapshot, today);
        TotalAssetsText = Money(overview.TotalMinor);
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

        AssetItems.Clear();
        foreach (var line in overview.Lines)
        {
            AssetItems.Add(new AccountingAssetItemViewModel
            {
                Id = line.Category.Id,
                Name = NameOf(line.Category),
                BalanceText = Money(line.BalanceMinor),
                ShareText = $"{line.ShareFraction * 100:0}%",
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
                AmountText = Money(point.TotalMinor),
                Percent = (double)point.TotalMinor / maxTrend * 100,
            });
        }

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

    private void ClearWealthForLock()
    {
        Goals.Clear();
        AssetItems.Clear();
        AssetTrendBars.Clear();
        AssetChoices.Clear();
        PrimaryGoal = null;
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
        OnPropertyChanged(nameof(ShowHomeList));
    }

    // ---- navigation -------------------------------------------------

    [RelayCommand]
    private void OpenGoals()
    {
        ShowGoals = true;
        ShowAssets = false;
        ShowStats = false;
    }

    [RelayCommand]
    private void OpenAssets()
    {
        ShowAssets = true;
        ShowGoals = false;
        ShowStats = false;
    }

    [RelayCommand]
    private void BackToList()
    {
        ShowGoals = ShowAssets = ShowStats = false;
    }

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
        _goalAdjustIsDeposit = deposit;
        GoalAdjustTitle = Localizer.GetFormatString(
            deposit ? "Accounting.Goal.DepositTitle" : "Accounting.Goal.WithdrawTitle",
            goal.Name);
        GoalAdjustAmount = string.Empty;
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
        if (goal is null)
        {
            return;
        }

        await _service.DeleteAsync(goal.Id);
        await ReloadAsync();
    }

    // ---- asset commands ---------------------------------------------

    [RelayCommand]
    private void OpenAssetUpdate(AccountingAssetItemViewModel? item)
    {
        var record = item is null
            ? null
            : _snapshot?.AssetCategories.FirstOrDefault(c => c.Id == item.Id);
        if (record is null)
        {
            return;
        }

        _assetUpdateId = record.Id;
        AssetUpdateTitle = Localizer.GetFormatString(
            "Accounting.Asset.UpdateTitle", NameOf(record));
        AssetBalanceInput = AccountingAmount.FormatPlain(record.Payload.BalanceMinor);
        IsAssetUpdateOpen = true;
    }

    [RelayCommand]
    private void CloseAssetUpdate() => IsAssetUpdateOpen = false;

    [RelayCommand]
    private async Task ConfirmAssetUpdateAsync()
    {
        var minor = AccountingAmount.EvaluateExpression(AssetBalanceInput);
        if (_assetUpdateId is not { } id || minor is null || minor < 0)
        {
            ToastText = Localizer.GetString("Accounting.SaveFailed");
            ShowUndo = false;
            return;
        }

        await _service.UpdateAssetBalanceAsync(id, minor.Value);
        IsAssetUpdateOpen = false;
        await ReloadAsync();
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
