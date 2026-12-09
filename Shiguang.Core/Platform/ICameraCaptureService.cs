namespace Shiguang.Core.Platform;

/// <summary>
/// Takes a photo with the system camera and returns its bytes, ready
/// to be fed into the existing image pipeline (Phase 2 package C).
/// The system camera app does the shooting: implementations must not
/// request the CAMERA permission and must not hold the camera
/// themselves. Platforms without a camera concept (desktop) report
/// <see cref="CanCapture"/> = <c>false</c> and the UI hides the
/// entry entirely.
/// </summary>
public interface ICameraCaptureService
{
    /// <summary>Whether this device/platform can currently take a photo. Queried live; never cached by callers.</summary>
    bool CanCapture { get; }

    /// <summary>
    /// Launches the system camera. Returns <c>null</c> when the user
    /// cancels or the capture fails — cancellation is silent by
    /// design, matching the file picker's contract.
    /// </summary>
    Task<CapturedPhoto?> CapturePhotoAsync(CancellationToken cancellationToken = default);
}

/// <summary>The bytes of one captured photo and the display name to store it under.</summary>
public sealed record CapturedPhoto(byte[] Bytes, string FileName);
