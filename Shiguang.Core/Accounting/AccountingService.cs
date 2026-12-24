using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Accounting;

/// <summary>Raw envelope persistence (SQLite in production). No plaintext ever crosses this boundary.</summary>
public interface IAccountingStore
{
    Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken cancellationToken = default);
    Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken cancellationToken = default);

    /// <summary>
    /// Targeted envelope load by id (asset-save fast path: the
    /// whole-table LoadAll scan + cipher materialisation of every
    /// record was part of the save lag). Default falls back to a
    /// filtered LoadAll so simple stores keep working.
    /// </summary>
    async Task<IReadOnlyList<AccountingEnvelopeDto>> LoadEnvelopesAsync(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        var wanted = ids.ToHashSet();
        var all = await LoadAllAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(e => wanted.Contains(e.Id)).ToList();
    }

    /// <summary>Logical-clock ceiling without materialising every envelope.</summary>
    async Task<long> MaxLogicalClockAsync(CancellationToken cancellationToken = default)
    {
        var all = await LoadAllAsync(cancellationToken).ConfigureAwait(false);
        return all.Count == 0 ? 0 : all.Max(e => e.LogicalClock);
    }

    /// <summary>
    /// Batched upsert: production SQLite runs it as ONE connection
    /// + ONE transaction (one fsync) instead of a fresh connection,
    /// migration check and journal commit per row — a visible
    /// slice of the save-time variance on flash storage.
    /// </summary>
    async Task UpsertManyAsync(
        IReadOnlyList<AccountingEnvelopeDto> envelopes,
        CancellationToken cancellationToken = default)
    {
        foreach (var envelope in envelopes)
        {
            await UpsertAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
    }
    Task<string?> GetKvAsync(string key, CancellationToken cancellationToken = default);
    Task SetKvAsync(string key, string value, CancellationToken cancellationToken = default);
}

public static class AccountingKvKeys
{
    public const string DeviceId = "accounting.deviceId";
    // No per-line sync switch state: the unified master switch
    // (and its one-time disclosure) is the only gate, checked
    // by the caller before a round runs. Accounting sync is
    // V2-only; there is no dual-mode/legacy state to keep.
    public const string SyncV2PublishHash = "accounting.sync.v2.publishHash";
    public const string SyncV2AckEtagPrefix = "accounting.sync.v2.ackEtag.";
    public const string SyncV2CollectionsReady = "accounting.sync.v2.collectionsReady";

    // Own-mirror publish in flight, scoped by manifest scope.
    // The kv string keeps its migration-era spelling so a flag
    // left standing by an interrupted publish on the previous
    // build is still honoured (torn own mirror may be ignored
    // and republished) instead of stranding the device.
    public const string SyncV2PublishPending = "accounting.sync.v2.importPending.";
    public const string SyncV2Confirmed = "accounting.sync.v2.confirmed";
    // Scan backoff: while skipped remote records block the V2
    // confirmation, a full mirror rescan must not run on every
    // trigger (2026-12-22 request-budget pass). The expiry is
    // a fixed retry appointment — deferred rounds never move
    // it (see AccountingSyncEngine.ScanBackoffInterval).
    public const string SyncV2ScanBackoffUntil = "accounting.sync.v2.scanBackoffUntil";
    public const string SyncV2SkippedRemote = "accounting.sync.v2.skippedRemote";
    public const string SyncV2SkippedMirrors = "accounting.sync.v2.skippedMirrors";
    // Own mirror activity stamp state: "contentHash|lastSeenIso".
    // The stamp refreshes at most weekly on idle rounds so the
    // mirror bytes (and publish hash) stay stable between
    // heartbeats; a content change refreshes it for free.
    public const string SyncV2LastSeen = "accounting.sync.v2.lastSeen";
    public const string HideAmounts = "accounting.hideAmounts";

    // Values are AES-GCM ciphertext (see AccountingService last-used
    // helpers) — a plaintext category/account id in kv would leak
    // which seeded category the user uses most.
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
///
/// Concurrency: ONE shared gate serializes every local write and
/// the sync engine's merge-persist phase (PR #57 review must-fix
/// 4). Without it a quick-entry save racing a sync merge could
/// read a pre-merge envelope, mint a version that does not
/// descend from the merged winner, and manufacture a spurious
/// conflict (or be overwritten by the merge upsert). The gate is
/// not re-entrant: public methods acquire it and call *Core
/// helpers; the sync engine holds it only while merging and
/// persisting, and must only use the *Core/internal surface then.
/// </summary>
public sealed class AccountingService
{
    public static readonly TimeSpan RecycleRetention = TimeSpan.FromDays(30);

