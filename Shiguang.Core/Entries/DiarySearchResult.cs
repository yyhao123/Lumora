namespace Shiguang.Core.Entries;

/// <summary>
/// One search hit. <see cref="Preview"/> is a plain-text snippet centered on
/// the first keyword occurrence when the body matched, so the UI can
/// highlight the keyword inside it.
/// </summary>
public sealed record DiarySearchResult(
    Guid EntryId,
    string Title,
    string Preview,
    DateOnly DiaryDate,
    string? Mood,
    DateTimeOffset UpdatedAt);
