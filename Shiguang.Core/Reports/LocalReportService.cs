using Shiguang.Core.Accounting;
using Shiguang.Core.Entities;

namespace Shiguang.Core.Reports;

/// <summary>Which local report period is being built.</summary>
public enum LocalReportKind
{
    Year,
    Month,
}

/// <summary>One diary highlight （大事记） row: date + title, tappable by id.</summary>
public sealed record LocalReportHighlight(
    Guid EntryId,
    DateOnly Date,
    string Title,
    string? Mood);

/// <summary>Highlights of one calendar month inside the report period.</summary>
public sealed record LocalReportHighlightMonth(
    string Month,
    IReadOnlyList<LocalReportHighlight> Items);

/// <summary>One mood bucket of the diary mood distribution.</summary>
public sealed record LocalReportMoodCount(string Mood, int Count);

/// <summary>
/// The deterministic local report (P0 年报/月报， no AI): every amount,
/// count and date below is computed on-device from the decrypted
/// accounting snapshot and the diary entries of the period. The
/// password vault never participates. A null snapshot (locked book)
/// yields zero amounts and no category/trend rows — the same
/// 锁定零金额口径 as accounting — and the caller must not pass diary
/// entries at all while locked.
/// </summary>
public sealed record LocalReport(
    LocalReportKind Kind,
    int Year,
    int Month,
    long IncomeMinor,
    long ExpenseMinor,
    int TransactionCount,
    IReadOnlyList<AccountingCategoryTotal> CategoryRanking,
    IReadOnlyList<AccountingMonthSummary> MonthlyTrend,
    IReadOnlyList<AccountingDaySummary> DailyTrend,
    int DiaryEntryCount,
    long DiaryWordCount,
    int DiaryActiveDays,
    IReadOnlyList<LocalReportMoodCount> MoodDistribution,
    IReadOnlyList<LocalReportHighlightMonth> Highlights)
{
    public long NetMinor => IncomeMinor - ExpenseMinor;

    public bool IsEmpty => TransactionCount == 0 && DiaryEntryCount == 0;
}

public interface ILocalReportService
{
    LocalReport Build(
        LocalReportKind kind,
        int year,
        int month,
        IReadOnlyList<DiaryEntry> entries,
        AccountingSnapshot? snapshot);
}

/// <summary>
/// Pure aggregation over the accounting analytics kernel
/// (<see cref="IAccountingAnalyticsService"/>), so the report can
/// never drift from the accounting口径： transfers never count as
/// income/expense, refunds (negative expense) net into their
/// category/month, recycled rows and conflict-inbox copies never
/// count (the snapshot's live-transaction projection already
/// excludes them).
/// </summary>
public sealed class LocalReportService : ILocalReportService
{
    private readonly IAccountingAnalyticsService _analytics;

    public LocalReportService(IAccountingAnalyticsService? analytics = null)
    {
        _analytics = analytics ?? new AccountingAnalyticsService();
    }

