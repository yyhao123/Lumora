using Shiguang.Core.Platform;

namespace Shiguang.App.Services;

/// <summary>
/// The honest default <see cref="ICameraCaptureService"/> for
/// platforms without a camera channel (desktop, and any mobile head
/// that has not registered its implementation): capture is simply
/// unavailable, so the photo entry stays hidden.
/// </summary>
public sealed class UnsupportedCameraCaptureService : ICameraCaptureService
{
    public bool CanCapture => false;

    public Task<CapturedPhoto?> CapturePhotoAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<CapturedPhoto?>(null);
}
