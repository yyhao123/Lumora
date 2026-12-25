using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

public sealed class DiaryCalendarService : IDiaryCalendarService
{
    private readonly IDiaryRepository _diaryRepository;

    public DiaryCalendarService(IDiaryRepository diaryRepository)
    {
        _diaryRepository = diaryRepository;
    }

    public DateOnly CurrentDate => DateOnly.FromDateTime(DateTime.Now);

    public async Task<IReadOnlySet<DateOnly>> GetDatesWithEntriesAsync(int year, int month, CancellationToken cancellationToken = default)
    {
        var entries = await _diaryRepository.ListDiaryEntriesAsync(cancellationToken).ConfigureAwait(false);
        return entries
            .Select(entry => entry.DiaryDate)
            .Where(date => date.Year == year && date.Month == month)
            .ToHashSet();
    }
}
