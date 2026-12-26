using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// The timeline stream: live entries grouped by diary date, newest date
/// first — the complement to the archive tree (which answers "where in the
/// year/month structure" while the timeline answers "what happened lately").
///
/// Unlock-performance fix: the stream is built from metadata (no body
/// is selected or decrypted for the list read). Snippets are hydrated
/// only for the first <see cref="FirstScreenSnippets"/> entries in
/// display order — roughly two phone screens / one desktop panel —
/// and every later entry carries NeedsSnippet so the surface can
/// decrypt just that body when the card reaches the viewport (mobile)
/// or in background batches (desktop panel). At 1000 entries the old
/// eager build decrypted every body on every unlock refresh; at
/// 10000 it would have decrypted ten thousand. The snippet text
/// itself is byte-identical to the eager version.
/// </summary>
public sealed class DiaryTimelineService : IDiaryTimelineService
{
    private const int SnippetLength = 90;

    /// <summary>Snippets decrypted eagerly with the stream build (first screen + margin).</summary>
    internal const int FirstScreenSnippets = 60;

    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryTagRepository _tagRepository;

    public DiaryTimelineService(IDiaryRepository diaryRepository, IDiaryTagRepository tagRepository)
    {
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
    }

    public async Task<IReadOnlyList<DiaryTimelineDay>> GetTimelineAsync(
        IReadOnlyList<DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default)
    {
        var entries = snapshot
            ?? await _diaryRepository.ListDiaryEntryMetadataAsync(cancellationToken).ConfigureAwait(false);
        var tagNamesByEntry = await _tagRepository.GetTagNamesByEntryAsync(cancellationToken).ConfigureAwait(false);

        // Display order first (date desc, pinned, updated desc), so the
        // eagerly hydrated snippets are exactly the first screen's.
        var orderedDays = entries
            .GroupBy(entry => entry.DiaryDate)
            .OrderByDescending(group => group.Key)
            .Select(group => (
                Date: group.Key,
                Entries: group
                    .OrderByDescending(entry => entry.IsPinned)
                    .ThenByDescending(entry => entry.UpdatedAt)
                    .ToArray()))
            .ToArray();

        var firstScreenIds = orderedDays
            .SelectMany(day => day.Entries)
            .Take(FirstScreenSnippets)
            .Select(entry => entry.Id)
            .ToArray();
        var hydrated = firstScreenIds.Length == 0
            ? new Dictionary<Guid, DiaryEntry>()
            : await _diaryRepository.GetByIdsAsync(firstScreenIds, cancellationToken).ConfigureAwait(false);

        return orderedDays
            .Select(day => new DiaryTimelineDay(
                day.Date,
                day.Entries
                    .Select(entry =>
                    {
                        var hasBody = hydrated.TryGetValue(entry.Id, out var full);
                        return new DiaryTimelineEntry(
                            entry.Id,
                            entry.Title,
                            hasBody ? BuildSnippet(full!) : string.Empty,
                            entry.Mood,
                            entry.Weather,
                            tagNamesByEntry.TryGetValue(entry.Id, out var names) ? names : [],
                            entry.IsPinned,
                            entry.IsFavorite,
                            entry.UpdatedAt,
                            NeedsSnippet: !hasBody,
                            DirectoryId: entry.DirectoryId);
                    })
                    .ToArray()))
            .ToArray();
    }

    public async Task<IReadOnlyDictionary<Guid, string>> HydrateSnippetsAsync(
        IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entryIds);
        if (entryIds.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var entries = await _diaryRepository.GetByIdsAsync(entryIds, cancellationToken)
            .ConfigureAwait(false);
        return entries.ToDictionary(pair => pair.Key, pair => BuildSnippet(pair.Value));
    }

    /// <summary>
    /// Locked encrypted rows have no plaintext to snippet from (the
    /// repository returns empty content for them, plan §六.1): they show
    /// the 「已加密」 marker instead (§五.3), and rows whose ciphertext
    /// fails authentication show 「无法解密」 (§二.5). Unlocked rows
    /// carry decrypted content and snippet normally — including rows in
    /// the partial-encryption intermediate state.
    /// </summary>
    internal static string BuildSnippet(DiaryEntry entry)
    {
        if (entry.DecryptionFailed)
        {
            return DiaryEncryptionCopy.UndecryptableSnippet;
        }

        if (entry.IsEncrypted && string.IsNullOrEmpty(entry.Content))
        {
            return DiaryEncryptionCopy.EncryptedSnippet;
        }

        var compact = string.Join(" ", TextStatistics.ToPlainText(entry.Content, entry.EditorMode).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= SnippetLength ? compact : compact[..SnippetLength] + "…";
    }
}
