namespace Shiguang.Core.Services;

public interface IDiaryCalendarService
{
    DateOnly CurrentDate { get; }

    Task<IReadOnlySet<DateOnly>> GetDatesWithEntriesAsync(int year, int month, CancellationToken cancellationToken = default);
}
