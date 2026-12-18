namespace Shiguang.Core.Accounting;

/// <summary>One month's deterministic totals (integer minor units).</summary>
public sealed record AccountingMonthSummary(
    string Month,
    long ExpenseMinor,
    long IncomeMinor,
    int TransactionCount)
{
    public long NetMinor => IncomeMinor - ExpenseMinor;
}

public sealed record AccountingCategoryTotal(
    Guid CategoryId,
    long ExpenseMinor,
    int TransactionCount);

public sealed record AccountingBudgetProgress(
    string Month,
    long BudgetMinor,
    long SpentMinor)
{
    public long RemainingMinor => BudgetMinor - SpentMinor;
    public bool IsOver => SpentMinor > BudgetMinor;

    /// <summary>0..1+ for the progress bar (amber, never red).</summary>
    public double Fraction => BudgetMinor <= 0 ? 0 : (double)SpentMinor / BudgetMinor;
}

public sealed record AccountingDaySummary(
    string Date,
    long ExpenseMinor,
    long IncomeMinor,
    int TransactionCount);

/// <summary>
/// The deterministic statistics kernel — the single口径 the UI
/// shows today and the future AI layer will narrate (amounts are
/// computed here, locally, in integer minor units; a model never
/// does arithmetic). Pure functions over a decrypted snapshot:
/// transfers never count as income/expense, refunds (negative
/// expense) net into their category/month, recycled rows and
/// conflict-inbox copies never count anywhere.
/// </summary>
public interface IAccountingAnalyticsService
{
    AccountingMonthSummary MonthSummary(AccountingSnapshot snapshot, string month);
    IReadOnlyList<AccountingCategoryTotal> CategoryRanking(AccountingSnapshot snapshot, string month);
    IReadOnlyList<AccountingMonthSummary> Trend(AccountingSnapshot snapshot, string endMonth, int months);
    IReadOnlyList<AccountingMonthSummary> Year(AccountingSnapshot snapshot, int year);
    AccountingBudgetProgress? BudgetProgress(AccountingSnapshot snapshot, string month);
    long AccountBalance(AccountingSnapshot snapshot, Guid accountId);
    IReadOnlyDictionary<Guid, long> AccountBalances(AccountingSnapshot snapshot);
    AccountingDaySummary DaySummary(AccountingSnapshot snapshot, string date);
}

public sealed class AccountingAnalyticsService : IAccountingAnalyticsService
{
    public AccountingMonthSummary MonthSummary(AccountingSnapshot snapshot, string month)
    {
        long expense = 0, income = 0;
        var count = 0;
        foreach (var tx in snapshot.Transactions)
        {
            if (!tx.Payload.OccurredOn.StartsWith(month, StringComparison.Ordinal))
            {
                continue;
            }

            count++;
            switch (tx.Payload.TxType)
            {
                case AccountingTxType.Expense:
                    expense += tx.Payload.AmountMinor;
                    break;
                case AccountingTxType.Income:
                    income += tx.Payload.AmountMinor;
                    break;
            }
        }

        return new AccountingMonthSummary(month, expense, income, count);
    }

    public IReadOnlyList<AccountingCategoryTotal> CategoryRanking(
        AccountingSnapshot snapshot, string month)
    {
        var byCategory = new Dictionary<Guid, (long Total, int Count)>();
        foreach (var tx in snapshot.Transactions)
        {
            if (tx.Payload.TxType != AccountingTxType.Expense
                || !tx.Payload.OccurredOn.StartsWith(month, StringComparison.Ordinal))
            {
                continue;
            }

            var current = byCategory.GetValueOrDefault(tx.Payload.CategoryId);
            byCategory[tx.Payload.CategoryId] =
                (current.Total + tx.Payload.AmountMinor, current.Count + 1);
        }

        return byCategory
            .Select(pair => new AccountingCategoryTotal(pair.Key, pair.Value.Total, pair.Value.Count))
            .OrderByDescending(total => total.ExpenseMinor)
            .ToList();
    }

    public IReadOnlyList<AccountingMonthSummary> Trend(
        AccountingSnapshot snapshot, string endMonth, int months)
    {
        var end = ParseMonth(endMonth);
        var result = new List<AccountingMonthSummary>(months);
        for (var offset = months - 1; offset >= 0; offset--)
        {
            var month = end.AddMonths(-offset);
            result.Add(MonthSummary(snapshot, MonthKey(month.Year, month.Month)));
        }

        return result;
    }

    public IReadOnlyList<AccountingMonthSummary> Year(AccountingSnapshot snapshot, int year) =>
        Enumerable.Range(1, 12)
            .Select(month => MonthSummary(snapshot, MonthKey(year, month)))
            .ToList();

    public AccountingBudgetProgress? BudgetProgress(AccountingSnapshot snapshot, string month)
    {
        var budget = snapshot.Budgets
            .FirstOrDefault(b => b.Payload.BudgetMonth == month);
        if (budget is null || budget.Payload.BudgetAmountMinor <= 0)
        {
            return null;
        }

        var spent = MonthSummary(snapshot, month).ExpenseMinor;
        return new AccountingBudgetProgress(month, budget.Payload.BudgetAmountMinor, spent);
    }

    /// <summary>Balance is always computed, never stored: initial + income − expense ∓ transfers.</summary>
    public long AccountBalance(AccountingSnapshot snapshot, Guid accountId)
    {
        var account = snapshot.Find(accountId);
        var balance = account?.Payload.InitialBalanceMinor ?? 0;
        foreach (var tx in snapshot.Transactions)
        {
            var payload = tx.Payload;
            switch (payload.TxType)
            {
                case AccountingTxType.Expense when payload.AccountId == accountId:
                    balance -= payload.AmountMinor;
                    break;
                case AccountingTxType.Income when payload.AccountId == accountId:
                    balance += payload.AmountMinor;
                    break;
                case AccountingTxType.Transfer:
                    if (payload.AccountId == accountId)
                    {
                        balance -= payload.AmountMinor;
                    }

                    if (payload.ToAccountId == accountId)
                    {
                        balance += payload.AmountMinor;
                    }

                    break;
            }
        }

        return balance;
    }

    public IReadOnlyDictionary<Guid, long> AccountBalances(AccountingSnapshot snapshot) =>
        snapshot.Accounts.ToDictionary(
            account => account.Id,
            account => AccountBalance(snapshot, account.Id));

    public AccountingDaySummary DaySummary(AccountingSnapshot snapshot, string date)
    {
        long expense = 0, income = 0;
        var count = 0;
        foreach (var tx in snapshot.Transactions)
        {
            if (tx.Payload.OccurredOn != date)
            {
                continue;
            }

            count++;
            if (tx.Payload.TxType == AccountingTxType.Expense)
            {
                expense += tx.Payload.AmountMinor;
            }
            else if (tx.Payload.TxType == AccountingTxType.Income)
            {
                income += tx.Payload.AmountMinor;
            }
        }

        return new AccountingDaySummary(date, expense, income, count);
    }

    public static string MonthKey(int year, int month) => $"{year:0000}-{month:00}";

    public static string MonthOf(DateOnly date) => MonthKey(date.Year, date.Month);

    public static DateOnly ParseMonth(string month)
    {
        var parts = month.Split('-');
        return new DateOnly(int.Parse(parts[0]), int.Parse(parts[1]), 1);
    }
}
