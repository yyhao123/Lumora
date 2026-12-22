using System.Text.Json;
using Shiguang.Core.Entities;

namespace Shiguang.Core.VaultSync;

/// <summary>Well-known vault-sync local state keys (KV table).</summary>
public static class VaultSyncKeys
{
    public const string Enabled = "enabled";
    public const string DeviceId = "deviceId";

    /// <summary>Last reserved/published own-shard generation (reserved before PUT).</summary>
    public const string Generation = "generation";

    /// <summary>Meta generation of the last synced meta.</summary>
    public const string MetaGeneration = "metaGeneration";

    /// <summary>Hash of the meta at <see cref="MetaGeneration"/> as last synced.</summary>
    public const string MetaHash = "metaHash";

    /// <summary>Hash of the last published payload+meta; unchanged ⇒ skip PUT.</summary>
    public const string LastPublishedHash = "lastPublishedHash";

    public const string LogicalClock = "logicalClock";
    public const string LastSyncAtUtc = "lastSyncAtUtc";

    /// <summary>
    /// Pending remote meta candidates JSON during a meta conflict:
    /// a JSON list of ALL distinct remote candidates (P1 review
    /// M5 — three-way concurrent password changes must not drop
    /// candidates). Older builds wrote a single object; the parser
    /// tolerates both.
    /// </summary>
    public const string PendingMetaJson = "pendingMetaJson";
    public const string PendingMetaGeneration = "pendingMetaGeneration";

    /// <summary>Per-device rollback high-water: <c>highWater:&lt;deviceId&gt;</c> = "generation:sha256hex".</summary>
    public static string HighWater(string deviceId) => "highWater:" + deviceId;

    /// <summary>
    /// Per-device shard summary last merged successfully:
    /// <c>shardCache:&lt;deviceId&gt;</c> (JSON
    /// VaultShardCacheDto). A steady-state round whose listing
    /// ETag matches the cached one skips re-downloading that
    /// shard (contents already merged locally) and synthesizes
    /// its meta candidate/ack from the cache; the own shard is
    /// never skipped. Written only in the same atomic apply as
    /// the merge, so a crashed round re-downloads instead of
    /// stranding records.
    /// </summary>
    public static string ShardCache(string deviceId) => "shardCache:" + deviceId;

    /// <summary>
    /// Collection tree created once ("1"): publish rounds skip
    /// the four MKCOLs. A PUT 404 (server wipe) clears the
    /// assumption, rebuilds, and retries once.
    /// </summary>
    public const string CollectionsReady = "collectionsReady";
}

/// <summary>Everything the engine loads from local storage in one read.</summary>
public sealed record VaultSyncLocalState(
    IReadOnlyList<VaultEntryVersionDto> EntryStates,
    IReadOnlyList<VaultConflictDto> Conflicts,
    IReadOnlyDictionary<string, string> Kv)
{
    public string? Get(string key) => Kv.TryGetValue(key, out var value) ? value : null;

    public long GetInt64(string key, long fallback = 0) =>
        long.TryParse(Get(key), out var value) ? value : fallback;

    public bool Enabled => Get(VaultSyncKeys.Enabled) == "1";
}

/// <summary>
/// One atomic local apply. The store commits entry rows, entry
/// sync states, conflicts, KV and (optionally) vault meta in a
/// single transaction — a crash mid-apply must never leave a row
/// updated without its version state, which would fabricate a
/// spurious concurrent version on the next reconciliation.
/// </summary>
public sealed class VaultSyncApply
{
    /// <summary>Entry rows to upsert (live rows carry the winner blob; tombstone rows are soft-deleted).</summary>
    public List<PasswordEntryRecord> EntryRows { get; init; } = [];

    /// <summary>Entry version states to upsert.</summary>
    public List<VaultEntryVersionDto> EntryStates { get; init; } = [];

    /// <summary>Conflict records to upsert.</summary>
    public List<VaultConflictDto> Conflicts { get; init; } = [];

    /// <summary>KV writes; a null value deletes the key.</summary>
    public Dictionary<string, string?> Kv { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Replacement vault meta (join / adopt remote password change), when set.</summary>
    public PasswordVaultMetaRecord? Meta { get; init; }

    /// <summary>
    /// Destroy-local path: wipe entries, meta and all vault-sync
    /// state before applying the rest (explicit user-confirmed
    /// destruction only — never a sync error path).
    /// </summary>
    public bool WipeVaultFirst { get; init; }
}

/// <summary>
/// Local persistence for vault sync (schema v16 tables
/// VaultSyncEntryState / VaultSyncConflicts / VaultSyncKv).
/// Stores version metadata and inner ciphertext only — the same
/// confidentiality class as the vault tables themselves.
/// </summary>
public interface IVaultSyncLocalStore
{
    Task<VaultSyncLocalState> LoadAsync(CancellationToken cancellationToken = default);

    Task ApplyAsync(VaultSyncApply apply, CancellationToken cancellationToken = default);

    Task SetKvAsync(
        IReadOnlyDictionary<string, string?> values,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Parses the pending meta-conflict candidates out of local
/// state for adjudication surfaces (engine + UI share one
/// parser so the candidate list can never drift between them).
/// </summary>
public static class VaultSyncPendingMeta
{
    public static IReadOnlyList<VaultMetaDto> Candidates(VaultSyncLocalState state)
    {
        var json = state.Get(VaultSyncKeys.PendingMetaJson);
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            if (json.TrimStart().StartsWith('['))
            {
                return JsonSerializer.Deserialize(
                           json, VaultSyncJsonContext.Default.ListVaultMetaDto)
                       ?? [];
            }

            var single = JsonSerializer.Deserialize(
                json, VaultSyncJsonContext.Default.VaultMetaDto);
            return single is null ? [] : [single];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Serialize(IReadOnlyList<VaultMetaDto> candidates) =>
        JsonSerializer.Serialize(
            candidates.ToList(), VaultSyncJsonContext.Default.ListVaultMetaDto);
}
