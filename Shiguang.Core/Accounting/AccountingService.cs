using System.Text;
using System.Text.Json;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Accounting;

/// <summary>Raw envelope persistence (SQLite in production). No plaintext ever crosses this boundary.</summary>
public interface IAccountingStore
{
    Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken cancellationToken = default);
    Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken cancellationToken = default);
    Task<string?> GetKvAsync(string key, CancellationToken cancellationToken = default);
    Task SetKvAsync(string key, string value, CancellationToken cancellationToken = default);
}

public static class AccountingKvKeys
{
    public const string DeviceId = "accounting.deviceId";
    public const string SyncEnabled = "accounting.sync.enabled";
    public const string SyncPublishHashPrefix = "accounting.sync.publishHash.";
    public const string SyncAckEtagPrefix = "accounting.sync.ackEtag.";
    public const string HideAmounts = "accounting.hideAmounts";
    public const string LastCategoryId = "accounting.lastCategoryId";
    public const string LastAccountId = "accounting.lastAccountId";
}

/// <summary>
/// The accounting domain service. Every operation requires the
/// unlocked diary session — locked means zero amounts anywhere,
/// including the quick-entry sheet (快记先解锁） and the profile
/// tile subtitle. Writes mint a new version descending from the
/// current one so sync can tell sequential edits from concurrent
/// ones; deletes of transactions go to the 30-day recycle bin
/// first, and only the purge (or deleting a category/account/
/// budget) writes a tombstone.
/// </summary>
public sealed class AccountingService
{
    public static readonly TimeSpan RecycleRetention = TimeSpan.FromDays(30);

    private readonly IAccountingStore _store;
    private readonly IDiaryEncryptionSession _session;
    private readonly Func<DateTimeOffset> _clock;
    private string? _deviceId;

    public AccountingService(
        IAccountingStore store,
        IDiaryEncryptionSession session,
        Func<DateTimeOffset>? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _clock = clock ?? (() => DateTimeOffset.Now);
    }

    public bool IsUnlocked => _session.IsUnlocked;

    public IAccountingStore Store => _store;

    public async Task<string> DeviceIdAsync(CancellationToken cancellationToken = default)
    {
        if (_deviceId is not null)
        {
            return _deviceId;
        }

        var existing = await _store.GetKvAsync(AccountingKvKeys.DeviceId, cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(existing))
        {
            existing = Guid.NewGuid().ToString("N");
            await _store.SetKvAsync(AccountingKvKeys.DeviceId, existing, cancellationToken)
                .ConfigureAwait(false);
        }

        _deviceId = existing;
        return existing;
    }

    /// <summary>Decrypt-everything load; seeds on first use and purges expired recycle rows.</summary>
    public async Task<AccountingSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        var envelopes = await _store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        var records = envelopes.Select(Decrypt).ToList();

        var now = _clock();
        var expired = records.Where(r =>
            r.Kind == AccountingRecordKind.Transaction
            && !r.Envelope.Deleted
            && r.Payload.RecycledAt is { } recycledAt
            && now - recycledAt >= RecycleRetention).ToList();
        foreach (var record in expired)
        {
            var tombstone = await NextVersionAsync(
                record.Envelope, new AccountingPayloadDto(), deleted: true, cancellationToken)
                .ConfigureAwait(false);
            records[records.IndexOf(record)] = new AccountingRecord(tombstone, new AccountingPayloadDto());
        }

