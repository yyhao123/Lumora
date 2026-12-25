using System.Text.Json;
using Shiguang.Core.DiaryEncryption;

namespace Shiguang.Core.Sync;

/// <summary>SyncMeta keys (plan §五 B2 + sign-off S3/S4 additions).</summary>
public static class SyncMetaKeys
{
    public const string DeviceId = "deviceId";
    public const string LibraryId = "libraryId";
    public const string Mode = "mode";
    public const string KeyFingerprint = "keyFingerprint";
    public const string ServerBindingFingerprint = "serverBindingFingerprint";
    public const string WrappedKeyGeneration = "wrappedKeyGeneration";
    public const string KeyMaterialDirty = "keyMaterialDirty";
    public const string KeyMaterialBaseGeneration = "keyMaterialBaseGeneration";
    public const string RemoteKeyGenerationSeen = "remoteKeyGenerationSeen";
    public const string PasswordChangedElsewhere = "passwordChangedElsewhere";
    public const string KeyMaterialConflict = "keyMaterialConflict";
    public const string LastHlc = "lastHlc";
    public const string TombstoneHorizon = "tombstoneHorizon";
    public const string ManifestWatermark = "manifestWatermark";
    public const string BackoffUntilUtc = "backoffUntilUtc";
    public const string BackoffAttempt = "backoffAttempt";
    public const string LastSyncAtUtc = "lastSyncAtUtc";
    public const string LastEditAtUtc = "lastEditAtUtc";
    public const string BaselineComplete = "baselineComplete";
    public const string ProbeStrongETags = "probe.strongETags";
    public const string ProbeIfNoneMatchEnforced = "probe.ifNoneMatchEnforced";
    public const string ProbeIfMatchEnforced = "probe.ifMatchEnforced";
    public const string ProbePropFindWorks = "probe.propFindWorks";
    public const string RateLimitWindow = "rateLimitWindowTimestamps";
    public const string GcBlobCandidates = "gcBlobCandidates";

    /// <summary>
    /// Publish-seq stamps: JSON map "type|id" -&gt; "hash:seq"
    /// for versions stamped locally but not yet (or already)
    /// published. Persisted before upload so a retry reuses
    /// the same seq instead of re-stamping a larger one.
    /// </summary>
    public const string PublishSeqStamps = "publishSeqStamps";

    /// <summary>
    /// Pending loser-file GC: JSON map "type|id" -&gt;
    /// comma-joined losing version hashes known at round
    /// start. Persisted until each file is deleted or proven
    /// referenced again, so a failed GC round retries instead
    /// of orphaning the file forever. GC deletes ONLY these
    /// known hashes — never a directory sweep over live
    /// objects, which could delete a concurrent device's
    /// uploaded-but-uncommitted version file.
    /// </summary>
    public const string PendingGcHashes = "pendingGcHashes";

    // B3 wizard/settings state (non-secret; credentials live in
    // custody, never here — M13).
    public const string Enabled = "syncEnabled";
    public const string InsecureHttpAcknowledged = "insecureHttpAcknowledged";

    // Unified single-entry sync (2026-12-19): one master switch for
    // diary + accounting + vault. "1"/"0" once written; absent =
    // pre-upgrade device, derive from the legacy per-line switches
    // (see UnifiedSyncState.Resolve). LegacyLines snapshots which
    // lines were on at migration so they keep running while the
    // one-time unified disclosure is still owed for the rest.
    public const string UnifiedEnabled = "unifiedSyncEnabled";
    public const string UnifiedDisclosureAcknowledged = "unifiedSyncDisclosureAck";
    public const string UnifiedLegacyLines = "unifiedSyncLegacyLines";

    /// <summary>
    /// "1" while the server holds a vault this device has not
    /// joined yet (master-password verification still owed).
    /// Set when a diary join / master enable detects the server
    /// vault, cleared once the vault line joins (or the server
    /// vault is gone). Persisted so the sync center keeps
    /// reminding instead of silently leaving the vault unsynced
    /// (2026-12-21: factory-reset join synced diary+accounting
    /// but not the vault, with no hint anywhere).
    /// </summary>
    public const string VaultJoinPending = "vaultJoinPending";
    public const string ClockSkewMinutes = "clockSkewMinutes";

