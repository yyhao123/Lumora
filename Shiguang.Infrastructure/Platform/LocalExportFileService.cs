using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Default <see cref="IExportFileService"/>: writes exports into an
/// "exports" folder inside the app's data directory and returns the full
/// path. The Android head overrides this with a MediaStore implementation
/// that lands files in the public Download/ShiguangExports folder.
/// </summary>
public sealed class LocalExportFileService : IExportFileService
{
    public async Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default)
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var directory = Path.Combine(appData, "Shiguang", "exports");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, fileName);
            await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch
        {
            return null;
        }
    }

    public async Task<string?> SaveBinaryFileAsync(string fileName, byte[] bytes, string mimeType, CancellationToken cancellationToken = default)
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var directory = Path.Combine(appData, "Shiguang", "exports");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, fileName);
            await File.WriteAllBytesAsync(path, bytes, cancellationToken).ConfigureAwait(false);
            return path;
        }
        catch
        {
            return null;
        }
    }
}
