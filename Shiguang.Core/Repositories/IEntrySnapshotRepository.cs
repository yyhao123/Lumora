using Shiguang.Core.Entries;
using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>
/// Local-only entry history snapshots (schema v17). Retention is
/// capped per entry (oldest pruned on create); snapshots are never
/// synced and restoring one never deletes attachment rows — the
/// restore only rewrites the entry's title/content/mode through
/// the normal save path.
/// </summary>
public interface IEntrySnapshotRepository
{
    /// <summary>How many snapshots are kept per entry.</summary>
    public const int MaxSnapshotsPerEntry = 10;

    /// <summary>
    /// Persists a snapshot of the given state and prunes the entry
    /// back to <see cref="MaxSnapshotsPerEntry"/>. Throws
    /// <see cref="DiaryEncryption.DiaryEncryptionLockedException"/>
    /// when diary encryption exists but is locked — a snapshot is
    /// never written as plaintext beside an encrypted diary.
    /// </summary>
    Task<EntrySnapshot> CreateAsync(
        Guid entryId,
        EntrySnapshotReason reason,
        EntryEditorMode editorMode,
        string title,
        string content,
        CancellationToken cancellationToken = default);

    /// <summary>Newest first. Undecryptable rows are flagged, never dropped silently.</summary>
    Task<IReadOnlyList<EntrySnapshot>> ListByEntryAsync(
        Guid entryId, CancellationToken cancellationToken = default);
}
