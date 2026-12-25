using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiguang.Core.Sync;

/// <summary>Status values for <c>SyncPendingApplies</c>.</summary>
public static class SyncV4PendingStatus
{
    public const string Pending = "pending";
    public const string Downloading = "downloading";
    public const string Done = "done";
    public const string Superseded = "superseded";

    public const string EmptyBatchObjectType = "__batch__";
    public const string EmptyBatchObjectId = "__empty__";
}

/// <summary>Status values for <c>SyncCommitIntents</c>.</summary>
public static class SyncV4IntentStatus
{
    /// <summary>Persisted BEFORE any remote attachment or body PUT (no fabricated loc or root yet).</summary>
    public const string Preparing = "preparing";
    /// <summary>All body packs/standalone objects confirmed via read-back; delta/root not yet written.</summary>
    public const string BodiesUploaded = "bodies_uploaded";
    public const string Prepared = "prepared";
    public const string DeltaUploaded = "delta_uploaded";
    public const string RootPublished = "root_published";
    public const string Acked = "acked";
}

/// <summary>Computes the isolated V4 ContextKey (§9).</summary>
public static class SyncV4ContextKey
{
    public static string Compute(string serverBindingFingerprint, string libraryId, string keyFingerprint) =>
        SyncKeyDerivation.Sha256Hex(
            Encoding.UTF8.GetBytes($"{serverBindingFingerprint}|{libraryId}|{keyFingerprint}"));
}

/// <summary>One row from <c>SyncRemoteDevices</c>.</summary>
public sealed record SyncV4RemoteDeviceState(
    string ContextKey,
    string DeviceId,
    long ObservedRootRev,
    string? ObservedRootSha256,
    long ObservedDeltaSeq,
    long AppliedRootRev,
    int AppliedBaseGen,
    long AppliedDeltaSeq,
    bool Retired,
    string UpdatedAtUtc);

/// <summary>One candidate row in <c>SyncRemoteCandidates</c>.</summary>
public sealed record SyncV4CandidateRow(
    string ContextKey,
    string DeviceId,
    string ObjectType,
    string ObjectId,
    int BaseGen,
    long SourceDeltaSeq,
    string SemanticHash,
    string? ParentHash,
    long PublishSeq,
    long EditHlc,
    bool Deleted,
    bool IsTombstone,
    string? LocJson,
    string? PayloadJson,
    string? AncJson,
    string? ExtJson,
    string? SnapPackSha = null,
    string? SnapChunkSha = null)
{
    public ContentPackV4Loc? ParseLocation()
    {
        if (string.IsNullOrEmpty(LocJson))
        {
            return null;
        }

        return JsonSerializer.Deserialize(LocJson, SyncJsonContext.Default.ContentPackV4Loc);
    }

    public SyncObjectDescriptor ToSyncDescriptor()
    {
        Dictionary<string, JsonElement>? ext = null;
        if (!string.IsNullOrEmpty(ExtJson))
        {
            ext = JsonSerializer.Deserialize(ExtJson, SyncJsonContext.Default.DictionaryStringJsonElement);
        }

        if (!string.IsNullOrEmpty(AncJson))
        {
            var anc = JsonSerializer.Deserialize(AncJson, SyncJsonContext.Default.ListString);
            if (anc is { Count: > 0 })
            {
                ext ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                ext[SyncMergeCore.AncestorChainExtensionKey] =
                    JsonSerializer.SerializeToElement(anc, SyncJsonContext.Default.ListString);
            }
        }

        JsonElement? payload = null;
        if (!string.IsNullOrEmpty(PayloadJson))
        {
            using var doc = JsonDocument.Parse(PayloadJson);
            payload = doc.RootElement.Clone();
        }

        return new SyncObjectDescriptor
        {
            ObjectType = ObjectType,
            ObjectId = ObjectId,
            SemanticHash = SemanticHash,
            ParentHash = ParentHash,
            DeviceId = DeviceId,
            EditHlc = EditHlc,
            Deleted = Deleted,
            Payload = payload,
            // ExtensionData BEFORE PublishSeq: the PublishSeq
            // init setter stores seq inside ExtensionData, and
            // assigning ExtensionData afterwards would wipe it
            // (arbitration then compares seq=0 for everyone).
            ExtensionData = ext,
            PublishSeq = PublishSeq,
        };
    }

    public SyncTombstoneRecord ToTombstoneRecord() => new()
    {
        ObjectType = ObjectType,
        ObjectId = ObjectId,
        LastHash = SemanticHash.Length > 0 ? SemanticHash : null,
        DeletedHlc = EditHlc,
        DeviceId = DeviceId,
    };

    public ContentV4Descriptor ToV4Descriptor() =>
        ContentV4Descriptor.FromSyncDescriptor(ToSyncDescriptor(), ParseLocation());

    public static SyncV4CandidateRow FromDescriptor(
        string contextKey,
        string deviceId,
        int baseGen,
        long sourceDeltaSeq,
        ContentV4Descriptor descriptor) => new(
        contextKey,
        deviceId,
        descriptor.ObjectType,
        descriptor.ObjectId,
        baseGen,
        sourceDeltaSeq,
        descriptor.SemanticHash,
        descriptor.ParentHash,
        descriptor.PublishSeq,
        descriptor.EditHlc,
        descriptor.Deleted,
        IsTombstone: false,
        LocJson: descriptor.Location is null
            ? null
            : JsonSerializer.Serialize(descriptor.Location, SyncJsonContext.Default.ContentPackV4Loc),
        PayloadJson: descriptor.Payload?.GetRawText(),
        AncJson: descriptor.Ancestors is { Count: > 0 }
            ? JsonSerializer.Serialize(descriptor.Ancestors, SyncJsonContext.Default.ListString)
            : null,
        ExtJson: descriptor.Extension is { Count: > 0 }
            ? JsonSerializer.Serialize(descriptor.Extension, SyncJsonContext.Default.DictionaryStringJsonElement)
            : null);

    public static SyncV4CandidateRow FromTombstone(
        string contextKey,
        string deviceId,
        int baseGen,
        long sourceDeltaSeq,
        SyncTombstoneRecord tombstone) => new(
        contextKey,
        deviceId,
        tombstone.ObjectType,
        tombstone.ObjectId,
        baseGen,
        sourceDeltaSeq,
        tombstone.LastHash ?? "",
        ParentHash: null,
        PublishSeq: 0,
        tombstone.DeletedHlc,
        Deleted: true,
        IsTombstone: true,
        LocJson: null,
        PayloadJson: null,
        AncJson: null,
        ExtJson: null);
}

