using System.Net;
using System.Text;
using Shiguang.Core.Accounting;
using Shiguang.Core.Entities;
using Shiguang.Core.Reports;

namespace Shiguang.Core.Ai;

/// <summary>One locally retrieved diary snippet (FTS hit) offered at L2.</summary>
public sealed record AiSnippetHit(
    Guid EntryId, DateOnly Date, string Title, string Snippet);

/// <summary>Result of one locally executed tool, shown in the approval preview before it is sent.</summary>
public sealed record AiToolResult(
    string ToolName,
    AiPrivacyLevel Level,
    string Text,
    IReadOnlyList<AiSource> Sources,
    int DiaryEntryCount,
    int SnippetCount,
    int TransactionCount);

/// <summary>
/// Builds the exact context block for one chat send from local facts
/// only. Amounts, counts and dates are computed here, on-device,
/// through the same analytics kernel as the accounting UI and the
/// P0 report (integer minor units) — the model is told to narrate,
/// never to do arithmetic. The password vault is not an input to
/// this class at all. L3 throws: whole entries and per-transaction
/// detail have no builder.
/// </summary>
public sealed class AiContextBuilder
{
    public const int MaxTitles = 150;
    public const int MaxSnippets = 8;
    public const int MaxSnippetChars = 300;

    private readonly ILocalReportService _reports;

    public AiContextBuilder(ILocalReportService? reports = null)
    {
        _reports = reports ?? new LocalReportService();
    }

    public AiSendPreview BuildChatPreview(
        AiPrivacyLevel level,
        DateOnly today,
        IReadOnlyList<DiaryEntry> entries,
        AccountingSnapshot? snapshot,
        IReadOnlyList<AiSnippetHit> snippetHits,
        Func<Guid, string> accountingCategoryName,
        IReadOnlyDictionary<Guid, string> diaryCategoryNames)
    {
        if (level == AiPrivacyLevel.L3Raw)
        {
            throw new AiPrivacyLevelForbiddenException(level);
        }

        var live = entries
            .Where(e => e.DeletedAt is null && !e.DecryptionFailed)
            .OrderByDescending(e => e.DiaryDate)
            .ThenByDescending(e => e.CreatedAt)
            .ToList();
        var report = _reports.Build(
            LocalReportKind.Year, today.Year, today.Month, live, snapshot);

        var text = new StringBuilder();
        var tools = new List<string> { "accounting_stats", "diary_stats" };
        text.AppendLine($"[本地统计 · {today.Year} 年 · 金额已由本地算好，不要自行计算]");
        text.AppendLine(
            $"总收入 ¥{AccountingAmount.Format(report.IncomeMinor)}，"
            + $"总支出 ¥{AccountingAmount.Format(report.ExpenseMinor)}，"
            + $"结余 ¥{AccountingAmount.Format(report.NetMinor)}，"
            + $"记账 {report.TransactionCount} 笔。");
        foreach (var point in report.MonthlyTrend)
        {
            if (point.TransactionCount > 0)
            {
                text.AppendLine(
                    $"{point.Month}：支出 ¥{AccountingAmount.Format(point.ExpenseMinor)}，"
                    + $"收入 ¥{AccountingAmount.Format(point.IncomeMinor)}，"
                    + $"{point.TransactionCount} 笔。");
            }
        }

        foreach (var total in report.CategoryRanking.Take(12))
        {
            text.AppendLine(
                $"支出分类 {accountingCategoryName(total.CategoryId)}："
                + $"¥{AccountingAmount.Format(total.ExpenseMinor)}（{total.TransactionCount} 笔）。");
        }

        text.AppendLine(
            $"日记 {report.DiaryEntryCount} 篇，{report.DiaryWordCount} 字，"
            + $"活跃 {report.DiaryActiveDays} 天。");
        foreach (var mood in report.MoodDistribution.Take(10))
        {
            text.AppendLine($"心情 {mood.Mood}：{mood.Count} 篇。");
        }

        var sources = new List<AiSource>();
        var titleCount = 0;
        if (level >= AiPrivacyLevel.L1Titles)
        {
            tools.Add("diary_titles");
            var yearStart = new DateOnly(today.Year, 1, 1);
            var titled = live
                .Where(e => e.DiaryDate >= yearStart)
                .Take(MaxTitles)
                .ToList();
            titleCount = titled.Count;
            text.AppendLine($"[今年日记标题 · {titled.Count} 篇]");
            foreach (var entry in titled)
            {
                var category = entry.CategoryId is { } id
                    && diaryCategoryNames.TryGetValue(id, out var name)
                        ? $" · {name}"
                        : string.Empty;
                var mood = string.IsNullOrWhiteSpace(entry.Mood)
                    ? string.Empty
                    : $" · 心情 {entry.Mood}";
                text.AppendLine(
                    $"{entry.DiaryDate:yyyy-MM-dd} {DisplayTitle(entry.Title)}{category}{mood}");
                if (sources.Count < 20)
                {
                    sources.Add(new AiSource(
                        entry.Id, entry.DiaryDate, DisplayTitle(entry.Title)));
                }
            }
        }

        var snippetCount = 0;
        if (level >= AiPrivacyLevel.L2Snippets)
        {
            tools.Add("search_diary");
            var hits = snippetHits.Take(MaxSnippets).ToList();
            // Generic questions ("今年我做了什么") yield no usable FTS
            // keyword, so retrieval legitimately returns nothing. At
            // L2 the user previews and confirms the exact payload
            // before sending, so fall back to the most recent entries'
            // snippets instead of sending an empty snippet block.
            var fallback = hits.Count == 0;
            if (fallback)
            {
                hits = live
                    .Where(e => !string.IsNullOrWhiteSpace(e.Content))
                    .Take(MaxSnippets)
                    .Select(e => new AiSnippetHit(
                        e.Id, e.DiaryDate, DisplayTitle(e.Title),
                        PlainText(e.Content)))
                    .ToList();
            }

            snippetCount = hits.Count;
            text.AppendLine(fallback
                ? $"[最近日记片段 · {hits.Count} 条 · 已截断]"
                : $"[本地检索命中的日记片段 · {hits.Count} 条 · 已截断]");
            foreach (var hit in hits)
            {
                text.AppendLine(
                    $"{hit.Date:yyyy-MM-dd} {DisplayTitle(hit.Title)}：{Truncate(hit.Snippet, MaxSnippetChars)}");
            }

            // Cited sources at L2 are the retrieved entries first.
            sources = hits
                .Select(h => new AiSource(h.EntryId, h.Date, DisplayTitle(h.Title)))
                .Concat(sources)
                .GroupBy(s => s.EntryId)
                .Select(g => g.First())
                .Take(20)
                .ToList();
        }

        return new AiSendPreview(
            level,
            text.ToString().TrimEnd(),
            sources,
            tools,
            titleCount,
            snippetCount,
            report.TransactionCount);
    }

