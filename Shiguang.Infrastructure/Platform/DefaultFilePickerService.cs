using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

public sealed class DefaultFilePickerService : IFilePickerService
{
    public Task<IReadOnlyList<string>> PickFilesAsync(FilePickerRequest request, CancellationToken cancellationToken = default)
    {
        // Platform startup projects can replace this with native pickers when attachments are added.
        return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