    public static string UploadedBytesMonth(string yearMonth) => "uploadedBytes:" + yearMonth;

    public static string ShardWatermark(string libraryId, string shardDeviceId) =>
        $"shardWatermark:{libraryId}:{shardDeviceId}";

    /// <summary>
    /// Monotonic set of shard device ids ever seen in this
    /// library (shards are never deleted, retired included).
    /// Enumeration omitting a known shard means a stale
    /// PROPFIND listing — the round must abort retryably
    /// instead of adjudicating/writing/GC-ing over a partial
    /// view (M2 review).
    /// </summary>
    public static string KnownShards(string libraryId) =>
        $"knownShards:{libraryId}";
}

/// <summary>
/// One attachment ciphertext object a local version references
/// (stage 2): the random server object id, plus the plaintext
/// content hash under which a pre-stage-2 plaintext object may
/// still sit on the server — queued for deletion once the
/// encrypted replacement is committed. The hash itself never
/// leaves the device in the new format.
/// </summary>
public sealed record SyncAttachmentObjectRef(string ObjectId, string? LegacyContentHash);

/// <summary>One missing attachment file, surfaced on the sync status page (never silently skipped).</summary>
public sealed record SyncMissingAttachment(
    Guid EntryId, Guid AttachmentId, string FileName, string? ContentHash);

/// <summary>
/// A local sync object after baseline/reconciliation/hash
/// preparation: everything the engine needs to classify,
/// adjudicate and push without touching the database again.
/// Version-file bytes are built from the raw stored row
/// (envelope verbatim, freeze 5).
/// </summary>
public sealed record LocalSyncObject
{
    public required string ObjectType { get; init; }
    public required string ObjectId { get; init; }
    public required string SemanticHash { get; init; }
    public string? LastSyncedHash { get; init; }
    public string? ParentHash { get; init; }
    public long EditHlc { get; init; }

    /// <summary>Publish-order stamp assigned by the engine before first publish; 0 = unstamped.</summary>
    public long PublishSeq { get; init; }
    public string DeviceId { get; init; } = "";
    public bool Dirty { get; init; }
    public bool Deleted { get; init; }
    public string? DisplayUpdatedAt { get; init; }

    /// <summary>Inline payload for category/book/setting; null = cleared setting version.</summary>
    public JsonElement? InlinePayload { get; init; }

    /// <summary>Version-file bytes for entry/template.</summary>
    public byte[]? VersionFileBytes { get; init; }

    /// <summary>Attachment ciphertext objects this version references (upload set).</summary>
    public IReadOnlyList<SyncAttachmentObjectRef> AttachmentObjects { get; init; } = [];

    public string? Title { get; init; }

    public SyncObjectDescriptor ToDescriptor() => new()
    {
        ObjectType = ObjectType,
        ObjectId = ObjectId,
        SemanticHash = SemanticHash,
        ParentHash = ParentHash,
        DeviceId = DeviceId,
        EditHlc = EditHlc,
        PublishSeq = PublishSeq,
        Deleted = Deleted,
        DisplayUpdatedAt = DisplayUpdatedAt,
        Payload = InlinePayload,
    };
}

/// <summary>Progress of the lazy baseline scan (batched, interruptible, resumable).</summary>
public sealed record SyncBaselineProgress(int Processed, int Total, string Stage);

/// <summary>Result of preparing local objects for a sync round.</summary>
public sealed record SyncPrepareResult(
    IReadOnlyList<LocalSyncObject> Objects,
    IReadOnlyList<SyncMissingAttachment> MissingAttachments,
    int ReconciledDirtyCount);

/// <summary>
/// The local storage surface the sync engine drives. The
/// production implementation is the SQLite raw store in
/// Shiguang.Infrastructure: it reads raw rows to build DTOs
/// and applies pulled DTOs with single-transaction raw
/// upserts — never through SaveAsync, never through the
/// journal (freeze 5, no echo loop).
/// </summary>
public interface ISyncLocalStore
{
    /// <summary>Rows still plaintext (Encryption=0); sync may only open when this is 0 (gate, M4).</summary>
    Task<int> CountPlaintextRowsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// DeviceId with anti-drift (M14): SyncMeta value checked
    /// against the no-backup-directory copy; a mismatch (whole
    /// database copied/restored to a new device) regenerates
    /// the id so the copy joins as a new device and never
    /// writes the old device's shard.
    /// </summary>
    Task<string> EnsureDeviceIdAsync(
        string noBackupDirectory, CancellationToken cancellationToken = default);

