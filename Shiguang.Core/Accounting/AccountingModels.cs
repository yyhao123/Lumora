using System.Text.Json.Serialization;

namespace Shiguang.Core.Accounting;

/// <summary>
/// Accounting module (记账 MVP, 立项方案 2026-12-17, user-approved
/// recommendations). One envelope table holds every entity kind;
/// the payload is encrypted whole (amount/category/account/
/// merchant/date together are the consumption profile, so metadata
/// IS the content — stronger than the diary body-only口径).
/// Amounts are integer minor units (分) end to end; no float or
/// decimal ever reaches storage. The model reserves multi-ledger /
/// multi-currency / two-level categories from day one; the MVP UI
/// exposes a single ledger, a single currency and one category
/// level only.
/// </summary>
public enum AccountingRecordKind
{
    Ledger = 0,
    Account = 1,
    Category = 2,
    Transaction = 3,
    Budget = 4,

    /// <summary>Conflict-inbox copy. Never counted in statistics or balances.</summary>
    Conflict = 5,

    /// <summary>
    /// Savings goal (存钱目标, 2026-12-24): an independent jar that
    /// only tracks progress — depositing never deducts an account
    /// and never counts into total assets (user ruling), so the
    /// money it earmarks is not double-counted.
    /// </summary>
    SavingsGoal = 6,

    /// <summary>Asset bucket for the wealth overview （现金/银行存款/基金/股票/其他/自定义）.</summary>
    AssetCategory = 7,

    /// <summary>
    /// One dated balance point for an asset bucket (manual update
    /// history; drives 本月变化 and the 6-month trend). Deterministic
    /// id per bucket+day so same-day updates converge across devices.
    /// </summary>
    AssetBalance = 8,

    /// <summary>
    /// One savings-goal deposit/withdraw/adjustment entry
    /// (存取记录, 2026-12-24). Payload carries GoalId, signed actual
    /// delta and OccurredOn; SemanticCode is deposit / withdraw /
    /// opening / adjustment / reconcile. Separate records merge
    /// per-entry on sync; an old client preserves the unknown
    /// numeric kind + cipher untouched.
    /// </summary>
    SavingsGoalEntry = 9,
}

public enum AccountingTxType
{
    Expense = 0,
    Income = 1,

    /// <summary>One record, two accounts; never counted as income or expense.</summary>
    Transfer = 2,
}

public enum AccountingCategoryKind
{
    Expense = 0,
    Income = 1,
}

public enum AccountingConflictState
{
    Unresolved = 0,
    ResolvedKeepWinner = 1,
    ResolvedKeepLoser = 2,
}

/// <summary>
/// The decrypted payload of one accounting record — a union DTO:
/// fields irrelevant to a kind stay at their defaults inside the
/// ciphertext, which costs nothing (the whole payload is opaque
/// outside the unlocked session) and keeps one STJ source-gen
/// shape for every kind, sync shards included.
/// </summary>
public sealed class AccountingPayloadDto
{
    /// <summary>Display name. Empty for seeded rows — the UI localizes by <see cref="SemanticCode"/> until renamed.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Controlled vocabulary code (food/transport/…/cash/default_ledger); AI-facing, stable across renames.</summary>
    public string SemanticCode { get; set; } = string.Empty;

    public Guid LedgerId { get; set; }

    /// <summary>ISO 4217 code; MVP UI is single-currency, the field is the reservation.</summary>
    public string Currency { get; set; } = "CNY";

    /// <summary>ISO 4217 minor-unit exponent (CNY/USD = 2).</summary>
    public int CurrencyExponent { get; set; } = 2;

    // Category
    public AccountingCategoryKind CategoryKind { get; set; }
    public Guid? ParentCategoryId { get; set; }
    public int SortOrder { get; set; }

    // Account
    public long InitialBalanceMinor { get; set; }

    // Transaction
    public AccountingTxType TxType { get; set; }

    /// <summary>
    /// Integer minor units, positive for ordinary rows. A refund is
    /// a negative expense linked via <see cref="RefundOfId"/> so
    /// category/month totals net automatically.
    /// </summary>
    public long AmountMinor { get; set; }

    public Guid CategoryId { get; set; }
    public Guid AccountId { get; set; }
    public Guid? ToAccountId { get; set; }

    /// <summary>Local calendar date (yyyy-MM-dd) — the ONLY statistics attribution key.</summary>
    public string OccurredOn { get; set; } = string.Empty;

    public string Note { get; set; } = string.Empty;
    public string Merchant { get; set; } = string.Empty;
    public Guid? RefundOfId { get; set; }

    /// <summary>Recycle-bin stamp (transactions): excluded from statistics, purged after 30 days.</summary>
    public DateTimeOffset? RecycledAt { get; set; }

    // Budget (monthly total; category budgets are P2)
    public string BudgetMonth { get; set; } = string.Empty;
    public long BudgetAmountMinor { get; set; }

