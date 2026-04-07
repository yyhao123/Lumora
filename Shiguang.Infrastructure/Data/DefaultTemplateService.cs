using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.Infrastructure.Data;

public sealed class DefaultTemplateService : ITemplateService
{
    private static readonly DiaryTemplate DailyTemplate = new(
        "daily",
        "Daily note",
        """
        # Untitled

        ## Today

        ## Notes

        """);

    public Task<IReadOnlyList<DiaryTemplate>> ListAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryTemplate>>([DailyTemplate]);
    }

    public Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<DiaryTemplate?>(DailyTemplate);
    }
}
