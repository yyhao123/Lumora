namespace Shiguang.Core.Platform;

/// <summary>
/// Opens a stored local file with the operating system's handler —
/// the platform seam behind attachment-card taps (Phase 2 package C).
/// The app only stores files and hands them to the system; it never
/// renders or executes them itself. Returns <c>false</c> when the
/// file is missing or no system handler accepted it, so callers can
/// surface an honest failure instead of a dead tap.
/// </summary>
public interface IFileOpenService
{
    Task<bool> OpenFileAsync(string localPath, string? contentType = null, CancellationToken cancellationToken = default);
}
