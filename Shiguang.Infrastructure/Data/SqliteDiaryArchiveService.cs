using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteDiaryArchiveService : IDiaryArchiveService
{
    private readonly IDiaryRepository _diaryRepository;

    public SqliteDiaryArchiveService(IDiaryRepository diaryRepository)
    {
        _diaryRepository = diaryRepository;
    }

    public async Task<IReadOnlyList<DiaryArchiveNode>> GetArchiveAsync(CancellationToken cancellationToken = default)
    {
        var entries = await _diaryRepository.ListAsync(cancellationToken).ConfigureAwait(false);
        var years = entries
            .GroupBy(entry => entry.CreatedAt.LocalDateTime.Year)
            .OrderByDescending(group => group.Key)
            .Select(yearGroup =>
            {
                var months = yearGroup
                    .GroupBy(entry => entry.CreatedAt.LocalDateTime.Month)
                    .OrderByDescending(group => group.Key)
                    .Select(monthGroup =>
                    {
                        var days = monthGroup
                            .GroupBy(entry => DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime))
                            .OrderByDescending(group => group.Key)
                            .Select(dayGroup =>
                            {
                                var children = dayGroup
                                    .OrderByDescending(entry => entry.UpdatedAt)
                                    .Select(entry => new DiaryArchiveNode(
                                        entry.Id.ToString(),
                                        entry.Title,
                                        DiaryArchiveNodeKind.Entry,
                                        1,
                                        entry.Id,
                                        DateOnly.FromDateTime(entry.CreatedAt.LocalDateTime),
                                        []))
                                    .ToArray();

                                return new DiaryArchiveNode(
                                    dayGroup.Key.ToString("yyyy-MM-dd"),
                                    dayGroup.Key.ToString("dd"),
                                    DiaryArchiveNodeKind.Day,
                                    children.Length,
                                    null,
                                    dayGroup.Key,
                                    children);
                            })
                            .ToArray();

                        return new DiaryArchiveNode(
                            $"{yearGroup.Key:D4}-{monthGroup.Key:D2}",
                            $"{monthGroup.Key:D2}",
                            DiaryArchiveNodeKind.Month,
                            days.Sum(day => day.Count),
                            null,
                            null,
                            days);
                    })
                    .ToArray();

                return new DiaryArchiveNode(
                    yearGroup.Key.ToString(),
                    yearGroup.Key.ToString(),
                    DiaryArchiveNodeKind.Year,
                    months.Sum(month => month.Count),
                    null,
                    null,
                    months);
            })
            .ToArray();

        return years;
    }
}