/// <summary>One row from <c>SyncPendingApplies</c>.</summary>
public sealed record SyncV4PendingApplyRow(
    string ContextKey,
    string DeviceId,
    string ObjectType,
    string ObjectId,
    long SourceDeltaSeq,
    string? TargetHash,
    bool IsTombstone,
    string Status,
    int RetryCount,
    string? LastErrorKind);

/// <summary>One exact version recorded inside a commit intent for conditional confirmation.</summary>
public sealed record SyncV4CommittedVersion
{
    [JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonPropertyName("h")] public string SemanticHash { get; init; } = "";
    [JsonPropertyName("p")] public string? ParentHash { get; init; }
    [JsonPropertyName("hlc")] public long EditHlc { get; init; }
    [JsonPropertyName("seq")] public long PublishSeq { get; init; }
    [JsonPropertyName("d")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("tomb")] public bool IsTombstone { get; init; }

    public SyncObjectDescriptor ToDescriptor() => new()
    {
        ObjectType = ObjectType,
        ObjectId = ObjectId,
        SemanticHash = SemanticHash,
        ParentHash = ParentHash,
        EditHlc = EditHlc,
        PublishSeq = PublishSeq,
        DeviceId = DeviceId,
    };
}

/// <summary>One row from <c>SyncCommitIntents</c>.</summary>
public sealed record SyncV4CommitIntentRow(
    string ContextKey,
    string IntentId,
    string DeviceId,
    long PrevRootRev,
    string? PrevRootSha256,
    long TargetRootRev,
    long TargetDeltaSeq,
    int BaseGen,
    string CommittedVersionsJson,
    string? StagedDeltaPath,
    string StagedRootPath,
    string? StagedBasePath,
    string? DeltaSha256,
    string RootSha256,
    string? BaseSha256,
    string Status,
    string CreatedAtUtc,
    string UpdatedAtUtc,
    string? PhaseJson = null)
{
    public IReadOnlyList<SyncV4CommittedVersion> ParseCommittedVersions() =>
        string.IsNullOrEmpty(CommittedVersionsJson)
            ? []
            : JsonSerializer.Deserialize(
                CommittedVersionsJson, SyncJsonContext.Default.ListSyncV4CommittedVersion) ?? [];
}

/// <summary>One pending standalone entry/template waiting to be packed into a cumulative snapshot.</summary>
public sealed record SyncV4SnapshotUncoveredRow(
    string ContextKey,
    string DeviceId,
    string ObjectType,
    string ObjectId,
    string SemanticHash,
    string? LocJson,
    string UpdatedAtUtc);

/// <summary>
/// Narrow persistence contract for V4 content sync engine state (§9.1).
/// Implementations isolate all records strictly by <c>ContextKey</c>.
/// </summary>
public interface ISyncV4LocalStore
{
    /// <summary>Idempotently creates the 5 V4 tables and indexes without altering existing data.</summary>
    Task EnsureSchemaAsync(CancellationToken cancellationToken = default);

    /// <summary>Resets any orphaned <c>downloading</c> pending rows left over from a crash back to <c>pending</c>.</summary>
    Task<int> RecoverStuckDownloadingAsync(string contextKey, CancellationToken cancellationToken = default);

