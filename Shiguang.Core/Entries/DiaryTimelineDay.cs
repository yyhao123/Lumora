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
    DateTimeOffset UpdatedAt,
    // Unlock-performance fix: true when Snippet was not built because
    // the body was never decrypted for the list read. The surface
    // hydrates it on viewport entry / in background batches via
    // IDiaryTimelineService.HydrateSnippetsAsync; the final text is
    // identical to the old eager snippet.
    bool NeedsSnippet = false,
    Guid DirectoryId = default);

/// <summary>All entries of one diary date, newest activity first; days are returned newest date first.</summary>
public sealed record DiaryTimelineDay(
    DateOnly Date,
    IReadOnlyList<DiaryTimelineEntry> Entries);
