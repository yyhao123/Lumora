using Shiguang.Core.Entities;

namespace Shiguang.Core.Repositories;

/// <summary>
/// Category storage. Categories live inside the default diary book (the app
/// is single-book today). Deleting a category never deletes its entries —
/// they become uncategorized.
/// </summary>
public interface IDiaryCategoryRepository
{
    /// <summary>All categories ordered by SortOrder then name, with live entry counts filled in.</summary>
    Task<IReadOnlyList<DiaryCategory>> ListAsync(CancellationToken cancellationToken = default);

    Task<DiaryCategory> CreateAsync(string name, CancellationToken cancellationToken = default);

    Task RenameAsync(Guid id, string name, CancellationToken cancellationToken = default);

    /// <summary>Deletes the category and clears CategoryId on every entry that referenced it.</summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
