using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Shiguang.Core.Platform;

namespace Shiguang.App.Services;

/// <summary>
/// <see cref="IFilePickerService"/> backed by Avalonia's StorageProvider, so
/// Insert Image (and future pickers) open a real native file dialog.
/// The hosting view registers its TopLevel once it is attached; without a
/// TopLevel (headless/startup) picks return an empty list, matching the old
/// default implementation's contract.
/// </summary>
public sealed class StorageProviderFilePickerService : IFilePickerService
{
    public static TopLevel? TopLevel { get; set; }

    public async Task<IReadOnlyList<string>> PickFilesAsync(FilePickerRequest request, CancellationToken cancellationToken = default)
    {
        var storageProvider = TopLevel?.StorageProvider;
        if (storageProvider is null)
        {
            return [];
        }

        var files = await OpenPickerAsync(storageProvider, request);
        if (files is null)
        {
            return [];
        }

        return files
            .Select(file => file.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray();
    }

    public async Task<PickedFileContent?> PickFileContentAsync(FilePickerRequest request, CancellationToken cancellationToken = default)
    {
        var storageProvider = TopLevel?.StorageProvider;
        if (storageProvider is null)
        {
            return null;
        }

        var files = await OpenPickerAsync(storageProvider, request);
        var file = files?.FirstOrDefault();
        if (file is null)
        {
            // No TopLevel or the user cancelled the picker.
            return null;
        }

        // Read through the storage provider: on Android the picked file is a
        // content:// URI and file.Path.LocalPath is not a real file, so
        // File.ReadAllBytes on it throws and the insert used to die silently.
        // Exceptions intentionally propagate — the caller logs them.
        await using var stream = await file.OpenReadAsync();
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken);
        return new PickedFileContent(file.Name, memory.ToArray());
    }

    private static async Task<IReadOnlyList<IStorageFile>?> OpenPickerAsync(IStorageProvider storageProvider, FilePickerRequest request)
    {
        var patterns = request.FileTypes.Count > 0
            ? request.FileTypes
            : new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp" };

        return await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = request.Title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                // The label comes from the request (B4 review M2):
                // image picks say "Images", the SSH key import says
                // "私钥文件" — never a service-side constant again.
                new FilePickerFileType(request.FileTypeLabel) { Patterns = patterns.ToArray() }
            ]
        });
    }
}