    // Savings goal (independent jar; never deducts an account)
    public long TargetAmountMinor { get; set; }
    public long SavedAmountMinor { get; set; }
    public long MonthlyAmountMinor { get; set; }

    /// <summary>Optional reference link to an asset bucket; display only, never double-counted.</summary>
    public Guid? LinkedAssetCategoryId { get; set; }

    /// <summary>Archive stamp: archived goals leave the active list/home card; restore clears it.</summary>
    public DateTimeOffset? ArchivedAt { get; set; }

    // Savings-goal entry (存取记录; AmountMinor is NOT reused so a
    // goal entry can never be mistaken for a transaction amount)
    public Guid GoalId { get; set; }

    /// <summary>Signed actual change applied to the jar (withdrawals clamp at zero first).</summary>
    public long GoalEntryDeltaMinor { get; set; }

    /// <summary>Jar saved total right after this entry, as recorded on the writing device.</summary>
    public long GoalBalanceAfterMinor { get; set; }

    // Asset bucket + balance history
    public long BalanceMinor { get; set; }
    public DateTimeOffset? BalanceUpdatedAt { get; set; }
    public Guid AssetCategoryId { get; set; }

    // Conflict inbox
    public Guid ConflictEntryId { get; set; }
    public string ConflictWinnerVersionId { get; set; } = string.Empty;
    public AccountingEnvelopeDto? ConflictLoser { get; set; }
    public AccountingConflictState ConflictState { get; set; }
    public bool ConflictDeleteVsEdit { get; set; }

    public AccountingPayloadDto Clone() => new()
    {
        Name = Name,
        SemanticCode = SemanticCode,
        LedgerId = LedgerId,
        Currency = Currency,
        CurrencyExponent = CurrencyExponent,
        CategoryKind = CategoryKind,
        ParentCategoryId = ParentCategoryId,
        SortOrder = SortOrder,
        InitialBalanceMinor = InitialBalanceMinor,
        TxType = TxType,
        AmountMinor = AmountMinor,
        CategoryId = CategoryId,
        AccountId = AccountId,
        ToAccountId = ToAccountId,
        OccurredOn = OccurredOn,
        Note = Note,
        Merchant = Merchant,
        RefundOfId = RefundOfId,
        RecycledAt = RecycledAt,
        BudgetMonth = BudgetMonth,
        BudgetAmountMinor = BudgetAmountMinor,
        TargetAmountMinor = TargetAmountMinor,
        SavedAmountMinor = SavedAmountMinor,
        MonthlyAmountMinor = MonthlyAmountMinor,
        LinkedAssetCategoryId = LinkedAssetCategoryId,
        ArchivedAt = ArchivedAt,
        GoalId = GoalId,
        GoalEntryDeltaMinor = GoalEntryDeltaMinor,
        GoalBalanceAfterMinor = GoalBalanceAfterMinor,
        BalanceMinor = BalanceMinor,
        BalanceUpdatedAt = BalanceUpdatedAt,
        AssetCategoryId = AssetCategoryId,
        ConflictEntryId = ConflictEntryId,
        ConflictWinnerVersionId = ConflictWinnerVersionId,
        ConflictLoser = ConflictLoser?.Clone(),
        ConflictState = ConflictState,
        ConflictDeleteVsEdit = ConflictDeleteVsEdit,
    };
}

/// <summary>
/// The stored / synced envelope: plaintext sync bookkeeping plus
/// the whole-payload ciphertext. The server (and the local DB file
/// at rest) sees only id/kind/version/clock/device/tombstone and
/// ciphertext size — never an amount, category or date.
/// Ancestry (parent + ancestors) distinguishes a sequential edit
/// (fast-forward) from a concurrent edit (conflict inbox), the
/// vault-sync档 semantics; wall-clock time never adjudicates.
/// </summary>
public sealed class AccountingEnvelopeDto
{
    public Guid Id { get; set; }
    public AccountingRecordKind Kind { get; set; }
    public string VersionId { get; set; } = string.Empty;
    public string? ParentVersionId { get; set; }
    public List<string> Ancestors { get; set; } = [];
    public long LogicalClock { get; set; }
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Tombstone. Retained forever (no GC) so a late device cannot resurrect the row.</summary>
    public bool Deleted { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Base64 AES-256-GCM envelope of the payload JSON (empty-object payload for tombstones).</summary>
    public string Cipher { get; set; } = string.Empty;

    public AccountingEnvelopeDto Clone() => new()
    {
        Id = Id,
        Kind = Kind,
        VersionId = VersionId,
        ParentVersionId = ParentVersionId,
        Ancestors = [.. Ancestors],
        LogicalClock = LogicalClock,
        DeviceId = DeviceId,
        Deleted = Deleted,
        UpdatedAt = UpdatedAt,
        Cipher = Cipher,
    };

    public bool DescendsFrom(AccountingEnvelopeDto other) =>
        VersionId == other.VersionId || Ancestors.Contains(other.VersionId);
}

/// <summary>One decrypted record as the service/UI/analytics layers see it.</summary>
public sealed record AccountingRecord(
    AccountingEnvelopeDto Envelope,
    AccountingPayloadDto Payload)
{
    public Guid Id => Envelope.Id;
    public AccountingRecordKind Kind => Envelope.Kind;
    public bool IsLiveTransaction =>
        Kind == AccountingRecordKind.Transaction
        && !Envelope.Deleted
        && Payload.RecycledAt is null;
}

/// <summary>Everything decrypted in one load; queries run in memory (万级百毫秒).</summary>
public sealed class AccountingSnapshot
{
    public required IReadOnlyList<AccountingRecord> Records { get; init; }