    /// <summary>
    /// Executes one model-requested read-only tool locally and
    /// returns the exact text that would be sent back. The caller
    /// shows it in the approval preview first; nothing here sends.
    /// Unknown tools return an error text the model can read.
    /// </summary>
    public AiToolResult ExecuteTool(
        string toolName,
        int year,
        DateOnly today,
        IReadOnlyList<DiaryEntry> entries,
        AccountingSnapshot? snapshot,
        IReadOnlyList<AiSnippetHit> snippetHits,
        Func<Guid, string> accountingCategoryName,
        IReadOnlyDictionary<Guid, string> diaryCategoryNames)
    {
        var live = entries
            .Where(e => e.DeletedAt is null && !e.DecryptionFailed)
            .OrderByDescending(e => e.DiaryDate)
            .ThenByDescending(e => e.CreatedAt)
            .ToList();
        var report = _reports.Build(
            LocalReportKind.Year, year, today.Month, live, snapshot);
        switch (toolName)
        {
            case "accounting_stats":
            {
                var text = new StringBuilder();
                text.AppendLine($"[本地统计 · {year} 年记账 · 金额已由本地算好，不要自行计算]");
                AppendAccounting(text, report, accountingCategoryName);
                return new AiToolResult(toolName, AiPrivacyLevel.L0Aggregate,
                    text.ToString().TrimEnd(), [], 0, 0, report.TransactionCount);
            }
            case "diary_stats":
            {
                var text = new StringBuilder();
                text.AppendLine($"[本地统计 · {year} 年日记]");
                AppendDiaryStats(text, report);
                return new AiToolResult(toolName, AiPrivacyLevel.L0Aggregate,
                    text.ToString().TrimEnd(), [], report.DiaryEntryCount, 0, 0);
            }
            case "diary_titles":
            {
                var (text, sources, count) = TitlesSection(
                    live, year, diaryCategoryNames);
                return new AiToolResult(toolName, AiPrivacyLevel.L1Titles,
                    text, sources, count, 0, 0);
            }
            case "search_diary":
            {
                var (text, sources, count) = SnippetsSection(live, snippetHits);
                return new AiToolResult(toolName, AiPrivacyLevel.L2Snippets,
                    text, sources, 0, count, 0);
            }
            default:
                return new AiToolResult(toolName, AiPrivacyLevel.L0Aggregate,
                    $"[未知工具 {toolName}，未执行]", [], 0, 0, 0);
        }
    }

