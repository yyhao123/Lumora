using System.Text.Json.Serialization;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;

namespace Shiguang.Core.VaultSync;

/// <summary>
/// Server layout for vault sync (decision pack 2026-12-17, P1):
/// under the SAME WebDAV root as diary sync, in its own
/// <c>vault/</c> subtree, one snapshot shard per device —
/// <c>shiguang-sync/vault/v1/shards/&lt;deviceId&gt;.json</c>.
/// Each shard is single-writer (its device), so no conditional
/// write is needed on servers that ignore If-Match （坚果云）.
/// </summary>
public static class VaultSyncLayout
{
    public const string Root = SyncLayout.Root + "/vault";
    public const string V1Directory = Root + "/v1";
    public const string ShardsDirectory = V1Directory + "/shards";

    public static string ShardPath(string deviceId) =>
        $"{ShardsDirectory}/{deviceId}.json";
}

/// <summary>Wire format identifier written into every shard header.</summary>
public static class VaultSyncFormat
{
    public const string ShardV1 = "shiguang-vault-sync/v1";
}

/// <summary>
/// The vault key material as it travels in a shard's plaintext
/// header. This is exactly the local <c>PasswordVaultMeta</c> row:
/// KDF parameters + wrapped vault key + verification blob. It is
/// NOT secret-free — anyone holding it can offline-guess the
/// master password at Argon2id cost (the enable-flow disclosure
/// says so plainly). It contains nothing that decrypts by itself.
/// </summary>
public sealed class VaultMetaDto
{
    public int FormatVersion { get; set; }
    public string KdfParameters { get; set; } = string.Empty;
    public byte[] WrappedVaultKey { get; set; } = [];
    public byte[] VerificationBlob { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public static VaultMetaDto FromRecord(PasswordVaultMetaRecord meta) => new()
    {
        FormatVersion = meta.FormatVersion,
        KdfParameters = meta.KdfParameters,
        WrappedVaultKey = meta.WrappedVaultKey,
        VerificationBlob = meta.VerificationBlob,
        CreatedAt = meta.CreatedAt,
        UpdatedAt = meta.UpdatedAt,
    };

    public PasswordVaultMetaRecord ToRecord() => new(
        FormatVersion, KdfParameters, WrappedVaultKey, VerificationBlob, CreatedAt, UpdatedAt);
}

/// <summary>
/// One version of one vault entry, as carried inside the encrypted
/// snapshot payload. <see cref="CipherBlob"/> is the entry's inner
/// AES-256-GCM blob copied verbatim — sync never re-encrypts entry
/// content. Tombstones (<see cref="Deleted"/>) carry an empty blob
/// and are retained forever (decision pack §2: no 90-day回收）.
/// Ancestry (<see cref="ParentVersionId"/> + <see cref="Ancestors"/>)
/// is what distinguishes a sequential edit (fast-forward) from a
/// concurrent edit (conflict copy). <see cref="LogicalClock"/> is a
/// per-vault Lamport clock — wall-clock time never adjudicates.
/// </summary>
public sealed class VaultEntryVersionDto
{
    public Guid EntryId { get; set; }
    public string EntryType { get; set; } = string.Empty;
    public byte[] CipherBlob { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool Deleted { get; set; }
    public string VersionId { get; set; } = string.Empty;
    public string? ParentVersionId { get; set; }
    public List<string> Ancestors { get; set; } = [];
    public long LogicalClock { get; set; }
    public string DeviceId { get; set; } = string.Empty;

    public VaultEntryVersionDto Clone() => new()
    {
        EntryId = EntryId,
        EntryType = EntryType,
        CipherBlob = CipherBlob.ToArray(),
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
        Deleted = Deleted,
        VersionId = VersionId,
        ParentVersionId = ParentVersionId,
        Ancestors = [.. Ancestors],
        LogicalClock = LogicalClock,
        DeviceId = DeviceId,
    };

    /// <summary>True when <paramref name="other"/> is this version or one of its ancestors.</summary>
    public bool DescendsFrom(VaultEntryVersionDto other) =>
        VersionId == other.VersionId || Ancestors.Contains(other.VersionId);
}

public enum VaultConflictKind
{
    /// <summary>Two devices edited the same entry concurrently; loser kept as a copy.</summary>
    ConcurrentEdit,

    /// <summary>One device deleted while another edited; the edit won, user is told.</summary>
    DeleteVsEdit,
}

public enum VaultConflictState
{
    Unresolved,
    ResolvedKeepWinner,
    ResolvedKeepLoser,

