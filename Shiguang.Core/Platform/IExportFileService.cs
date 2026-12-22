namespace Shiguang.Core.Platform;

/// <summary>
/// Persists an exported file (e.g. a single entry exported as
/// Markdown) to a user-retrievable location and returns a display path
/// describing where it went (shown to the user in a toast). On Android the
/// platform implementation writes into the public Download/ShiguangExports
/// folder through MediaStore; the shared default writes into the app's
/// data directory. Returns <c>null</c> when the write failed.
/// </summary>
public interface IExportFileService
{
    Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Binary sibling for images (the WeChat appreciation QR the user
    /// saves to scan from the album). Default: unsupported (null);
    /// platform implementations override.
    /// </summary>
    Task<string?> SaveBinaryFileAsync(string fileName, byte[] bytes, string mimeType, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);
}