    /// <summary>
    /// Envelopes skipped because they would not decrypt/authenticate
    /// (foreign key, tampered header, pre-AAD 1.0.43 ciphertext).
    /// One bad row must never brick the whole ledger; the count is
    /// surfaced so the skip is visible, not silent.
    /// </summary>
    public int UndecryptableCount { get; init; }

    public IReadOnlyList<AccountingRecord> Ledgers => Live(AccountingRecordKind.Ledger);
    public IReadOnlyList<AccountingRecord> Accounts => Live(AccountingRecordKind.Account);

    public IReadOnlyList<AccountingRecord> Categories =>
        Live(AccountingRecordKind.Category)
            .OrderBy(c => c.Payload.CategoryKind)
            .ThenBy(c => c.Payload.SortOrder)
            .ToList();

    public IReadOnlyList<AccountingRecord> Transactions =>
        Records.Where(r => r.IsLiveTransaction).ToList();

    public IReadOnlyList<AccountingRecord> RecycledTransactions =>
        Records.Where(r => r.Kind == AccountingRecordKind.Transaction
                           && !r.Envelope.Deleted
                           && r.Payload.RecycledAt is not null)
            .OrderByDescending(r => r.Payload.RecycledAt)
            .ToList();

    public IReadOnlyList<AccountingRecord> Budgets => Live(AccountingRecordKind.Budget);

    public IReadOnlyList<AccountingRecord> SavingsGoals =>
        Live(AccountingRecordKind.SavingsGoal)
            .OrderBy(g => g.Payload.SortOrder)
            .ThenBy(g => g.Envelope.LogicalClock)
            .ToList();

    /// <summary>Goal deposit/withdraw history, newest first (date, then logical clock).</summary>
    public IReadOnlyList<AccountingRecord> SavingsGoalEntries =>
        Live(AccountingRecordKind.SavingsGoalEntry)
            .OrderByDescending(e => e.Payload.OccurredOn, StringComparer.Ordinal)
            .ThenByDescending(e => e.Envelope.LogicalClock)
            .ToList();

    public IReadOnlyList<AccountingRecord> SavingsGoalEntriesFor(Guid goalId) =>
        SavingsGoalEntries.Where(e => e.Payload.GoalId == goalId).ToList();

    public IReadOnlyList<AccountingRecord> AssetCategories =>
        Live(AccountingRecordKind.AssetCategory)
            .OrderBy(c => c.Payload.SortOrder)
            .ThenBy(c => c.Envelope.LogicalClock)
            .ToList();

    public IReadOnlyList<AccountingRecord> AssetBalances =>
        Live(AccountingRecordKind.AssetBalance)
            .OrderBy(b => b.Payload.OccurredOn, StringComparer.Ordinal)
            .ThenBy(b => b.Envelope.LogicalClock)
            .ToList();

    public IReadOnlyList<AccountingRecord> Conflicts =>
        Records.Where(r => r.Kind == AccountingRecordKind.Conflict && !r.Envelope.Deleted)
            .OrderByDescending(r => r.Envelope.LogicalClock)
            .ToList();

    public IReadOnlyList<AccountingRecord> UnresolvedConflicts =>
        Conflicts.Where(c => c.Payload.ConflictState == AccountingConflictState.Unresolved).ToList();

    public AccountingRecord? DefaultLedger => Ledgers.FirstOrDefault();

    public AccountingRecord? Find(Guid id) =>
        Records.FirstOrDefault(r => r.Id == id && !r.Envelope.Deleted);

    private List<AccountingRecord> Live(AccountingRecordKind kind) =>
        Records.Where(r => r.Kind == kind && !r.Envelope.Deleted).ToList();
}

/// <summary>Source-generated JSON for every accounting DTO (trimming / IL2026 rule).</summary>
[JsonSerializable(typeof(AccountingPayloadDto))]
[JsonSerializable(typeof(AccountingEnvelopeDto))]
[JsonSerializable(typeof(List<AccountingEnvelopeDto>))]
[JsonSerializable(typeof(AccountingManifestDto))]
[JsonSerializable(typeof(AccountingMirrorDto))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public sealed partial class AccountingJsonContext : JsonSerializerContext;
