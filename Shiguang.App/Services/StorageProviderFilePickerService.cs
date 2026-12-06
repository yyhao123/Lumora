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

        var patterns = request.FileTypes.Count > 0
            ? request.FileTypes
            : new[] { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp", "*.bmp" };

        var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = request.Title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Images") { Patterns = patterns.ToArray() }
            ]
        });

        return files
            .Select(file => file.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .ToArray();
    }
}
