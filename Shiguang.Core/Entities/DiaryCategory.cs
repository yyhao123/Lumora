namespace Shiguang.Core.Entities;

/// <summary>
/// A category inside a diary book. The entity and table land in Phase 0 so
/// later phases (category management UI, assigning entries) do not need
/// another DiaryEntry migration; there is intentionally no UI yet.
/// </summary>
public sealed class DiaryCategory
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid BookId { get; set; }

    public string Name { get; set; } = string.Empty;

    public int SortOrder { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
