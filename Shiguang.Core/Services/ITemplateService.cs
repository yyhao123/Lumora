using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface ITemplateService
{
    Task<IReadOnlyList<DiaryTemplate>> ListAsync(CancellationToken cancellationToken = default);

    Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default);
}
