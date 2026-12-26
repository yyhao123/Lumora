using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>
/// User-directory storage. Directories nest up to three levels
/// (top level = depth 1); the life-diary directory never has
/// children and is never a child. Directories sync (name is
/// plaintext metadata, disclosed like titles); deleting a directory
/// never deletes its entries or subdirectories — they move up one
/// level (see <see cref="DeleteAsync"/>). The life-diary directory
/// itself can be renamed but never deleted. Validation failures
/// throw <see cref="InvalidOperationException"/> with a user-facing
/// Chinese message.
/// </summary>
public interface IDirectoryRepository
{
    /// <summary>
    /// All live directories ordered by SortOrder then creation.
    /// ParentId is the effective parent (orphan/cycle/over-deep
    /// normalized to top level, see DirectoryTree), Kind is the
    /// root directory's kind, and EntryCount includes all
    /// subdirectories.
    /// </summary>
    Task<IReadOnlyList<DiaryDirectory>> ListAsync(CancellationToken cancellationToken = default);

    Task<DiaryDirectory?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The directory new diary entries land in (life diary unless the user changed it).</summary>
    Task<DiaryDirectory> GetDefaultAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a directory, top-level when <paramref name="parentId"/>
    /// is null. A subdirectory's kind is forced to its root's kind
    /// (<paramref name="kind"/> is ignored for children); creating
    /// under the life diary, under a missing directory, or below
    /// depth 3 is refused.
    /// </summary>
    Task<DiaryDirectory> CreateAsync(
        string name, DirectoryKind kind, string? purpose = null,
        string? icon = null, string? color = null,
        Guid? parentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames / re-kinds / re-purposes / moves a directory: a
    /// changed ParentId moves the whole subtree (refused into its
    /// own subtree, under the life diary, or past depth 3 counting
    /// the moved subtree's height). Kind is owned by the root:
    /// changing a root's kind cascades to its whole subtree,
    /// changing a subdirectory's kind alone is forced back to the
    /// root kind, and moving under a new root cascades the new
    /// root's kind. No-op for a missing directory.
    /// </summary>
    Task UpdateAsync(DiaryDirectory directory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes a directory. Its direct entries move to its
    /// parent (top-level directory: back to the life diary) and its
    /// subdirectories move up to its parent (top-level: they become
    /// top-level themselves); moved entries and subdirectories are
    /// re-dirtied for sync. Refuses the life-diary directory.
    /// Returns the moved entry ids.
    /// </summary>
    Task<IReadOnlyList<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Moves one entry to another directory (user-only action). Returns false when either side is missing.</summary>
    Task<bool> MoveEntryAsync(Guid entryId, Guid directoryId, CancellationToken cancellationToken = default);

    /// <summary>Live entries of one directory, newest diary date first. Bodies decrypted when unlocked.</summary>
    Task<IReadOnlyList<DiaryEntry>> ListEntriesAsync(
        Guid directoryId, CancellationToken cancellationToken = default);

    /// <summary>
    /// One live entry with its body decrypted (when unlocked), for
    /// hydrating a single list card's summary without decrypting the
    /// whole directory. Null when missing/deleted.
    /// </summary>
    async Task<DiaryEntry?> GetEntryAsync(
        Guid entryId, CancellationToken cancellationToken = default)
    {
        // Fallback for in-memory fakes; the SQLite implementation
        // reads just this row.
        foreach (var directory in await ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var entries = await ListEntriesAsync(directory.Id, cancellationToken)
                .ConfigureAwait(false);
            var match = entries.FirstOrDefault(e => e.Id == entryId);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    /// <summary>
    /// Metadata twin of <see cref="ListEntriesAsync"/>: bodies are
    /// never read or decrypted (ContentLoaded = false) — directory
    /// lists only render title/date/source badge.
    /// </summary>
    async Task<IReadOnlyList<DiaryEntry>> ListEntryMetadataAsync(
        Guid directoryId, CancellationToken cancellationToken = default)
    {
        var entries = await ListEntriesAsync(directoryId, cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            entry.Content = string.Empty;
            entry.ContentLoaded = false;
        }

        return entries;
    }
}
