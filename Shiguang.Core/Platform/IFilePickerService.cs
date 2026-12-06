namespace Shiguang.Core.Platform;

public interface IFilePickerService
{
    Task<IReadOnlyList<string>> PickFilesAsync(FilePickerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Picks a single file and reads its bytes through the storage provider
    /// itself, without exposing a filesystem path. Required on Android, where
    /// the picker hands back a <c>content://</c> URI whose "local path" does
    /// not exist on disk and cannot be opened with <see cref="System.IO.File"/>.
    /// Returns <c>null</c> when the user cancels the picker; read failures
    /// throw so the caller can log and surface them instead of failing
    /// silently.
    /// </summary>
    Task<PickedFileContent?> PickFileContentAsync(FilePickerRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Display name and bytes of one file obtained via <see cref="IFilePickerService.PickFileContentAsync"/>.</summary>
public sealed record PickedFileContent(string FileName, byte[] Bytes);
