using System.Text.Json.Serialization;

namespace Shiguang.Core.Sync;

/// <summary>
/// Source-generated JSON metadata for the sync domain (plan §一:
/// all sync serialization goes through a
/// <see cref="JsonSerializerContext"/> so own-code IL2026 stays
/// zero under trimming; no reflection-based JsonSerializer calls
/// for sync DTOs, ever). Every new sync DTO is added here.
/// </summary>
[JsonSerializable(typeof(SyncObjectDescriptor))]
[JsonSerializable(typeof(SyncTombstoneRecord))]
[JsonSerializable(typeof(SyncConflictRecord))]
[JsonSerializable(typeof(SyncResolvedConflictKey))]
[JsonSerializable(typeof(SyncKeyMaterial))]
[JsonSerializable(typeof(SyncLibraryMarker))]
[JsonSerializable(typeof(List<SyncObjectDescriptor>))]
[JsonSerializable(typeof(List<SyncTombstoneRecord>))]
[JsonSerializable(typeof(List<SyncConflictRecord>))]
[JsonSerializable(typeof(List<SyncResolvedConflictKey>))]
[JsonSerializable(typeof(WebDavCredentialBlob))]
[JsonSerializable(typeof(SyncEntryPayload))]
[JsonSerializable(typeof(SyncTemplatePayload))]
[JsonSerializable(typeof(SyncCategoryPayload))]
[JsonSerializable(typeof(SyncDirectoryPayload))]
[JsonSerializable(typeof(SyncBookPayload))]
[JsonSerializable(typeof(SyncSettingPayload))]
[JsonSerializable(typeof(SyncDefaultTemplatePayload))]
[JsonSerializable(typeof(SyncAttachmentRef))]
[JsonSerializable(typeof(SyncAttachmentMetadata))]
[JsonSerializable(typeof(SyncEncryptionInfo))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(List<SyncAttachmentRef>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, System.Text.Json.JsonElement>))]
[JsonSerializable(typeof(SyncV4CommittedVersion))]
[JsonSerializable(typeof(List<SyncV4CommittedVersion>))]
[JsonSerializable(typeof(DiarySnapshotHead))]
[JsonSerializable(typeof(DiarySnapshotIndexEntry))]
[JsonSerializable(typeof(List<DiarySnapshotIndexEntry>))]
[JsonSerializable(typeof(ContentPackV4Loc))]
[JsonSerializable(typeof(ContentSnapshotHeadV4))]
[JsonSerializable(typeof(ContentSnapshotChunkRefV4))]
[JsonSerializable(typeof(List<ContentSnapshotChunkRefV4>))]
[JsonSerializable(typeof(ContentSnapshotIndexChunkV4))]
[JsonSerializable(typeof(ContentSnapshotIndexEntryV4))]
[JsonSerializable(typeof(List<ContentSnapshotIndexEntryV4>))]
[JsonSerializable(typeof(ContentSnapshotCompactionStateV4))]
[JsonSerializable(typeof(ContentSnapshotCoverageStateV4))]
[JsonSerializable(typeof(ContentV4LibraryMarker))]
[JsonSerializable(typeof(ContentV4BaseRef))]
[JsonSerializable(typeof(ContentV4DeltaRef))]
[JsonSerializable(typeof(List<ContentV4DeltaRef>))]
[JsonSerializable(typeof(ContentV4Descriptor))]
[JsonSerializable(typeof(List<ContentV4Descriptor>))]
[JsonSerializable(typeof(ContentRootV4))]
[JsonSerializable(typeof(ContentBaseManifestV4))]
[JsonSerializable(typeof(ContentDeltaManifestV4))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(List<AutoCleanupObservation>))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public sealed partial class SyncJsonContext : JsonSerializerContext;