    private static void AppendAccounting(
        StringBuilder text, LocalReport report,
        Func<Guid, string> accountingCategoryName)
    {
        text.AppendLine(
            $"总收入 ¥{AccountingAmount.Format(report.IncomeMinor)}，"
            + $"总支出 ¥{AccountingAmount.Format(report.ExpenseMinor)}，"
            + $"结余 ¥{AccountingAmount.Format(report.NetMinor)}，"
            + $"记账 {report.TransactionCount} 笔。");
        foreach (var point in report.MonthlyTrend)
        {
            if (point.TransactionCount > 0)
            {
                text.AppendLine(
                    $"{point.Month}：支出 ¥{AccountingAmount.Format(point.ExpenseMinor)}，"
                    + $"收入 ¥{AccountingAmount.Format(point.IncomeMinor)}，"
                    + $"{point.TransactionCount} 笔。");
            }
        }

        foreach (var total in report.CategoryRanking.Take(12))
        {
            text.AppendLine(
                $"支出分类 {accountingCategoryName(total.CategoryId)}："
                + $"¥{AccountingAmount.Format(total.ExpenseMinor)}（{total.TransactionCount} 笔）。");
        }
    }

    private static void AppendDiaryStats(StringBuilder text, LocalReport report)
    {
        text.AppendLine(
            $"日记 {report.DiaryEntryCount} 篇，{report.DiaryWordCount} 字，"
            + $"活跃 {report.DiaryActiveDays} 天。");
        foreach (var mood in report.MoodDistribution.Take(10))
        {
            text.AppendLine($"心情 {mood.Mood}：{mood.Count} 篇。");
        }
    }

    private static (string Text, List<AiSource> Sources, int Count) TitlesSection(
        List<DiaryEntry> live, int year,
        IReadOnlyDictionary<Guid, string> diaryCategoryNames)
    {
        var text = new StringBuilder();
        var sources = new List<AiSource>();
        var yearStart = new DateOnly(year, 1, 1);
        var yearEnd = new DateOnly(year, 12, 31);
        var titled = live
            .Where(e => e.DiaryDate >= yearStart && e.DiaryDate <= yearEnd)
            .Take(MaxTitles)
            .ToList();
        text.AppendLine($"[{year} 年日记标题 · {titled.Count} 篇]");
        foreach (var entry in titled)
        {
            var category = entry.CategoryId is { } id
                && diaryCategoryNames.TryGetValue(id, out var name)
                    ? $" · {name}"
                    : string.Empty;
            var mood = string.IsNullOrWhiteSpace(entry.Mood)
                ? string.Empty
                : $" · 心情 {entry.Mood}";
            text.AppendLine(
                $"{entry.DiaryDate:yyyy-MM-dd} {DisplayTitle(entry.Title)}{category}{mood}");
            if (sources.Count < 20)
            {
                sources.Add(new AiSource(
                    entry.Id, entry.DiaryDate, DisplayTitle(entry.Title)));
            }
        }

        return (text.ToString().TrimEnd(), sources, titled.Count);
    }

    private static (string Text, List<AiSource> Sources, int Count) SnippetsSection(
        List<DiaryEntry> live, IReadOnlyList<AiSnippetHit> snippetHits)
    {
        var text = new StringBuilder();
        var hits = snippetHits.Take(MaxSnippets).ToList();
        // Generic questions yield no usable FTS keyword; fall back
        // to the most recent entries' snippets. The approval
        // preview shows the exact payload either way.
        var fallback = hits.Count == 0;
        if (fallback)
        {
            hits = live
                .Where(e => !string.IsNullOrWhiteSpace(e.Content))
                .Take(MaxSnippets)
                .Select(e => new AiSnippetHit(
                    e.Id, e.DiaryDate, DisplayTitle(e.Title),
                    PlainText(e.Content)))
                .ToList();
        }

        text.AppendLine(fallback
            ? $"[最近日记片段 · {hits.Count} 条 · 已截断]"
            : $"[本地检索命中的日记片段 · {hits.Count} 条 · 已截断]");
        foreach (var hit in hits)
        {
            text.AppendLine(
                $"{hit.Date:yyyy-MM-dd} {DisplayTitle(hit.Title)}：{Truncate(hit.Snippet, MaxSnippetChars)}");
        }

        var sources = hits
            .Select(h => new AiSource(h.EntryId, h.Date, DisplayTitle(h.Title)))
            .ToList();
        return (text.ToString().TrimEnd(), sources, hits.Count);
    }

    internal static string DisplayTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "（无标题）" : title.Trim();

    internal static string PlainText(string content)
    {
        // Snippets for the model: strip the common Markdown/HTML
        // decoration so truncation spends characters on words.
        var text = content;
        if (text.Contains('<'))
        {
            var builder = new StringBuilder(text.Length);
            var inTag = false;
            foreach (var ch in text)
            {
                if (ch == '<') inTag = true;
                else if (ch == '>') inTag = false;
                else if (!inTag) builder.Append(ch);
            }

            text = WebUtility.HtmlDecode(builder.ToString());
        }

        return text.Replace("#", " ").Replace("*", " ").Replace("`", " ");
    }

    internal static string Truncate(string text, int maxChars)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= maxChars ? flat : flat[..maxChars] + "…";
    }
}
