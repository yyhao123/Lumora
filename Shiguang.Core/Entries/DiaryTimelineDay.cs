namespace Shiguang.Core.Entries;

/// <summary>One entry as shown in the timeline stream (lightweight projection of a DiaryEntry).</summary>
public sealed record DiaryTimelineEntry(
    Guid EntryId,
    string Title,
    string Snippet,
    string? Mood,
    string? Weather,
    IReadOnlyList<string> TagNames,
    bool IsPinned,
    bool IsFavorite,
    DateTimeOffset UpdatedAt);

/// <summary>All entries of one diary date, newest activity first; days are returned newest date first.</summary>
public sealed record DiaryTimelineDay(
    DateOnly Date,
    IReadOnlyList<DiaryTimelineEntry> Entries);