    Task<SyncV4RemoteDeviceState?> GetRemoteDeviceAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncV4RemoteDeviceState>> ListRemoteDevicesAsync(
        string contextKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically replaces a device's base candidates for <paramref name="baseGen"/>,
    /// computes vanished candidate keys (vanished != deleted!), enqueues changed + vanished
    /// keys into <c>SyncPendingApplies</c>, and updates Observed watermark.
    /// </summary>
    Task ReplaceBaseCandidatesAndEnqueueAsync(
        string contextKey,
        string deviceId,
        int baseGen,
        long baseSeq,
        long targetRootRev,
        string targetRootSha256,
        bool retired,
        IReadOnlyList<SyncV4CandidateRow> baseCandidates,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically upserts delta candidates, marks older pending rows for the same
    /// <c>(deviceId, objectType, objectId)</c> as superseded, enqueues new pending rows
    /// (or an empty-batch sentinel if the batch has no changes), and advances Observed watermark.
    /// </summary>
    Task ApplyDeltaBatchAndEnqueueAsync(
        string contextKey,
        string deviceId,
        int baseGen,
        long deltaSeq,
        long targetRootRev,
        string targetRootSha256,
        bool retired,
        IReadOnlyList<SyncV4CandidateRow> deltaCandidates,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the observed root revision/sha when the root changes without new deltas.</summary>
    Task UpdateObservedRootAsync(
        string contextKey,
        string deviceId,
        long rootRev,
        string rootSha256,
        bool retired,
        CancellationToken cancellationToken = default);

    Task<bool> HasPendingAppliesAsync(string contextKey, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<SyncV4PendingApplyRow>> LoadPendingAppliesAsync(
        string contextKey, int limit, CancellationToken cancellationToken = default);

    Task MarkPendingDownloadingAsync(
        IReadOnlyList<SyncV4PendingApplyRow> rows, CancellationToken cancellationToken = default);

    Task RecordPendingFailureAsync(
        SyncV4PendingApplyRow row, string errorKind, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically marks one pending apply as <c>done</c> and advances <c>AppliedDeltaSeq</c>
    /// only across contiguous completed batches (never skipping an incomplete earlier batch).
    /// </summary>
    Task CompletePendingAndAdvanceWatermarkAsync(
        SyncV4PendingApplyRow row, CancellationToken cancellationToken = default);

    /// <summary>Loads all authored candidates across all devices for the specified object keys only.</summary>
    Task<IReadOnlyList<SyncV4CandidateRow>> LoadCandidatesForKeysAsync(
        string contextKey,
        IReadOnlyList<(string ObjectType, string ObjectId)> keys,
        CancellationToken cancellationToken = default);

    /// <summary>Loads all authored candidates owned by one device (used when rebuilding own base manifest).</summary>
    Task<IReadOnlyList<SyncV4CandidateRow>> LoadDeviceCandidatesAsync(
        string contextKey,
        string deviceId,
        CancellationToken cancellationToken = default);

    Task<SyncV4CommitIntentRow?> LoadPendingIntentAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default);

    Task SaveCommitIntentAsync(SyncV4CommitIntentRow intent, CancellationToken cancellationToken = default);

    Task UpdateCommitIntentStatusAsync(
        string contextKey, string intentId, string status, CancellationToken cancellationToken = default);

    Task UpdateCommitIntentPhaseAsync(
        string contextKey, string intentId, string status, string? phaseJson, CancellationToken cancellationToken = default) =>
        UpdateCommitIntentStatusAsync(contextKey, intentId, status, cancellationToken);

    Task ClearAcknowledgedIntentsAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default);

    /// <summary>Creates a SQLite-backed <see cref="IContentSnapshotV4StateStore"/> scoped to the given context.</summary>
    IContentSnapshotV4StateStore CreateSnapshotStateStore(
        string contextKey, string bindingFingerprint, string keyFingerprint);

    /// <summary>Re-enqueues a specific remote candidate key into <c>SyncPendingApplies</c> after conflict re-arbitration.</summary>
    Task EnqueuePendingKeyAsync(
        string contextKey,
        string deviceId,
        string objectType,
        string objectId,
        long sourceDeltaSeq,
        string? targetHash,
        bool isTombstone,
        CancellationToken cancellationToken = default);

    /// <summary>Records newly published standalone body objects waiting for cumulative snapshot packing (and removes invalidated/tombstoned keys).</summary>
    Task RecordSnapshotUncoveredAsync(
        string contextKey,
        string deviceId,
        IReadOnlyList<SyncV4SnapshotUncoveredRow> upserts,
        IReadOnlyList<(string ObjectType, string ObjectId)> removals,
        CancellationToken cancellationToken = default);

    /// <summary>Counts currently uncovered standalone versions queued for snapshot packing.</summary>
    Task<int> CountSnapshotUncoveredAsync(
        string contextKey, string deviceId, CancellationToken cancellationToken = default);

    /// <summary>Loads a bounded batch of uncovered standalone versions queued for snapshot packing.</summary>
    Task<IReadOnlyList<SyncV4SnapshotUncoveredRow>> LoadSnapshotUncoveredAsync(
        string contextKey, string deviceId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Removes covered items ONLY if their recorded <c>SemanticHash</c> still matches (preserves concurrent newer edits).</summary>
    Task ClearSnapshotUncoveredAsync(
        string contextKey,
        string deviceId,
        IReadOnlyList<(string ObjectType, string ObjectId, string SemanticHash)> covered,
        CancellationToken cancellationToken = default);
}
