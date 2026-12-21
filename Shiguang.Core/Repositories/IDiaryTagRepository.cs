using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

public interface IDiaryTagRepository
{
    Task<IReadOnlyList<DiaryTag>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the tag with the given name (trimmed, exact match), creating
    /// it first when it does not exist yet. Tag names are unique in storage.
    /// </summary>
    Task<DiaryTag> GetOrCreateAsync(string name, CancellationToken cancellationToken = default);

    Task AssignAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default);

    Task RemoveAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default);

    /// <summary>Tag names grouped by entry id, for every entry that has at least one tag.</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetTagNamesByEntryAsync(CancellationToken cancellationToken = default);

    /// <summary>Tag count for one entry (editor status bar; avoids scanning every assignment).</summary>
    Task<int> CountTagsByEntryAsync(Guid entryId, CancellationToken cancellationToken = default);
}