    /// <summary>Auto-cleared: loser became an ancestor of the winner, or trivially equal.</summary>
    Superseded,
}

/// <summary>
/// A retained conflict copy. Travels inside every snapshot payload
/// so the conflict inbox is consistent across devices; resolution
/// state propagates the same way (resolved beats unresolved).
/// The loser version is carried whole (its blob is inner
/// ciphertext, same protection as a live entry).
/// </summary>
public sealed class VaultConflictDto
{
    public string ConflictId { get; set; } = string.Empty;
    public Guid EntryId { get; set; }
    public VaultConflictKind Kind { get; set; }
    public string WinnerVersionId { get; set; } = string.Empty;
    public VaultEntryVersionDto Loser { get; set; } = new();
    public long DetectedLogicalClock { get; set; }
    public VaultConflictState State { get; set; } = VaultConflictState.Unresolved;
    public string? ResolutionDeviceId { get; set; }
    public long ResolvedLogicalClock { get; set; }

    public VaultConflictDto Clone() => new()
    {
        ConflictId = ConflictId,
        EntryId = EntryId,
        Kind = Kind,
        WinnerVersionId = WinnerVersionId,
        Loser = Loser.Clone(),
        DetectedLogicalClock = DetectedLogicalClock,
        State = State,
        ResolutionDeviceId = ResolutionDeviceId,
        ResolvedLogicalClock = ResolvedLogicalClock,
    };
}

/// <summary>
/// The encrypted part of a shard: the publishing device's whole
/// merged view (entry versions incl. tombstones, conflict copies,
/// ack vector). Whole-vault snapshots are deliberate — vaults are
/// tens-to-hundreds of entries, well under 1 MB, and a snapshot
/// leaks no per-entry count/size/type/time to the server.
/// </summary>
public sealed class VaultSnapshotPayloadDto
{
    public List<VaultEntryVersionDto> Entries { get; set; } = [];
    public List<VaultConflictDto> Conflicts { get; set; } = [];

    /// <summary>deviceId → highest shard generation this device has merged.</summary>
    public Dictionary<string, long> Ack { get; set; } = new(StringComparer.Ordinal);

    public long LogicalClock { get; set; }
}

/// <summary>
/// A shard file: plaintext header (format, vault fingerprint,
/// device, monotonic generation, meta) + encrypted payload.
/// The header fields are the payload cipher's AAD, so a swapped
/// or edited header fails GCM authentication. The server can see
/// the header fields — that visibility is disclosed at enable time.
/// </summary>
public sealed class VaultShardDto
{
    public string Format { get; set; } = string.Empty;
    public string VaultFingerprint { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public long Generation { get; set; }
    public long MetaGeneration { get; set; }
    public VaultMetaDto Meta { get; set; } = new();

    /// <summary>nonce ‖ ciphertext ‖ tag, AES-256-GCM under the snapshot key.</summary>
    public byte[] Payload { get; set; } = [];
}

/// <summary>
/// Local-only summary of another device's shard as last merged
/// successfully, persisted in kv in the same atomic apply as
/// that merge. Lets a steady-state round skip re-downloading a
/// shard whose listing ETag is unchanged while still feeding
/// the merge its meta candidate and ack vector — dropping
/// those would silently clear a pending meta conflict
/// (DecideMeta's no-candidates branch). The meta is plaintext
/// header material, same custody class as PendingMetaJson.
/// </summary>
public sealed class VaultShardCacheDto
{
    public string ETag { get; set; } = string.Empty;
    public string VaultFingerprint { get; set; } = string.Empty;
    public long Generation { get; set; }
    public string RawHash { get; set; } = string.Empty;
    public long MetaGeneration { get; set; }
    public VaultMetaDto Meta { get; set; } = new();
    public Dictionary<string, long> Ack { get; set; } = new(StringComparer.Ordinal);
    public long LogicalClock { get; set; }
}

/// <summary>
/// Source-generated JSON for the vault-sync domain — own DTOs must
/// never go through reflection-based serialization (trimming /
/// IL2026 rule, same as diary sync).
/// </summary>
[JsonSerializable(typeof(VaultShardDto))]
[JsonSerializable(typeof(VaultMetaDto))]
[JsonSerializable(typeof(List<VaultMetaDto>))]
[JsonSerializable(typeof(VaultSnapshotPayloadDto))]
[JsonSerializable(typeof(VaultEntryVersionDto))]
[JsonSerializable(typeof(VaultConflictDto))]
[JsonSerializable(typeof(List<VaultEntryVersionDto>))]
[JsonSerializable(typeof(List<VaultConflictDto>))]
[JsonSerializable(typeof(Dictionary<string, long>))]
[JsonSerializable(typeof(VaultShardCacheDto))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
public sealed partial class VaultSyncJsonContext : JsonSerializerContext;
