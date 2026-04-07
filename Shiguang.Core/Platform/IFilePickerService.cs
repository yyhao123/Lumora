namespace Shiguang.Core.Platform;

public interface IFilePickerService
{
    Task<IReadOnlyList<string>> PickFilesAsync(FilePickerRequest request, CancellationToken cancellationToken = default);
}
