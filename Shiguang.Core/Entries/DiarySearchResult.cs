namespace Shiguang.Core.Entries;

public sealed record DiarySearchResult(
    Guid EntryId,
    string Title,
    string Preview,
    DateTimeOffset UpdatedAt);