    public LocalReport Build(
        LocalReportKind kind,
        int year,
        int month,
        IReadOnlyList<DiaryEntry> entries,
        AccountingSnapshot? snapshot)
    {
        month = Math.Clamp(month, 1, 12);
        var start = kind == LocalReportKind.Year
            ? new DateOnly(year, 1, 1)
            : new DateOnly(year, month, 1);
        var end = kind == LocalReportKind.Year
            ? start.AddYears(1)
            : start.AddMonths(1);

        // ---- accounting (zero while locked / no snapshot) ----
        long income = 0, expense = 0;
        var txCount = 0;
        var categories = new List<AccountingCategoryTotal>();
        var monthlyTrend = new List<AccountingMonthSummary>();
        var dailyTrend = new List<AccountingDaySummary>();
        if (snapshot is not null)
        {
            if (kind == LocalReportKind.Year)
            {
                monthlyTrend = _analytics.Year(snapshot, year).ToList();
                foreach (var point in monthlyTrend)
                {
                    income += point.IncomeMinor;
                    expense += point.ExpenseMinor;
                    txCount += point.TransactionCount;
                }

                // Year category ranking = the twelve monthly
                // rankings merged, so it nets refunds exactly like
                // the monthly口径.
                var byCategory = new Dictionary<Guid, (long Total, int Count)>();
                for (var m = 1; m <= 12; m++)
                {
                    foreach (var total in _analytics.CategoryRanking(
                                 snapshot, AccountingAnalyticsService.MonthKey(year, m)))
                    {
                        var current = byCategory.GetValueOrDefault(total.CategoryId);
                        byCategory[total.CategoryId] =
                            (current.Total + total.ExpenseMinor,
                             current.Count + total.TransactionCount);
                    }
                }

                categories = byCategory
                    .Select(pair => new AccountingCategoryTotal(
                        pair.Key, pair.Value.Total, pair.Value.Count))
                    .OrderByDescending(total => total.ExpenseMinor)
                    .ToList();
            }
            else
            {
                var monthKey = AccountingAnalyticsService.MonthKey(year, month);
                var summary = _analytics.MonthSummary(snapshot, monthKey);
                income = summary.IncomeMinor;
                expense = summary.ExpenseMinor;
                txCount = summary.TransactionCount;
                categories = _analytics.CategoryRanking(snapshot, monthKey).ToList();
                for (var day = start; day < end; day = day.AddDays(1))
                {
                    dailyTrend.Add(_analytics.DaySummary(
                        snapshot, day.ToString("yyyy-MM-dd")));
                }
            }
        }

        // ---- diary ----
        var periodEntries = entries
            .Where(entry => entry.DeletedAt is null
                            && !entry.DecryptionFailed
                            && entry.DiaryDate >= start
                            && entry.DiaryDate < end)
            .OrderBy(entry => entry.DiaryDate)
            .ThenBy(entry => entry.CreatedAt)
            .ToList();

        var moods = periodEntries
            .Select(entry => entry.Mood?.Trim())
            .Where(mood => !string.IsNullOrEmpty(mood))
            .GroupBy(mood => mood!, StringComparer.Ordinal)
            .Select(group => new LocalReportMoodCount(group.Key, group.Count()))
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.Mood, StringComparer.Ordinal)
            .ToList();

        var highlights = periodEntries
            .GroupBy(entry => AccountingAnalyticsService.MonthKey(
                entry.DiaryDate.Year, entry.DiaryDate.Month))
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new LocalReportHighlightMonth(
                group.Key,
                group.Select(entry => new LocalReportHighlight(
                    entry.Id, entry.DiaryDate, entry.Title, entry.Mood)).ToList()))
            .ToList();

        return new LocalReport(
            kind,
            year,
            month,
            income,
            expense,
            txCount,
            categories,
            monthlyTrend,
            dailyTrend,
            periodEntries.Count,
            periodEntries.Sum(entry => (long)Math.Max(0, entry.WordCount)),
            periodEntries.Select(entry => entry.DiaryDate).Distinct().Count(),
            moods,
            highlights);
    }

    /// <summary>
    /// Years that have any diary entry or accounting transaction,
    /// newest first; the current year is always present so the
    /// picker never starts empty.
    /// </summary>
    public static IReadOnlyList<int> AvailableYears(
        IReadOnlyList<DiaryEntry> entries,
        AccountingSnapshot? snapshot,
        int currentYear)
    {
        var years = new SortedSet<int> { currentYear };
        foreach (var entry in entries)
        {
            if (entry.DeletedAt is null && entry.DiaryDate.Year > 1)
            {
                years.Add(entry.DiaryDate.Year);
            }
        }

        if (snapshot is not null)
        {
            foreach (var tx in snapshot.Transactions)
            {
                if (tx.Payload.OccurredOn.Length >= 4
                    && int.TryParse(tx.Payload.OccurredOn[..4], out var year)
                    && year > 1)
                {
                    years.Add(year);
                }
            }
        }

        return years.Reverse().ToList();
    }
}