        return new AccountingSnapshot { Records = records };
    }

    public async Task<AccountingRecord> SaveAsync(
        AccountingRecordKind kind,
        Guid? id,
        AccountingPayloadDto payload,
        CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        ArgumentNullException.ThrowIfNull(payload);
        Validate(kind, payload);

        var recordId = id ?? Guid.NewGuid();
        var existing = await FindEnvelopeAsync(recordId, cancellationToken).ConfigureAwait(false);
        var envelope = await NextVersionAsync(existing, payload, deleted: false, cancellationToken, recordId, kind)
            .ConfigureAwait(false);
        return new AccountingRecord(envelope, payload.Clone());
    }

    /// <summary>Transaction delete = recycle bin (undoable, 30 days). No confirmation dialog.</summary>
    public async Task RecycleTransactionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var record = snapshot.Find(id)
            ?? throw new InvalidOperationException("Transaction not found.");
        var payload = record.Payload.Clone();
        payload.RecycledAt = _clock();
        await SaveAsync(AccountingRecordKind.Transaction, id, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RestoreTransactionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var record = snapshot.Records.FirstOrDefault(r => r.Id == id && !r.Envelope.Deleted)
            ?? throw new InvalidOperationException("Transaction not found.");
        var payload = record.Payload.Clone();
        payload.RecycledAt = null;
        await SaveAsync(AccountingRecordKind.Transaction, id, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Permanent delete: tombstone, retained forever for sync.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        var existing = await FindEnvelopeAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.Deleted)
        {
            return;
        }

        await NextVersionAsync(existing, new AccountingPayloadDto(), deleted: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Monthly total budget; deterministic id per ledger+month so two devices converge.</summary>
    public async Task SetBudgetAsync(
        Guid ledgerId, string month, long amountMinor, CancellationToken cancellationToken = default)
    {
        var id = AccountingDeterministicId.For($"budget:{ledgerId}:{month}");
        if (amountMinor <= 0)
        {
            await DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SaveAsync(
            AccountingRecordKind.Budget,
            id,
            new AccountingPayloadDto
            {
                LedgerId = ledgerId,
                BudgetMonth = month,
                BudgetAmountMinor = amountMinor,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a conflict-inbox copy. Keep-loser writes a new
    /// version of the entry descending from BOTH sides, so every
    /// device fast-forwards to it and the conflict auto-clears.
    /// </summary>
    public async Task ResolveConflictAsync(
        Guid conflictId, bool keepLoser, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        var conflict = snapshot.Find(conflictId)
            ?? throw new InvalidOperationException("Conflict not found.");
        var loser = conflict.Payload.ConflictLoser
            ?? throw new InvalidOperationException("Conflict has no loser copy.");

        if (keepLoser)
        {
            var current = await FindEnvelopeAsync(conflict.Payload.ConflictEntryId, cancellationToken)
                .ConfigureAwait(false);
            var payload = loser.Deleted
                ? new AccountingPayloadDto()
                : Decrypt(loser).Payload;
            var ancestors = new List<string>();
            if (current is not null)
            {
                ancestors.AddRange(current.Ancestors);
                ancestors.Add(current.VersionId);
            }

            ancestors.AddRange(loser.Ancestors);
            ancestors.Add(loser.VersionId);
            var envelope = new AccountingEnvelopeDto
            {
                Id = loser.Id,
                Kind = loser.Kind,
                VersionId = Guid.NewGuid().ToString("N"),
                ParentVersionId = current?.VersionId,
                Ancestors = ancestors.Distinct(StringComparer.Ordinal).ToList(),
                LogicalClock = await NextClockAsync(cancellationToken).ConfigureAwait(false),
                DeviceId = await DeviceIdAsync(cancellationToken).ConfigureAwait(false),
                Deleted = loser.Deleted,
                UpdatedAt = _clock(),
                Cipher = EncryptPayload(loser.Id, payload),
            };
            await _store.UpsertAsync(envelope, cancellationToken).ConfigureAwait(false);
        }

        var resolved = conflict.Payload.Clone();
        resolved.ConflictState = keepLoser
            ? AccountingConflictState.ResolvedKeepLoser
            : AccountingConflictState.ResolvedKeepWinner;
        await SaveAsync(AccountingRecordKind.Conflict, conflictId, resolved, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>In-memory search over note/merchant/category/account names (decrypted snapshot only).</summary>
    public static IReadOnlyList<AccountingRecord> Search(
        AccountingSnapshot snapshot, string query, Func<AccountingRecord, string> nameOf)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return snapshot.Transactions;
        }

        var needle = query.Trim();
        return snapshot.Transactions.Where(tx =>
        {
            if (tx.Payload.Note.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || tx.Payload.Merchant.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || tx.Payload.OccurredOn.Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }

            var category = snapshot.Find(tx.Payload.CategoryId);
            var account = snapshot.Find(tx.Payload.AccountId);
            return (category is not null
                    && nameOf(category).Contains(needle, StringComparison.OrdinalIgnoreCase))
                   || (account is not null
                       && nameOf(account).Contains(needle, StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    /// <summary>CSV export (UTF-8 BOM so Excel reads Chinese correctly). Amounts are plain decimals.</summary>
    public static string ExportCsv(
        AccountingSnapshot snapshot,
        Func<AccountingRecord, string> nameOf,
        string? month = null)
    {
        var builder = new StringBuilder();
        builder.Append('﻿');
        builder.AppendLine("date,type,category,account,to_account,amount,currency,merchant,note");
        foreach (var tx in snapshot.Transactions
                     .Where(t => month is null
                                 || t.Payload.OccurredOn.StartsWith(month, StringComparison.Ordinal))
                     .OrderBy(t => t.Payload.OccurredOn)
                     .ThenBy(t => t.Envelope.LogicalClock))
        {
            var payload = tx.Payload;
            var category = snapshot.Find(payload.CategoryId);
            var account = snapshot.Find(payload.AccountId);
            var toAccount = payload.ToAccountId is { } toId ? snapshot.Find(toId) : null;
            builder.AppendLine(string.Join(",", new[]
            {
                Csv(payload.OccurredOn),
                Csv(payload.TxType.ToString().ToLowerInvariant()),
                Csv(category is null ? string.Empty : nameOf(category)),
                Csv(account is null ? string.Empty : nameOf(account)),
                Csv(toAccount is null ? string.Empty : nameOf(toAccount)),
                AccountingAmount.FormatPlain(payload.AmountMinor),
                Csv(payload.Currency),
                Csv(payload.Merchant),
                Csv(payload.Note),
            }));
        }

        return builder.ToString();
    }

    private static string Csv(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    // ---- seeding -------------------------------------------------

    public static Guid DefaultLedgerId => AccountingDeterministicId.For("ledger:default");
    public static Guid DefaultAccountId => AccountingDeterministicId.For("account:cash");

    public static readonly (string Code, AccountingCategoryKind Kind)[] SeedCategories =
    [
        ("food", AccountingCategoryKind.Expense),
        ("transport", AccountingCategoryKind.Expense),
        ("shopping", AccountingCategoryKind.Expense),
        ("housing", AccountingCategoryKind.Expense),
        ("entertainment", AccountingCategoryKind.Expense),
        ("health", AccountingCategoryKind.Expense),
        ("education", AccountingCategoryKind.Expense),
        ("other_expense", AccountingCategoryKind.Expense),
        ("salary", AccountingCategoryKind.Income),
        ("bonus", AccountingCategoryKind.Income),
        ("investment", AccountingCategoryKind.Income),
        ("other_income", AccountingCategoryKind.Income),
    ];

    public static Guid SeedCategoryId(string code) =>
        AccountingDeterministicId.For("category:" + code);

    private async Task EnsureSeededAsync(CancellationToken cancellationToken)
    {
        var existing = await _store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        var known = existing.Select(e => e.Id).ToHashSet();

        async Task SeedAsync(Guid id, AccountingRecordKind kind, AccountingPayloadDto payload)
        {
            if (known.Contains(id))
            {
                return; // includes tombstones: a deleted seed stays deleted
            }

            await _store.UpsertAsync(new AccountingEnvelopeDto
            {
                Id = id,
                Kind = kind,
                VersionId = AccountingDeterministicId.For($"seed-version:{id}").ToString("N"),
                Ancestors = [],
                LogicalClock = 1,
                DeviceId = "seed",
                Deleted = false,
                UpdatedAt = _clock(),
                Cipher = EncryptPayload(id, payload),
            }, cancellationToken).ConfigureAwait(false);
        }

        await SeedAsync(DefaultLedgerId, AccountingRecordKind.Ledger, new AccountingPayloadDto
        {
            SemanticCode = "default_ledger",
            LedgerId = DefaultLedgerId,
        }).ConfigureAwait(false);
        await SeedAsync(DefaultAccountId, AccountingRecordKind.Account, new AccountingPayloadDto
        {
            SemanticCode = "cash",
            LedgerId = DefaultLedgerId,
            InitialBalanceMinor = 0,
        }).ConfigureAwait(false);

        var sort = 0;
        foreach (var (code, kind) in SeedCategories)
        {
            await SeedAsync(SeedCategoryId(code), AccountingRecordKind.Category, new AccountingPayloadDto
            {
                SemanticCode = code,
                CategoryKind = kind,
                LedgerId = DefaultLedgerId,
                SortOrder = sort++,
            }).ConfigureAwait(false);
        }
    }

    // ---- version plumbing ----------------------------------------

    private async Task<AccountingEnvelopeDto?> FindEnvelopeAsync(
        Guid id, CancellationToken cancellationToken)
    {
        var all = await _store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(e => e.Id == id);
    }

    private async Task<long> NextClockAsync(CancellationToken cancellationToken)
    {
        var all = await _store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        return (all.Count == 0 ? 0 : all.Max(e => e.LogicalClock)) + 1;
    }

    private async Task<AccountingEnvelopeDto> NextVersionAsync(
        AccountingEnvelopeDto? existing,
        AccountingPayloadDto payload,
        bool deleted,
        CancellationToken cancellationToken,
        Guid? newId = null,
        AccountingRecordKind? newKind = null)
    {
        var id = existing?.Id ?? newId ?? Guid.NewGuid();
        var ancestors = new List<string>();
        if (existing is not null)
        {
            ancestors.AddRange(existing.Ancestors);
            ancestors.Add(existing.VersionId);
        }

        var envelope = new AccountingEnvelopeDto
        {
            Id = id,
            Kind = existing?.Kind ?? newKind ?? AccountingRecordKind.Transaction,
            VersionId = Guid.NewGuid().ToString("N"),
            ParentVersionId = existing?.VersionId,
            Ancestors = ancestors,
            LogicalClock = await NextClockAsync(cancellationToken).ConfigureAwait(false),
            DeviceId = await DeviceIdAsync(cancellationToken).ConfigureAwait(false),
            Deleted = deleted,
            UpdatedAt = _clock(),
            Cipher = EncryptPayload(id, payload),
        };
        await _store.UpsertAsync(envelope, cancellationToken).ConfigureAwait(false);
        return envelope;
    }

    public string EncryptPayload(Guid id, AccountingPayloadDto payload)
    {
        var json = JsonSerializer.Serialize(
            payload, AccountingJsonContext.Default.AccountingPayloadDto);
        return _session.EncryptAccounting(id, json);
    }

    public AccountingRecord Decrypt(AccountingEnvelopeDto envelope)
    {
        var json = _session.DecryptAccounting(envelope.Id, envelope.Cipher);
        var payload = JsonSerializer.Deserialize(
                          json, AccountingJsonContext.Default.AccountingPayloadDto)
                      ?? new AccountingPayloadDto();
        return new AccountingRecord(envelope, payload);
    }

    private void RequireUnlocked()
    {
        if (!_session.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException(
                "Accounting is locked with the diary; no amounts are available.");
        }
    }

    private static void Validate(AccountingRecordKind kind, AccountingPayloadDto payload)
    {
        if (kind != AccountingRecordKind.Transaction)
        {
            return;
        }

        if (payload.AmountMinor == 0)
        {
            throw new ArgumentException("Amount must not be zero.", nameof(payload));
        }

        if (payload.TxType == AccountingTxType.Transfer)
        {
            if (payload.AmountMinor < 0)
            {
                throw new ArgumentException("Transfer amount must be positive.", nameof(payload));
            }

            if (payload.ToAccountId is null || payload.ToAccountId == payload.AccountId)
            {
                throw new ArgumentException(
                    "Transfer needs a different destination account.", nameof(payload));
            }
        }

        if (!DateOnly.TryParseExact(payload.OccurredOn, "yyyy-MM-dd", out _))
        {
            throw new ArgumentException("OccurredOn must be yyyy-MM-dd.", nameof(payload));
        }
    }
}