    Task<string?> GetMetaAsync(string key, CancellationToken cancellationToken = default);

    Task SetMetaAsync(string key, string? value, CancellationToken cancellationToken = default);

    /// <summary>Dirty-object count for the 待同步 N 项 display (works while locked).</summary>
    Task<int> PendingCountAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Pending composition for diagnostics: "objectType/changeKind"
    /// → count. Counts and kinds only, never ids or content, so
    /// a stuck 待同步 can be classified from the exported log in
    /// one round (2026-12-20: 10 项一直同步不成功）.
    /// </summary>
    Task<IReadOnlyDictionary<string, int>> PendingBreakdownAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, int>>(
            new Dictionary<string, int>());

    /// <summary>
    /// Lazy baseline + reconciliation scan + dirty-hash
    /// recomputation + payload preparation, unlocked session
    /// required. The reconciliation scan is local O(N)
    /// metadata-fingerprint work with zero network requests
    /// (M11); it re-dirties anything written around the
    /// journal (old build on a v14 database, future write
    /// paths that miss a hook).
    /// </summary>
    Task<SyncPrepareResult> PrepareAsync(
        IDiaryEncryptionSession session,
        string deviceId,
        IProgress<SyncBaselineProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Incremental dirty-only prepare: reads ONLY rows flagged <c>Dirty = 1</c>
    /// in <c>SyncState</c> (plus their own tags/attachments), bounded by
    /// <paramref name="maxCount"/>, so a single edit in a 100k library never
    /// performs a full-table scan.
    /// </summary>
    Task<SyncPrepareResult> PrepareDirtyAsync(
        IDiaryEncryptionSession session,
        string deviceId,
        int maxCount = 500,
        CancellationToken cancellationToken = default) =>
        PrepareAsync(session, deviceId, progress: null, cancellationToken);

    /// <summary>
    /// Targeted <c>SyncState</c> lookup for the given <c>(ObjectType, ObjectId)</c>
    /// keys only (avoids loading all 100k rows on incremental rounds).
    /// </summary>
    async Task<IReadOnlyList<SyncStateSnapshot>> LoadSyncStatesForKeysAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var keySet = keys.ToHashSet();
        var all = await LoadSyncStatesAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(s => keySet.Contains((s.ObjectType, s.ObjectId))).ToList();
    }

