namespace Shiguang.Core.Accounting;

/// <summary>
/// Pure calculations for 存钱目标 (independent jars) and the asset
/// overview. Goals never deduct accounts and never count into
/// total assets — a goal earmarks money that already sits in some
/// asset bucket, so counting both would double-count (user ruling
/// 2026-12-24). Asset balances are manual snapshots （股票/基金填
/// 当前市值）; no bank/broker feed exists.
/// </summary>
public static class AccountingWealth
{
    public sealed record GoalProgress(
        long TargetMinor,
        long SavedMinor,
        long RemainingMinor,
        double Fraction,
        bool IsCompleted,
        int? MonthsToGo,
        string? EtaMonth);

    public static GoalProgress Progress(AccountingPayloadDto goal, DateOnly today)
    {
        var target = Math.Max(0, goal.TargetAmountMinor);
        var saved = Math.Max(0, goal.SavedAmountMinor);
        var remaining = Math.Max(0, target - saved);
        var fraction = target <= 0 ? 0 : Math.Min(1.0, (double)saved / target);
        var completed = target > 0 && saved >= target;
        int? months = null;
        string? eta = null;
        if (!completed && remaining > 0 && goal.MonthlyAmountMinor > 0)
        {
            months = (int)Math.Ceiling((double)remaining / goal.MonthlyAmountMinor);
            var etaDate = new DateOnly(today.Year, today.Month, 1).AddMonths(months.Value);
            eta = $"{etaDate.Year:D4}-{etaDate.Month:D2}";
        }

        return new GoalProgress(target, saved, remaining, fraction, completed, months, eta);
    }

    public sealed record AssetLine(
        AccountingRecord Category,
        long BalanceMinor,
        double ShareFraction,
        DateTimeOffset? UpdatedAt);

    public sealed record AssetOverview(
        long TotalMinor,
        long MonthChangeMinor,
        bool HasMonthBaseline,
        DateTimeOffset? LastUpdatedAt,
        IReadOnlyList<AssetLine> Lines,
        IReadOnlyList<(string Month, long TotalMinor)> Trend);

    /// <summary>
    /// Total + per-bucket share from the buckets' current balances;
    /// 本月变化 and the 6-month trend come from dated balance points
    /// (latest point per bucket at or before each month end; a
    /// bucket with no point yet contributes its current balance only
    /// to the current month, never back-filled into history).
    /// </summary>
    public static AssetOverview Overview(AccountingSnapshot snapshot, DateOnly today)
    {
        var categories = snapshot.AssetCategories;
        var total = categories.Sum(c => Math.Max(0, c.Payload.BalanceMinor));
        var lines = categories.Select(c =>
        {
            var balance = Math.Max(0, c.Payload.BalanceMinor);
            return new AssetLine(
                c,
                balance,
                total <= 0 ? 0 : (double)balance / total,
                c.Payload.BalanceUpdatedAt);
        }).ToList();
        var lastUpdated = categories
            .Select(c => c.Payload.BalanceUpdatedAt)
            .Where(t => t is not null)
            .Max();

        var liveIds = categories.Select(c => c.Id).ToHashSet();
        var points = snapshot.AssetBalances
            .Where(b => liveIds.Contains(b.Payload.AssetCategoryId)
                        && DateOnly.TryParseExact(b.Payload.OccurredOn, "yyyy-MM-dd", out _))
            .Select(b => (
                CategoryId: b.Payload.AssetCategoryId,
                Date: DateOnly.ParseExact(b.Payload.OccurredOn, "yyyy-MM-dd"),
                Balance: Math.Max(0, b.Payload.BalanceMinor),
                Clock: b.Envelope.LogicalClock))
            .ToList();

        long TotalAt(DateOnly monthEnd, bool currentMonth)
        {
            long sum = 0;
            foreach (var category in categories)
            {
                var point = points
                    .Where(p => p.CategoryId == category.Id && p.Date <= monthEnd)
                    .OrderByDescending(p => p.Date)
                    .ThenByDescending(p => p.Clock)
                    .FirstOrDefault();
                if (point.CategoryId != Guid.Empty)
                {
                    sum += point.Balance;
                }
                else if (currentMonth)
                {
                    sum += Math.Max(0, category.Payload.BalanceMinor);
                }
            }

            return sum;
        }

        var trend = new List<(string, long)>();
        var firstOfMonth = new DateOnly(today.Year, today.Month, 1);
        for (var i = 5; i >= 0; i--)
        {
            var month = firstOfMonth.AddMonths(-i);
            var monthEnd = i == 0 ? today : month.AddMonths(1).AddDays(-1);
            trend.Add(($"{month.Year:D4}-{month.Month:D2}", TotalAt(monthEnd, i == 0)));
        }

        var prevMonthEnd = firstOfMonth.AddDays(-1);
        var hasBaseline = points.Any(p => p.Date <= prevMonthEnd);
        var monthChange = hasBaseline ? total - TotalAt(prevMonthEnd, false) : 0;
        return new AssetOverview(total, monthChange, hasBaseline, lastUpdated, lines, trend);
    }
}
