namespace Shiguang.Core.Entities;

/// <summary>
/// A category inside a diary book. The entity and table landed in Phase 0;
/// Phase 1 adds the repository and management UI on top.
/// </summary>
public sealed class DiaryCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    public string Name { get; set; } = string.Empty;

    public int SortOrder { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Number of live entries in this category. Not stored; filled in by repository list queries.</summary>
    public int EntryCount { get; set; }
}
