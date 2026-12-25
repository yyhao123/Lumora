namespace Shiguang.Core.Services;

public interface IDiaryCalendarService
{
    DateOnly CurrentDate { get; }

    Task<IReadOnlySet<DateOnly>> GetDatesWithEntriesAsync(
        int year, int month,
        IReadOnlyList<Shiguang.Core.Entities.DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default);
}