    /// <summary>
    /// Targeted <c>SyncTombstones</c> lookup for the given keys only.
    /// </summary>
    async Task<IReadOnlyList<SyncTombstoneRecord>> LoadTombstonesForKeysAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return [];
        }

        var keySet = keys.ToHashSet();
        var all = await LoadTombstonesAsync(cancellationToken).ConfigureAwait(false);
        return all.Where(t => keySet.Contains((t.ObjectType, t.ObjectId))).ToList();
    }

    Task<IReadOnlyList<SyncTombstoneRecord>> LoadTombstonesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies one pulled object in a single transaction: raw
    /// upsert of the domain row(s) + SyncState baseline =
    /// descriptor hash, dirty cleared. Attachment ciphertext
    /// blobs (keyed by random object id) are written to the entry
    /// folder inside the same logical step — they land as
    /// ciphertext, never plaintext. Never journals, never
    /// re-encrypts.
    /// </summary>
    Task ApplyRemoteObjectAsync(
        SyncObjectDescriptor descriptor,
        byte[]? versionFileBytes,
        IReadOnlyDictionary<string, byte[]> attachmentBlobs,
        IDiaryEncryptionSession session,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a terminal tombstone locally: deletes the domain
    /// row(s), records the tombstone, drops the SyncState row.
    /// For a category, referencing entries get CategoryId=null
    /// and are re-dirtied (returned ids); for a template, a
    /// default pointer at it is cleared. Attachment blob
    /// hashes of a deleted entry are queued for GC.
    /// </summary>
    Task<IReadOnlyList<Guid>> ApplyTombstoneAsync(
        SyncTombstoneRecord tombstone, CancellationToken cancellationToken = default);

    /// <summary>Records tombstones learned from the manifest without applying (already absent locally).</summary>
    Task RecordTombstonesAsync(
        IReadOnlyList<SyncTombstoneRecord> tombstones,
        CancellationToken cancellationToken = default);

    /// <summary>Advances baselines after a manifest commit (push/converge alignment).</summary>
    Task MarkSyncedAsync(
        IReadOnlyList<SyncObjectDescriptor> descriptors,
        CancellationToken cancellationToken = default);

    Task RecordConflictsAsync(
        IReadOnlyList<SyncConflictRecord> conflicts,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncConflictRecord>> LoadConflictsAsync(
        CancellationToken cancellationToken = default);

    Task RemoveConflictsAsync(
        IReadOnlyList<SyncResolvedConflictKey> keys,
        CancellationToken cancellationToken = default);

    /// <summary>Drops local tombstones the manifest horizon has passed.</summary>
    Task PruneTombstonesAsync(
        IReadOnlyList<SyncTombstoneRecord> expired,
        CancellationToken cancellationToken = default);

    /// <summary>Local wrapped-key material for the manifest (freeze 3), or null before setup.</summary>
    Task<SyncKeyMaterial?> GetLocalKeyMaterialAsync(
        string deviceId, long generation, CancellationToken cancellationToken = default);

    /// <summary>Attachment object ids referenced by live local rows (blob GC reference set).</summary>
    Task<IReadOnlySet<string>> GetReferencedAttachmentObjectIdsAsync(
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> GetGcBlobCandidatesAsync(
        CancellationToken cancellationToken = default);

    Task ClearGcBlobCandidatesAsync(
        IReadOnlyList<string> hashes, CancellationToken cancellationToken = default);

    /// <summary>
    /// P2-C: rebuilds version-file bytes for the requested
    /// entry/template descriptors from local rows (envelope
    /// verbatim, exactly as a push would serialize them), for
    /// packing into the diary bootstrap snapshot. Only objects
    /// whose local semantic hash still equals the descriptor
    /// are returned; anything else is omitted and the snapshot
    /// simply covers fewer objects. Default: unsupported
    /// (snapshot generation then covers only bytes the engine
    /// already holds).
    /// </summary>
    Task<IReadOnlyDictionary<(string ObjectType, string ObjectId), byte[]>>
        ExportVersionFileBytesAsync(
            IReadOnlyList<SyncObjectDescriptor> descriptors,
            IDiaryEncryptionSession session,
            string deviceId,
            CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<(string, string), byte[]>>(
            new Dictionary<(string, string), byte[]>());

    /// <summary>
    /// Reads one attachment's SGATT ciphertext bytes verbatim by
    /// random object id (stage 2 wire format); null when the local
    /// row/file is missing or not encrypted. Never returns plaintext.
    /// </summary>
    Task<byte[]?> ReadAttachmentBlobAsync(
        string objectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Queues server attachment objects for GC deletion. Candidates
    /// are random object ids, or <c>legacy:{contentHash}</c> for a
    /// pre-stage-2 plaintext object whose encrypted replacement has
    /// been uploaded. Deletion is budget-limited and best-effort.
    /// </summary>
    Task QueueGcBlobCandidatesAsync(
        IReadOnlyList<string> candidates, CancellationToken cancellationToken = default);

    /// <summary>
    /// Expired-device resolution (M10): kept objects reset to
    /// never-synced (baseline cleared, dirty) so they re-upload
    /// as new; discarded entries move to the local recycle bin
    /// with sync suppression, discarded small objects are
    /// deleted locally. Nothing is silently uploaded or
    /// silently dropped — this runs only on explicit
    /// confirmation (B3 UI).
    /// </summary>
    Task ResolveExpiredObjectsAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> keep,
        IReadOnlyList<(string ObjectType, string ObjectId)> discard,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncMissingAttachment>> GetMissingAttachmentsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// All SyncState rows, for reconciliation of objects whose
    /// domain row vanished around the journal (old build
    /// deleting on a v14 database): a baseline with no local
    /// row is a local deletion the engine turns into a
    /// tombstone instead of resurrecting from the manifest.
    /// </summary>
    Task<IReadOnlyList<SyncStateSnapshot>> LoadSyncStatesAsync(
        CancellationToken cancellationToken = default);

    // ---- B3 join / adjudication surface ----

    /// <summary>Local library inventory for the join four-way decision (freeze 3).</summary>
    Task<SyncLocalInventory> GetLocalInventoryAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Display summaries (title/name) for suspected-deleted and conflict rows.</summary>
    Task<IReadOnlyList<SyncObjectSummary>> DescribeObjectsAsync(
        IReadOnlyList<(string ObjectType, string ObjectId)> objects,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 异钥三选一「导出后清空本地加入」的清空半步: deletes every
    /// syncable local object (entries incl. recycle bin,
    /// attachments, tags, user templates, categories,
    /// whitelisted settings + default-template pointer) and all
    /// sync bookkeeping/binding. The book row, nickname,
    /// reminders, vault and reader data are untouched. The
    /// caller exports first and joins immediately after; the
    /// diary key material is replaced by the join itself.
    /// </summary>
    Task ClearLocalLibraryAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Drops every SyncState baseline (server wiped / rebind):
    /// the next round's baseline scan re-derives hashes and
    /// uploads as never-synced. Tombstones/conflicts of the old
    /// library are dropped with them.
    /// </summary>
    Task ClearSyncBaselinesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a conflict loser's content locally as a NEW
    /// version on top of the winner (freeze 4: 保留输家走新版本
    /// 正常推送）: raw-apply like a pull, but the baseline is
    /// the winner hash and the row is dirty, so the next round
    /// fast-forward-pushes it. For a copy, the caller passes a
    /// fresh object id with baseline/parent null (never-synced).
    /// </summary>
    Task ApplyResolutionObjectAsync(
        SyncObjectDescriptor descriptor,
        byte[]? versionFileBytes,
        IReadOnlyDictionary<string, byte[]> attachmentBlobs,
        IDiaryEncryptionSession session,
        string? baselineHash,
        string? parentHash,
        CancellationToken cancellationToken = default);
}

/// <summary>Local counts the join wizard shows and decides on.</summary>
public sealed record SyncLocalInventory(
    int EntryCount,
    int RecycleBinCount,
    int TemplateCount,
    int CategoryCount,
    bool HasWhitelistedSettings)
{
    /// <summary>Freeze 3 case 2: no entries at all (recycle bin included).</summary>
    public bool IsEmptyBook => EntryCount == 0 && RecycleBinCount == 0;

    /// <summary>Anything syncable the empty-book join would retain and upload.</summary>
    public bool HasRetainedObjects =>
        TemplateCount > 0 || CategoryCount > 0 || HasWhitelistedSettings;
}

/// <summary>One object's display identity for wizard/adjudication lists.</summary>
public sealed record SyncObjectSummary(
    string ObjectType,
    string ObjectId,
    string? Title,
    string? Detail);

/// <summary>One SyncState row as the engine sees it.</summary>
public sealed record SyncStateSnapshot(
    string ObjectType, string ObjectId, string? SemanticHash,
    string? LastSyncedHash, bool Dirty, string? ChangeKind);

/// <summary>
/// Wraps a transport with the request gate: every request
/// acquires with the caller's cancellation token (B1 review
/// deviation 2 — the engine must pass its token and surface
/// the waiting state). Used when the engine owns gating; the
/// production adapter gates internally with the same gate
/// instance, in which case the engine does not wrap (one
/// budget spend per request, never two).
/// </summary>
public sealed class GatedWebDavClient(IWebDavClient inner, IWebDavRequestGate gate) : IWebDavClient
{
    private readonly IWebDavClient _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly IWebDavRequestGate _gate = gate ?? throw new ArgumentNullException(nameof(gate));

    public string ServerBindingFingerprint => _inner.ServerBindingFingerprint;

    public async Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.GetBoundedAsync(path, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.GetAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WebDavPutResult> PutAsync(
        string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
        string? contentType = null, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.PutAsync(path, content, condition, contentType, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await _inner.DeleteAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        await _inner.CreateCollectionAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.ListAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default)
    {
        using var lease = await _gate.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await _inner.HeadAsync(path, cancellationToken).ConfigureAwait(false);
    }
}
