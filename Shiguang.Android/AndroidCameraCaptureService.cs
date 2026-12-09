using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Provider;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using AndroidX.Core.Content;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="ICameraCaptureService"/> on
/// the Activity Result <c>TakePicture</c> contract (预研结论): the
/// system camera app writes the photo to a FileProvider URI in the
/// cache dir, so <b>no CAMERA permission is ever requested</b> and no
/// <c>OnActivityResult</c> override exists anywhere. The contract is
/// registered on the host activity from <c>MainActivity.OnCreate</c>
/// via <see cref="Attach"/> — registration must happen before the
/// activity reaches STARTED, which OnCreate satisfies.
/// </summary>
public sealed class AndroidCameraCaptureService : ICameraCaptureService
{
    private const string TempFilePrefix = "capture_";

    private ActivityResultLauncher? _launcher;
    private Activity? _attachedActivity;
    private TaskCompletionSource<bool>? _pendingCapture;

    /// <summary>
    /// Registers the TakePicture contract on the host activity.
    /// Idempotent per activity instance; a recreated activity gets a
    /// fresh registration (the registry replays a pending result to
    /// it, which the callback tolerates).
    /// </summary>
    public void Attach(Activity activity)
    {
        if (ReferenceEquals(_attachedActivity, activity) && _launcher is not null)
        {
            return;
        }

        if (activity is not AndroidX.Activity.ComponentActivity componentActivity)
        {
            return;
        }

        _launcher = componentActivity.RegisterForActivityResult(
            new ActivityResultContracts.TakePicture(),
            new CaptureResultCallback(this));
        _attachedActivity = activity;
    }

    public bool CanCapture
    {
        get
        {
            try
            {
                // Package-visibility rules (Android 11+) hide camera
                // apps from this query unless the manifest declares
                // the IMAGE_CAPTURE intent in <queries> — it does.
                var intent = new Intent(MediaStore.ActionImageCapture);
                var activities = Application.Context.PackageManager?.QueryIntentActivities(intent, 0);
                return activities is { Count: > 0 };
            }
            catch
            {
                return false;
            }
        }
    }

    public async Task<CapturedPhoto?> CapturePhotoAsync(CancellationToken cancellationToken = default)
    {
        var launcher = _launcher;
        var activity = _attachedActivity;
        if (launcher is null || activity is null)
        {
            return null;
        }

        var cacheDir = activity.CacheDir;
        if (cacheDir is null)
        {
            return null;
        }

        // Leftovers from a capture whose process died while the
        // camera app was in front: the cache is scratch space, so
        // stale capture files are simply dropped.
        try
        {
            foreach (var stale in Directory.EnumerateFiles(cacheDir.AbsolutePath, TempFilePrefix + "*.jpg"))
            {
                File.Delete(stale);
            }
        }
        catch
        {
            // Cleanup is best-effort.
        }

        var fileName = $"{TempFilePrefix}{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}.jpg";
        var tempFile = new Java.IO.File(cacheDir, fileName);
        var uri = FileProvider.GetUriForFile(activity, AndroidFileProviders.Authority, tempFile);
        if (uri is null)
        {
            return null;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCapture = completion;
        using var cancellationRegistration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));

        bool captured;
        try
        {
            launcher.Launch(uri);
            captured = await completion.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DeleteQuietly(tempFile);
            return null;
        }
        finally
        {
            if (ReferenceEquals(_pendingCapture, completion))
            {
                _pendingCapture = null;
            }
        }

        if (!captured || !tempFile.Exists())
        {
            // User backed out of the camera app: silent, like a
            // cancelled picker.
            DeleteQuietly(tempFile);
            return null;
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(tempFile.AbsolutePath, cancellationToken).ConfigureAwait(false);
            return bytes.Length == 0 ? null : new CapturedPhoto(bytes, fileName);
        }
        finally
        {
            DeleteQuietly(tempFile);
        }
    }

    private void OnCaptureResult(bool success)
    {
        _pendingCapture?.TrySetResult(success);
    }

    private static void DeleteQuietly(Java.IO.File file)
    {
        try
        {
            if (file.Exists())
            {
                file.Delete();
            }
        }
        catch
        {
            // Cache cleanup is best-effort.
        }
    }

    private sealed class CaptureResultCallback(AndroidCameraCaptureService owner) : Java.Lang.Object, IActivityResultCallback
    {
        public void OnActivityResult(Java.Lang.Object? result)
        {
            // TakePicture's result is a Boolean: true when the photo
            // was written to the supplied URI.
            owner.OnCaptureResult(result is Java.Lang.Boolean boolean && boolean.BooleanValue());
        }
    }
}
