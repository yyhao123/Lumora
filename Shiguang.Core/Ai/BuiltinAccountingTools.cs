using System.Globalization;
using System.Text.Json;
using Shiguang.Core.Accounting;

namespace Shiguang.Core.Ai;

/// <summary>One direct-posted accounting row, for the chat receipt.</summary>
public sealed record AccountingAddReceipt(
    Guid TransactionId,
    bool IsIncome,
    long AmountMinor,
    string CategoryName,
    string AccountName,
    string OccurredOn,
    string Note);

/// <summary>
/// 记账直入 (user ruling 2026-12-26): the built-in AI posts a
/// transaction directly, no preview-confirm card — it is not real
/// payment, and a wrong row is deleted by the user in the
/// accounting page. The chat shows a receipt （金额/分类/账户） and
/// the row is an ordinary transaction (syncs, counts, recycles
/// like any other). Category/account names resolve against the
/// user's live rows first, then the seeded semantic codes; an
/// unknown category falls back to 其他支出/其他收入 and the receipt
/// says so by showing the actual category used.
/// </summary>
public sealed class BuiltinAccountingTools(AccountingService accounting)
{
    // Seeded category display names (zh) -> semantic code. The model
    // is told these names in the tool description; user-renamed or
    // custom categories match by their live Name instead.
    private static readonly Dictionary<string, string> CategoryCodes = new()
    {
        ["餐饮"] = "food",
        ["交通"] = "transport",
        ["购物"] = "shopping",
        ["住房"] = "housing",
        ["娱乐"] = "entertainment",
        ["医疗"] = "health",
        ["教育"] = "education",
        ["其他支出"] = "other_expense",
        ["工资"] = "salary",
        ["奖金"] = "bonus",
        ["投资"] = "investment",
        ["其他收入"] = "other_income",
    };

    private static readonly Dictionary<string, string> CategoryNames =
        CategoryCodes.ToDictionary(pair => pair.Value, pair => pair.Key);

    public async Task<(AccountingAddReceipt? Receipt, string? ErrorText)> AddAsync(
        string? argumentsJson, CancellationToken cancellationToken = default)
    {
        decimal amount;
        string type;
        string category;
        string? account;
        string note;
        string? date;
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            var root = doc.RootElement;
            amount = root.TryGetProperty("amount", out var amountEl)
                     && amountEl.ValueKind == JsonValueKind.Number
                     && amountEl.TryGetDecimal(out var parsed)
                ? parsed
                : 0m;
            string? Text(string name) =>
                root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            type = (Text("type") ?? string.Empty).Trim().ToLowerInvariant();
            category = (Text("category") ?? string.Empty).Trim();
            account = Text("account")?.Trim();
            note = (Text("note") ?? string.Empty).Trim();
            date = Text("date")?.Trim();
        }
        catch (JsonException)
        {
            return (null, "[工具结果] VALIDATION_ERROR：记账参数不是合法 JSON。");
        }

        var isIncome = type is "income" or "收入";
        if (!isIncome && type is not ("expense" or "支出"))
        {
            return (null, "[工具结果] VALIDATION_ERROR：type 必须是 expense 或 income。");
        }

        if (amount <= 0 || amount > 10_000_000m)
        {
            return (null, "[工具结果] VALIDATION_ERROR：金额必须大于 0。");
        }

        var occurredOn = DateOnly.FromDateTime(DateTime.Now);
        if (!string.IsNullOrEmpty(date)
            && !DateOnly.TryParseExact(
                date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out occurredOn))
        {
            return (null, "[工具结果] VALIDATION_ERROR：date 格式应为 yyyy-MM-dd。");
        }

        var snapshot = await accounting.LoadAsync(cancellationToken)
            .ConfigureAwait(false);
        var kind = isIncome
            ? AccountingCategoryKind.Income
            : AccountingCategoryKind.Expense;
        var categories = snapshot.Categories
            .Where(c => c.Payload.CategoryKind == kind)
            .ToList();
        var categoryRecord =
            categories.FirstOrDefault(c =>
                string.Equals(c.Payload.Name, category, StringComparison.OrdinalIgnoreCase))
            ?? (CategoryCodes.TryGetValue(category, out var code)
                ? categories.FirstOrDefault(c => c.Payload.SemanticCode == code)
                : null)
            ?? categories.FirstOrDefault(c =>
                string.Equals(c.Payload.SemanticCode, category, StringComparison.OrdinalIgnoreCase))
            ?? categories.FirstOrDefault(c => c.Payload.SemanticCode
                == (isIncome ? "other_income" : "other_expense"))
            ?? categories.FirstOrDefault();
        if (categoryRecord is null)
        {
            return (null, "[工具结果] VALIDATION_ERROR：没有可用分类，请先在记账页建分类。");
        }

        var accounts = snapshot.Accounts;
        var accountRecord = string.IsNullOrEmpty(account)
            ? null
            : accounts.FirstOrDefault(a =>
                  string.Equals(a.Payload.Name, account, StringComparison.OrdinalIgnoreCase))
              ?? accounts.FirstOrDefault(a =>
                  string.Equals(a.Payload.SemanticCode, account, StringComparison.OrdinalIgnoreCase))
              ?? (account == "现金"
                  ? accounts.FirstOrDefault(a => a.Payload.SemanticCode == "cash")
                  : null);
        if (accountRecord is null)
        {
            var lastId = await accounting.GetLastAccountIdAsync(cancellationToken)
                .ConfigureAwait(false);
            accountRecord = accounts.FirstOrDefault(a => a.Id == lastId)
                            ?? accounts.FirstOrDefault();
        }

        if (accountRecord is null)
        {
            return (null, "[工具结果] VALIDATION_ERROR：没有可用账户，请先在记账页建账户。");
        }

        var ledger = snapshot.Ledgers.FirstOrDefault();
        var amountMinor = (long)Math.Round(
            amount * 100m, MidpointRounding.AwayFromZero);
        if (amountMinor <= 0)
        {
            return (null, "[工具结果] VALIDATION_ERROR：金额太小。");
        }

        var saved = await accounting.SaveAsync(
            AccountingRecordKind.Transaction, null,
            new AccountingPayloadDto
            {
                LedgerId = ledger?.Id ?? AccountingService.DefaultLedgerId,
                TxType = isIncome
                    ? AccountingTxType.Income
                    : AccountingTxType.Expense,
                AmountMinor = amountMinor,
                CategoryId = categoryRecord.Id,
                AccountId = accountRecord.Id,
                OccurredOn = occurredOn.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Note = note,
            }, cancellationToken).ConfigureAwait(false);

        return (new AccountingAddReceipt(
            saved.Id, isIncome, amountMinor,
            DisplayName(categoryRecord), DisplayName(accountRecord),
            occurredOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            note), null);
    }

    private static string DisplayName(AccountingRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Payload.Name))
        {
            return record.Payload.Name;
        }

        if (CategoryNames.TryGetValue(record.Payload.SemanticCode, out var name))
        {
            return name;
        }

        return record.Payload.SemanticCode == "cash"
            ? "现金"
            : record.Payload.SemanticCode;
    }
}
