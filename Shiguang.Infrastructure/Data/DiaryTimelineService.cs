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
/// </summary>
public sealed class DiaryTimelineService : IDiaryTimelineService
{
    private const int SnippetLength = 90;

    private readonly IDiaryRepository _diaryRepository;
    private readonly IDiaryTagRepository _tagRepository;

    public DiaryTimelineService(IDiaryRepository diaryRepository, IDiaryTagRepository tagRepository)
    {
        _diaryRepository = diaryRepository;
        _tagRepository = tagRepository;
    }

    public async Task<IReadOnlyList<DiaryTimelineDay>> GetTimelineAsync(CancellationToken cancellationToken = default)
    {
        var entries = await _diaryRepository.ListDiaryEntriesAsync(cancellationToken).ConfigureAwait(false);
        var tagNamesByEntry = await _tagRepository.GetTagNamesByEntryAsync(cancellationToken).ConfigureAwait(false);

        return entries
            .GroupBy(entry => entry.DiaryDate)
            .OrderByDescending(group => group.Key)
            .Select(group => new DiaryTimelineDay(
                group.Key,
                group
                    .OrderByDescending(entry => entry.IsPinned)
                    .ThenByDescending(entry => entry.UpdatedAt)
                    .Select(entry => new DiaryTimelineEntry(
                        entry.Id,
                        entry.Title,
                        BuildSnippet(entry),
                        entry.Mood,
                        entry.Weather,
                        tagNamesByEntry.TryGetValue(entry.Id, out var names) ? names : [],
                        entry.IsPinned,
                        entry.IsFavorite,
                        entry.UpdatedAt))
                    .ToArray()))
            .ToArray();
    }

    /// <summary>
    /// Locked encrypted rows have no plaintext to snippet from (the
    /// repository returns empty content for them, plan §六.1): they show
    /// the 「已加密」 marker instead (§五.3), and rows whose ciphertext
    /// fails authentication show 「无法解密」 (§二.5). Unlocked rows
    /// carry decrypted content and snippet normally — including rows in
    /// the partial-encryption intermediate state.
    /// </summary>
    private static string BuildSnippet(DiaryEntry entry)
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
