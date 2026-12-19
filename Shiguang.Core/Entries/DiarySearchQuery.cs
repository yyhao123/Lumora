namespace Shiguang.Core.Entries;

/// <summary>
/// Full-text search request: a keyword plus optional structured filters.
/// The keyword matches title, body text, tag names and mood; every set
/// filter condition combines with AND.
/// </summary>
public sealed record DiarySearchQuery(
    string Keyword,
    Guid? CategoryId = null,
    bool UncategorizedOnly = false,
    Guid? TagId = null,
    string? Mood = null,
    DateOnly? DateFrom = null,
    DateOnly? DateTo = null,
    IReadOnlyList<Guid>? TagIds = null);