    private readonly IAccountingStore _store;
    private readonly IDiaryEncryptionSession _session;
    private readonly Func<DateTimeOffset> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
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

    /// <summary>Ledger fingerprint for the sync manifest gate. Throws while locked.</summary>
    public string Fingerprint() => _session.AccountingFingerprint();

    internal async Task<IDisposable> AcquireGateAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new GateReleaser(_gate);
    }

    private sealed class GateReleaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate.Release();
            }
        }
    }

    public async Task<string> DeviceIdAsync(CancellationToken cancellationToken = default)
    {
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        return await DeviceIdCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<string> DeviceIdCoreAsync(CancellationToken cancellationToken)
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

    /// <summary>
    /// Decrypt-everything load; seeds on first use and purges expired
    /// recycle rows. A single envelope that fails authentication is
    /// skipped and counted (<see cref="AccountingSnapshot.UndecryptableCount"/>)
    /// instead of bricking the whole ledger (foreign-key rows,
    /// tampered headers, pre-AAD 1.0.43 ciphertext).
    /// </summary>
    public async Task<AccountingSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        return await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
    }

    internal async Task<AccountingSnapshot> LoadCoreAsync(CancellationToken cancellationToken)
    {
        RequireUnlocked();
        await EnsureSeededAsync(cancellationToken).ConfigureAwait(false);
        var envelopes = await _store.LoadAllAsync(cancellationToken).ConfigureAwait(false);
        var records = new List<AccountingRecord>(envelopes.Count);
        var undecryptable = 0;
        foreach (var envelope in envelopes)
        {
            if (TryDecrypt(envelope, out var record))
            {
                records.Add(record);
            }
            else
            {
                undecryptable++;
            }
        }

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

        return new AccountingSnapshot
        {
            Records = records,
            UndecryptableCount = undecryptable,
        };
    }

    public async Task<AccountingRecord> SaveAsync(
        AccountingRecordKind kind,
        Guid? id,
        AccountingPayloadDto payload,
        CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        ArgumentNullException.ThrowIfNull(payload);
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        return await SaveCoreAsync(kind, id, payload, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<AccountingRecord> SaveCoreAsync(
        AccountingRecordKind kind,
        Guid? id,
        AccountingPayloadDto payload,
        CancellationToken cancellationToken)
    {
        RequireUnlocked();
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        Validate(kind, id, payload, snapshot);

        var recordId = id ?? Guid.NewGuid();
        var existing = await FindEnvelopeAsync(recordId, cancellationToken).ConfigureAwait(false);
        var envelope = await NextVersionAsync(existing, payload, deleted: false, cancellationToken, recordId, kind)
            .ConfigureAwait(false);
        return new AccountingRecord(envelope, payload.Clone());
    }

    /// <summary>
    /// Refund entry point (PR #57 review must-fix 7): a refund is a
    /// negative expense linked to its original via RefundOfId, in
    /// the original's category/account, never exceeding the
    /// not-yet-refunded remainder of the original.
    /// </summary>
    public async Task<AccountingRecord> CreateRefundAsync(
        Guid originalId,
        long refundMinor,
        string? occurredOn = null,
        string? note = null,
        CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        if (refundMinor <= 0)
        {
            throw new ArgumentException("Refund amount must be positive.", nameof(refundMinor));
        }

        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        var original = snapshot.Find(originalId)
            ?? throw new InvalidOperationException("Original transaction not found.");
        var payload = new AccountingPayloadDto
        {
            LedgerId = original.Payload.LedgerId,
            Currency = original.Payload.Currency,
            CurrencyExponent = original.Payload.CurrencyExponent,
            TxType = AccountingTxType.Expense,
            AmountMinor = -refundMinor,
            CategoryId = original.Payload.CategoryId,
            AccountId = original.Payload.AccountId,
            OccurredOn = occurredOn ?? _clock().ToString("yyyy-MM-dd"),
            Note = note ?? string.Empty,
            Merchant = original.Payload.Merchant,
            RefundOfId = originalId,
        };
        return await SaveCoreAsync(
            AccountingRecordKind.Transaction, null, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Transaction delete = recycle bin (undoable, 30 days). No confirmation dialog.</summary>
    public async Task RecycleTransactionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        var record = snapshot.Find(id)
            ?? throw new InvalidOperationException("Transaction not found.");
        if (snapshot.Transactions.Any(t => t.Payload.RefundOfId == id))
        {
            throw new InvalidOperationException(
                "Transaction has refunds; recycle the refunds first.");
        }

        var payload = record.Payload.Clone();
        payload.RecycledAt = _clock();
        await SaveCoreAsync(AccountingRecordKind.Transaction, id, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RestoreTransactionAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        var record = snapshot.Records.FirstOrDefault(r => r.Id == id && !r.Envelope.Deleted)
            ?? throw new InvalidOperationException("Transaction not found.");
        var payload = record.Payload.Clone();
        payload.RecycledAt = null;
        // SaveCore re-validates: restoring a refund cannot push the
        // refunded total past the original either.
        await SaveCoreAsync(AccountingRecordKind.Transaction, id, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Permanent delete: tombstone, retained forever for sync.
    /// Reference guards (must-fix 7): the last account cannot be
    /// deleted, and an account/category still referenced by any
    /// transaction (recycle bin included) cannot be deleted — the
    /// row would otherwise dangle as "?" in every total.
    /// </summary>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        await DeleteCoreAsync(id, cancellationToken).ConfigureAwait(false);
    }

    internal async Task DeleteCoreAsync(Guid id, CancellationToken cancellationToken)
    {
        RequireUnlocked();
        var existing = await FindEnvelopeAsync(id, cancellationToken).ConfigureAwait(false);
        if (existing is null || existing.Deleted)
        {
            return;
        }

        if (existing.Kind == AccountingRecordKind.Transaction)
        {
            var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot.Records.Any(r =>
                    r.Kind == AccountingRecordKind.Transaction
                    && !r.Envelope.Deleted
                    && r.Payload.RefundOfId == id))
            {
                throw new InvalidOperationException(
                    "Transaction has refunds; purge the refunds first.");
            }
        }

        if (existing.Kind is AccountingRecordKind.Account or AccountingRecordKind.Category)
        {
            var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
            if (existing.Kind == AccountingRecordKind.Account)
            {
                if (snapshot.Accounts.Count <= 1)
                {
                    throw new InvalidOperationException(
                        "Cannot delete the last account.");
                }

                var referencing = snapshot.Records.Count(r =>
                    r.Kind == AccountingRecordKind.Transaction
                    && !r.Envelope.Deleted
                    && (r.Payload.AccountId == id || r.Payload.ToAccountId == id));
                if (referencing > 0)
                {
                    throw new InvalidOperationException(
                        $"Account is referenced by {referencing} transaction(s).");
                }
            }
            else
            {
                var category = snapshot.Find(id);
                if (category is not null
                    && snapshot.Categories.Count(
                        c => c.Payload.CategoryKind == category.Payload.CategoryKind) <= 1)
                {
                    throw new InvalidOperationException(
                        "Cannot delete the last category of its kind.");
                }

                var referencing = snapshot.Records.Count(r =>
                    r.Kind == AccountingRecordKind.Transaction
                    && !r.Envelope.Deleted
                    && r.Payload.CategoryId == id);
                if (referencing > 0)
                {
                    throw new InvalidOperationException(
                        $"Category is referenced by {referencing} transaction(s).");
                }
            }
        }

        await NextVersionAsync(existing, new AccountingPayloadDto(), deleted: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Monthly total budget; deterministic id per ledger+month so two devices converge.</summary>
    public async Task SetBudgetAsync(
        Guid ledgerId, string month, long amountMinor, CancellationToken cancellationToken = default)
    {
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var id = AccountingDeterministicId.For($"budget:{ledgerId}:{month}");
        if (amountMinor <= 0)
        {
            await DeleteCoreAsync(id, cancellationToken).ConfigureAwait(false);
            return;
        }

        await SaveCoreAsync(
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


    // ---- savings goals + asset overview (2026-12-24) --------------
    // Goals are independent jars: depositing only raises the jar's
    // saved amount; no account is deducted and the jar never counts
    // into total assets. Asset buckets are manual balance snapshots.

    public static readonly string[] SeedAssetCategoryCodes =
        ["asset_cash", "asset_bank", "asset_fund", "asset_stock", "asset_other"];

    public static Guid SeedAssetCategoryId(string code) =>
        AccountingDeterministicId.For("asset-category:" + code);

    public async Task<AccountingRecord> SaveSavingsGoalAsync(
        Guid? id,
        string name,
        long targetMinor,
        long savedMinor,
        long monthlyMinor,
        Guid? linkedAssetCategoryId,
        CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        var existing = id is { } goalId ? snapshot.Find(goalId) : null;
        var oldSaved = existing is null ? 0 : Math.Max(0, existing.Payload.SavedAmountMinor);
        var newSaved = Math.Max(0, savedMinor);
        if (existing is not null)
        {
            // Legacy goals (saved before 存取记录 existed) and goals
            // edited by an old client carry a saved total their
            // entries do not add up to. Book the difference first —
            // 期初已存 when there is no history at all, 余额校准
            // otherwise — so entries always sum to the jar total
            // without inventing a deposit that never happened.
            await ReconcileGoalEntriesAsync(snapshot, existing, cancellationToken)
                .ConfigureAwait(false);
        }

        var payload = existing?.Payload.Clone() ?? new AccountingPayloadDto
        {
            LedgerId = DefaultLedgerId,
            SortOrder = snapshot.SavingsGoals.Count,
        };
        payload.Name = name.Trim();
        payload.TargetAmountMinor = targetMinor;
        payload.SavedAmountMinor = newSaved;
        payload.MonthlyAmountMinor = Math.Max(0, monthlyMinor);
        payload.LinkedAssetCategoryId = linkedAssetCategoryId;
        var goal = await SaveCoreAsync(
            AccountingRecordKind.SavingsGoal, id, payload, cancellationToken)
            .ConfigureAwait(false);
        if (existing is null && newSaved > 0)
        {
            // Initial saved amount typed at creation is an opening
            // balance, not a deposit made today.
            await AppendGoalEntryAsync(
                goal.Id, "opening", newSaved, newSaved, payload.LedgerId, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (existing is not null && newSaved != oldSaved)
        {
            // Editing the saved total by hand is a manual adjustment,
            // recorded as such — never disguised as 存钱/取出.
            await AppendGoalEntryAsync(
                goal.Id, "adjustment", newSaved - oldSaved, newSaved,
                payload.LedgerId, cancellationToken).ConfigureAwait(false);
        }

        return goal;
    }

    /// <summary>
    /// Deposit (positive) / withdraw (negative) on a jar; clamped at
    /// zero, may pass the target. The entry records the ACTUAL
    /// applied delta (a withdrawal past the jar total only books
    /// what was really taken out); a no-op adjustment writes nothing.
    /// Archived jars must be restored before money moves.
    /// </summary>
    public async Task<AccountingRecord> AdjustSavingsGoalAsync(
        Guid id, long deltaMinor, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        if (deltaMinor == 0)
        {
            throw new ArgumentException("Delta must not be zero.", nameof(deltaMinor));
        }

        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        var goal = snapshot.SavingsGoals.FirstOrDefault(g => g.Id == id)
            ?? throw new InvalidOperationException("Savings goal not found.");
        if (goal.Payload.ArchivedAt is not null)
        {
            throw new InvalidOperationException(
                "Savings goal is archived; restore it before depositing or withdrawing.");
        }

        var oldSaved = Math.Max(0, goal.Payload.SavedAmountMinor);
        var newSaved = Math.Max(0, oldSaved + deltaMinor);
        var actualDelta = newSaved - oldSaved;
        if (actualDelta == 0)
        {
            return goal;
        }

        await ReconcileGoalEntriesAsync(snapshot, goal, cancellationToken)
            .ConfigureAwait(false);
        var payload = goal.Payload.Clone();
        payload.SavedAmountMinor = newSaved;
        var saved = await SaveCoreAsync(
            AccountingRecordKind.SavingsGoal, id, payload, cancellationToken)
            .ConfigureAwait(false);
        await AppendGoalEntryAsync(
            id, actualDelta > 0 ? "deposit" : "withdraw", actualDelta, newSaved,
            payload.LedgerId, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    /// <summary>
    /// Archive / restore a jar. Archiving only stamps ArchivedAt —
    /// saved total and history stay intact, the goal leaves the
    /// active list and home card, and restoring brings it back.
    /// </summary>
    public async Task<AccountingRecord> SetSavingsGoalArchivedAsync(
        Guid id, bool archived, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        var goal = snapshot.SavingsGoals.FirstOrDefault(g => g.Id == id)
            ?? throw new InvalidOperationException("Savings goal not found.");
        if ((goal.Payload.ArchivedAt is not null) == archived)
        {
            return goal;
        }

        var payload = goal.Payload.Clone();
        payload.ArchivedAt = archived ? _clock() : null;
        return await SaveCoreAsync(
            AccountingRecordKind.SavingsGoal, id, payload, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Delete a jar together with its 存取记录 (tombstones sync like any record).</summary>
    public async Task DeleteSavingsGoalAsync(
        Guid id, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in snapshot.SavingsGoalEntriesFor(id))
        {
            await DeleteCoreAsync(entry.Id, cancellationToken).ConfigureAwait(false);
        }

        await DeleteCoreAsync(id, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReconcileGoalEntriesAsync(
        AccountingSnapshot snapshot, AccountingRecord goal,
        CancellationToken cancellationToken)
    {
        var entries = snapshot.SavingsGoalEntriesFor(goal.Id);
        var oldSaved = Math.Max(0, goal.Payload.SavedAmountMinor);
        var diff = oldSaved - entries.Sum(e => e.Payload.GoalEntryDeltaMinor);
        if (diff == 0)
        {
            return;
        }

        await AppendGoalEntryAsync(
            goal.Id, entries.Count == 0 ? "opening" : "reconcile",
            diff, oldSaved, goal.Payload.LedgerId, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task AppendGoalEntryAsync(
        Guid goalId, string semanticCode, long deltaMinor, long balanceAfterMinor,
        Guid ledgerId, CancellationToken cancellationToken)
    {
        await SaveCoreAsync(
            AccountingRecordKind.SavingsGoalEntry,
            null,
            new AccountingPayloadDto
            {
                LedgerId = ledgerId,
                SemanticCode = semanticCode,
                GoalId = goalId,
                GoalEntryDeltaMinor = deltaMinor,
                GoalBalanceAfterMinor = balanceAfterMinor,
                OccurredOn = _clock().ToString("yyyy-MM-dd"),
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountingRecord> AddAssetCategoryAsync(
        string name, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
        return await SaveCoreAsync(
            AccountingRecordKind.AssetCategory,
            null,
            new AccountingPayloadDto
            {
                Name = name.Trim(),
                LedgerId = DefaultLedgerId,
                SortOrder = snapshot.AssetCategories.Count,
                BalanceMinor = 0,
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Manual balance/market-value update: rewrites the bucket's
    /// current balance and stamps a dated history point (deterministic
    /// id per bucket+day, so two devices updating the same day
    /// converge instead of forking the trend).
    /// </summary>
    public async Task<IReadOnlyList<AccountingRecord>> UpdateAssetBalanceAsync(
        Guid assetCategoryId, long balanceMinor,
        CancellationToken cancellationToken = default,
        Action<string>? timingLog = null)
    {
        RequireUnlocked();
        if (balanceMinor < 0)
        {
            throw new ArgumentException("Balance must not be negative.", nameof(balanceMinor));
        }

        // Segment timing (2026-12-24 round 2: "sometimes fast,
        // sometimes slow"): gate wait is the sync-contention
        // variable — the sync merge and full loads hold the same
        // gate — while load/decrypt/encrypt/upsert are the local
        // floor. One log line per save splits the two.
        var total = System.Diagnostics.Stopwatch.StartNew();
        var segment = System.Diagnostics.Stopwatch.StartNew();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var gateMs = segment.ElapsedMilliseconds;

        // Targeted load: only the category row + today's history
        // point, plus the clock ceiling as a scalar. No whole-table
        // scan, no cipher materialisation of unrelated records.
        var now = _clock();
        var day = now.ToString("yyyy-MM-dd");
        var pointId = AccountingDeterministicId.For($"asset-balance:{assetCategoryId}:{day}");
        segment.Restart();
        var envelopes = await _store.LoadEnvelopesAsync(
            [assetCategoryId, pointId], cancellationToken).ConfigureAwait(false);
        var clock = await _store.MaxLogicalClockAsync(cancellationToken)
            .ConfigureAwait(false) + 1;
        var loadMs = segment.ElapsedMilliseconds;

        var categoryEnvelope = envelopes.FirstOrDefault(e =>
            e.Id == assetCategoryId
            && e.Kind == AccountingRecordKind.AssetCategory
            && !e.Deleted)
            ?? throw new InvalidOperationException("Asset category not found.");
        segment.Restart();
        if (!TryDecrypt(categoryEnvelope, out var category))
        {
            throw new InvalidOperationException("Asset category not found.");
        }

        var decryptMs = segment.ElapsedMilliseconds;
        var pointEnvelope = envelopes.FirstOrDefault(e => e.Id == pointId);

        var payload = category.Payload.Clone();
        payload.BalanceMinor = balanceMinor;
        payload.BalanceUpdatedAt = now;
        var pointPayload = new AccountingPayloadDto
        {
            LedgerId = DefaultLedgerId,
            AssetCategoryId = assetCategoryId,
            BalanceMinor = balanceMinor,
            BalanceUpdatedAt = now,
            OccurredOn = day,
        };

        // Build (encrypt) both envelopes first, then ONE batched
        // upsert: one connection, one transaction, one fsync.
        segment.Restart();
        var savedCategoryEnvelope = await BuildNextVersionAsync(
            categoryEnvelope, payload, deleted: false, cancellationToken,
            logicalClock: clock).ConfigureAwait(false);
        var savedPointEnvelope = await BuildNextVersionAsync(
            pointEnvelope, pointPayload, deleted: false, cancellationToken,
            pointId, AccountingRecordKind.AssetBalance,
            logicalClock: clock + 1).ConfigureAwait(false);
        var encryptMs = segment.ElapsedMilliseconds;

        segment.Restart();
        await _store.UpsertManyAsync(
            [savedCategoryEnvelope, savedPointEnvelope], cancellationToken)
            .ConfigureAwait(false);
        var upsertMs = segment.ElapsedMilliseconds;

        timingLog?.Invoke(
            $"asset-save persist gate={gateMs}ms load={loadMs}ms "
            + $"decrypt={decryptMs}ms encrypt={encryptMs}ms "
            + $"upsert={upsertMs}ms total={total.ElapsedMilliseconds}ms");
        return
        [
            new AccountingRecord(savedCategoryEnvelope, payload.Clone()),
            new AccountingRecord(savedPointEnvelope, pointPayload.Clone()),
        ];
    }

    /// <summary>
    /// Resolves a conflict-inbox copy. Keep-loser writes a new
    /// version of the entry descending from BOTH sides, so every
    /// device fast-forwards to it and the conflict auto-clears.
    /// Keep-winner only flips the inbox row to resolved; that row
    /// syncs like any other, so the resolution propagates.
    /// </summary>
    public async Task ResolveConflictAsync(
        Guid conflictId, bool keepLoser, CancellationToken cancellationToken = default)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await LoadCoreAsync(cancellationToken).ConfigureAwait(false);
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
                DeviceId = await DeviceIdCoreAsync(cancellationToken).ConfigureAwait(false),
                Deleted = loser.Deleted,
                UpdatedAt = _clock(),
            };
            envelope.Cipher = EncryptPayload(envelope, payload);
            await _store.UpsertAsync(envelope, cancellationToken).ConfigureAwait(false);
        }

        var resolved = conflict.Payload.Clone();
        resolved.ConflictState = keepLoser
            ? AccountingConflictState.ResolvedKeepLoser
            : AccountingConflictState.ResolvedKeepWinner;
        await SaveCoreAsync(AccountingRecordKind.Conflict, conflictId, resolved, cancellationToken)
            .ConfigureAwait(false);
    }

    // ---- last-used category/account (encrypted kv) ----------------

    public async Task<Guid?> GetLastCategoryIdAsync(CancellationToken cancellationToken = default) =>
        await GetLastUsedAsync(AccountingKvKeys.LastCategoryId, cancellationToken)
            .ConfigureAwait(false);

    public async Task<Guid?> GetLastAccountIdAsync(CancellationToken cancellationToken = default) =>
        await GetLastUsedAsync(AccountingKvKeys.LastAccountId, cancellationToken)
            .ConfigureAwait(false);

    public async Task SetLastCategoryIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        await SetLastUsedAsync(AccountingKvKeys.LastCategoryId, id, cancellationToken)
            .ConfigureAwait(false);

    public async Task SetLastAccountIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        await SetLastUsedAsync(AccountingKvKeys.LastAccountId, id, cancellationToken)
            .ConfigureAwait(false);

    private static AccountingEnvelopeDto LastUsedEnvelope(string kvKey) => new()
    {
        Id = AccountingDeterministicId.For("kv:" + kvKey),
        Kind = AccountingRecordKind.Ledger,
        VersionId = "kv-v1",
        Ancestors = [],
        LogicalClock = 0,
        DeviceId = "local",
        Deleted = false,
    };

    private async Task<Guid?> GetLastUsedAsync(string kvKey, CancellationToken cancellationToken)
    {
        if (!_session.IsUnlocked)
        {
            return null;
        }

        var stored = await _store.GetKvAsync(kvKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        try
        {
            var envelope = LastUsedEnvelope(kvKey);
            envelope.Cipher = stored;
            var plain = _session.DecryptAccounting(envelope);
            return Guid.TryParse(plain, out var id) ? id : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            // Legacy plaintext (1.0.43) or foreign value: ignore it;
            // the next save overwrites with ciphertext.
            return null;
        }
    }

    private async Task SetLastUsedAsync(
        string kvKey, Guid id, CancellationToken cancellationToken)
    {
        RequireUnlocked();
        using var gate = await AcquireGateAsync(cancellationToken).ConfigureAwait(false);
        var envelope = LastUsedEnvelope(kvKey);
        var cipher = _session.EncryptAccounting(envelope, id.ToString("D"));
        await _store.SetKvAsync(kvKey, cipher, cancellationToken).ConfigureAwait(false);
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

    private static string Csv(string value)
    {
        // Formula-injection guard: a merchant/note starting with
        // = + - @ (or tab/CR, which spreadsheets strip) would
        // execute as a formula on open. Prefix with an apostrophe,
        // the standard neutralization.
        var trimmed = value.TrimStart();
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.Contains(',') || value.Contains('"')
               || value.Contains('\n') || value.Contains('\r')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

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

            // Header first, Cipher last: the AAD binds the header.
            // UpdatedAt is excluded from the AAD, so two devices
            // seeding at different wall-clock times still mint
            // interchangeable envelopes.
            var envelope = new AccountingEnvelopeDto
            {
                Id = id,
                Kind = kind,
                VersionId = AccountingDeterministicId.For($"seed-version:{id}").ToString("N"),
                Ancestors = [],
                LogicalClock = 1,
                DeviceId = "seed",
                Deleted = false,
                UpdatedAt = _clock(),
            };
            envelope.Cipher = EncryptPayload(envelope, payload);
            await _store.UpsertAsync(envelope, cancellationToken).ConfigureAwait(false);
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

        var assetSort = 0;
        foreach (var code in SeedAssetCategoryCodes)
        {
            await SeedAsync(SeedAssetCategoryId(code), AccountingRecordKind.AssetCategory,
                new AccountingPayloadDto
                {
                    SemanticCode = code,
                    LedgerId = DefaultLedgerId,
                    SortOrder = assetSort++,
                    BalanceMinor = 0,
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
        AccountingRecordKind? newKind = null,
        long? logicalClock = null)
    {
        var envelope = await BuildNextVersionAsync(
            existing, payload, deleted, cancellationToken,
            newId, newKind, logicalClock).ConfigureAwait(false);
        await _store.UpsertAsync(envelope, cancellationToken).ConfigureAwait(false);
        return envelope;
    }

    /// <summary>
    /// Mints the next version envelope (header + encrypted cipher)
    /// WITHOUT persisting, so batched writers can upsert several
    /// rows in one transaction.
    /// </summary>
    private async Task<AccountingEnvelopeDto> BuildNextVersionAsync(
        AccountingEnvelopeDto? existing,
        AccountingPayloadDto payload,
        bool deleted,
        CancellationToken cancellationToken,
        Guid? newId = null,
        AccountingRecordKind? newKind = null,
        long? logicalClock = null)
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
            LogicalClock = logicalClock ?? await NextClockAsync(cancellationToken).ConfigureAwait(false),
            DeviceId = await DeviceIdCoreAsync(cancellationToken).ConfigureAwait(false),
            Deleted = deleted,
            UpdatedAt = _clock(),
        };
        envelope.Cipher = EncryptPayload(envelope, payload);
        return envelope;
    }

    /// <summary>Encrypts a payload for a fully-constructed envelope header (AAD binds the header).</summary>
    public string EncryptPayload(AccountingEnvelopeDto envelope, AccountingPayloadDto payload)
    {
        var json = JsonSerializer.Serialize(
            payload, AccountingJsonContext.Default.AccountingPayloadDto);
        return _session.EncryptAccounting(envelope, json);
    }

    public AccountingRecord Decrypt(AccountingEnvelopeDto envelope)
    {
        var json = _session.DecryptAccounting(envelope);
        var payload = JsonSerializer.Deserialize(
                          json, AccountingJsonContext.Default.AccountingPayloadDto)
                      ?? new AccountingPayloadDto();
        return new AccountingRecord(envelope, payload);
    }

    /// <summary>Decrypt-or-skip for bulk paths; authentication failure is data, not a crash.</summary>
    public bool TryDecrypt(AccountingEnvelopeDto envelope, out AccountingRecord record)
    {
        try
        {
            record = Decrypt(envelope);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            record = null!;
            return false;
        }
    }

    private void RequireUnlocked()
    {
        if (!_session.IsUnlocked)
        {
            throw new DiaryEncryptionLockedException(
                "Accounting is locked with the diary; no amounts are available.");
        }
    }

    private static void Validate(
        AccountingRecordKind kind,
        Guid? id,
        AccountingPayloadDto payload,
        AccountingSnapshot snapshot)
    {
        switch (kind)
        {
            case AccountingRecordKind.SavingsGoal:
                if (string.IsNullOrWhiteSpace(payload.Name))
                {
                    throw new ArgumentException("Goal name must not be empty.", nameof(payload));
                }

                if (payload.TargetAmountMinor <= 0
                    || payload.SavedAmountMinor < 0
                    || payload.MonthlyAmountMinor < 0)
                {
                    throw new ArgumentException(
                        "Goal target must be positive; saved/monthly must not be negative.",
                        nameof(payload));
                }

                return;
            case AccountingRecordKind.SavingsGoalEntry:
                if (payload.GoalId == Guid.Empty
                    || payload.GoalEntryDeltaMinor == 0
                    || payload.GoalBalanceAfterMinor < 0
                    || payload.SemanticCode is not ("deposit" or "withdraw"
                        or "opening" or "adjustment" or "reconcile")
                    || !DateOnly.TryParseExact(payload.OccurredOn, "yyyy-MM-dd", out _))
                {
                    throw new ArgumentException(
                        "Goal entry needs a goal, a non-zero delta, a known kind and a yyyy-MM-dd date.",
                        nameof(payload));
                }

                return;
            case AccountingRecordKind.AssetCategory:
            case AccountingRecordKind.AssetBalance:
                if (payload.BalanceMinor < 0)
                {
                    throw new ArgumentException("Balance must not be negative.", nameof(payload));
                }

                return;
            case not AccountingRecordKind.Transaction:
                return;
        }

        if (payload.AmountMinor == 0)
        {
            throw new ArgumentException("Amount must not be zero.", nameof(payload));
        }

        if (payload.AmountMinor is > AccountingAmount.MaxAmountMinor or < -AccountingAmount.MaxAmountMinor)
        {
            throw new ArgumentException("Amount exceeds the supported maximum.", nameof(payload));
        }

        if (!DateOnly.TryParseExact(payload.OccurredOn, "yyyy-MM-dd", out _))
        {
            throw new ArgumentException("OccurredOn must be yyyy-MM-dd.", nameof(payload));
        }

        switch (payload.TxType)
        {
            case AccountingTxType.Transfer:
                if (payload.AmountMinor < 0)
                {
                    throw new ArgumentException("Transfer amount must be positive.", nameof(payload));
                }

                if (payload.RefundOfId is not null)
                {
                    throw new ArgumentException("A transfer cannot be a refund.", nameof(payload));
                }

                if (payload.ToAccountId is null || payload.ToAccountId == payload.AccountId)
                {
                    throw new ArgumentException(
                        "Transfer needs a different destination account.", nameof(payload));
                }

                break;
            case AccountingTxType.Income:
                if (payload.AmountMinor < 0)
                {
                    throw new ArgumentException(
                        "Income amount must be positive; use a refund for money back.",
                        nameof(payload));
                }

                if (payload.RefundOfId is not null)
                {
                    throw new ArgumentException("Income cannot carry a refund link.", nameof(payload));
                }

                break;
            case AccountingTxType.Expense when payload.AmountMinor < 0:
                // Negative expense IS a refund — only with a link to
                // a live positive expense, in its category/account,
                // never past the un-refunded remainder.
                if (payload.RefundOfId is not { } originalId)
                {
                    throw new ArgumentException(
                        "A negative expense must link to the original via RefundOfId.",
                        nameof(payload));
                }

                if (originalId == id)
                {
                    throw new ArgumentException(
                        "A refund cannot reference itself.", nameof(payload));
                }

                var original = snapshot.Records.FirstOrDefault(r =>
                    r.Id == originalId && !r.Envelope.Deleted
                    && r.Kind == AccountingRecordKind.Transaction);
                if (original is null
                    || original.Payload.TxType != AccountingTxType.Expense
                    || original.Payload.AmountMinor <= 0
                    || original.Payload.RecycledAt is not null)
                {
                    throw new InvalidOperationException(
                        "Refund original is not a live positive expense.");
                }

                if (payload.CategoryId != original.Payload.CategoryId
                    || payload.AccountId != original.Payload.AccountId)
                {
                    throw new InvalidOperationException(
                        "A refund must stay in the original category and account.");
                }

                var alreadyRefunded = snapshot.Transactions
                    .Where(t => t.Payload.RefundOfId == originalId && t.Id != id)
                    .Sum(t => -t.Payload.AmountMinor);
                if (alreadyRefunded + -payload.AmountMinor > original.Payload.AmountMinor)
                {
                    throw new InvalidOperationException(
                        "Refund total exceeds the original amount.");
                }

                break;
            case AccountingTxType.Expense:
                if (payload.RefundOfId is not null)
                {
                    throw new ArgumentException(
                        "A positive expense cannot carry a refund link.", nameof(payload));
                }

                // Shrinking an original below its refunded total
                // would leave refunds exceeding the expense.
                if (id is { } selfId)
                {
                    var refunded = snapshot.Transactions
                        .Where(t => t.Payload.RefundOfId == selfId)
                        .Sum(t => -t.Payload.AmountMinor);
                    if (refunded > payload.AmountMinor)
                    {
                        throw new InvalidOperationException(
                            "Amount is below the already-refunded total.");
                    }

                    var existing = snapshot.Find(selfId);
                    if (refunded > 0 && existing is not null
                        && (existing.Payload.CategoryId != payload.CategoryId
                            || existing.Payload.AccountId != payload.AccountId))
                    {
                        throw new InvalidOperationException(
                            "Category/account of a refunded expense cannot change.");
                    }
                }

                break;
        }
    }
}
