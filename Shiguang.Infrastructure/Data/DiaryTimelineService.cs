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
        var entries = await _diaryRepository.ListAsync(cancellationToken).ConfigureAwait(false);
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
                        BuildSnippet(entry.Content),
                        entry.Mood,
                        entry.Weather,
                        tagNamesByEntry.TryGetValue(entry.Id, out var names) ? names : [],
                        entry.IsPinned,
                        entry.IsFavorite,
                        entry.UpdatedAt))
                    .ToArray()))
            .ToArray();
    }

    private static string BuildSnippet(string content)
    {
        var compact = string.Join(" ", TextStatistics.ToPlainText(content).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= SnippetLength ? compact : compact[..SnippetLength] + "…";
    }
}
