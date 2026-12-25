using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>
/// User-directory storage. Directories sync (name is plaintext
/// metadata, disclosed like titles); deleting a directory never
/// deletes its entries — they move back to the life-diary directory.
/// The life-diary directory itself can be renamed but never deleted.
/// </summary>
public interface IDirectoryRepository
{
    /// <summary>All live directories ordered by SortOrder then creation, with live entry counts.</summary>
    Task<IReadOnlyList<DiaryDirectory>> ListAsync(CancellationToken cancellationToken = default);

    Task<DiaryDirectory?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The directory new diary entries land in (life diary unless the user changed it).</summary>
    Task<DiaryDirectory> GetDefaultAsync(CancellationToken cancellationToken = default);

    Task<DiaryDirectory> CreateAsync(
        string name, DirectoryKind kind, string? purpose = null,
        string? icon = null, string? color = null,
        CancellationToken cancellationToken = default);

    /// <summary>Renames / re-kinds / re-purposes a directory. No-op for a missing directory.</summary>
    Task UpdateAsync(DiaryDirectory directory, CancellationToken cancellationToken = default);

    /// <summary>
    /// Soft-deletes a directory and moves every live entry in it back
    /// to the life-diary directory (entries are re-dirtied for sync).
    /// Refuses the life-diary directory. Returns the moved entry ids.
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
