namespace Shiguang.Core.Entries;

/// <summary>
/// Filter for listing diary entries outside the plain date/all lists.
/// A null <see cref="CategoryId"/> with <see cref="UncategorizedOnly"/> false
/// means "any category"; <see cref="UncategorizedOnly"/> true means only
/// entries without a category. All set conditions combine with AND.
/// </summary>
public sealed record DiaryListFilter(
    Guid? CategoryId = null,
    bool UncategorizedOnly = false,
    Guid? TagId = null,
    string? Mood = null,
    bool FavoritesOnly = false,
    DateOnly? Date = null);
