using System;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Webkit;
using AndroidX.Core.Content;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="IFileOpenService"/>: fires an
/// <c>ACTION_VIEW</c> intent with a FileProvider <c>content://</c>
/// URI and a temporary read grant, so the system handler for the
/// file's type (PDF reader, audio player, …) can read the app's
/// internal attachment store. Best-effort: any failure reports
/// <c>false</c> so the caller can surface it instead of crashing.
/// </summary>
public sealed class AndroidFileOpenService : IFileOpenService
{
    public Task<bool> OpenFileAsync(string localPath, string? contentType = null, CancellationToken cancellationToken = default)
    {
        try
        {
            var context = Application.Context;
            var file = new Java.IO.File(localPath);
            if (!file.Exists())
            {
                return Task.FromResult(false);
            }

            var uri = FileProvider.GetUriForFile(context, AndroidFileProviders.Authority, file)
                ?? throw new InvalidOperationException("FileProvider returned no URI.");
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(uri, ResolveMimeType(localPath, contentType));
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
            context.StartActivity(intent);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Stage 2: encrypted attachments open through
    /// <see cref="AndroidAttachmentContentProvider"/> — decrypted
    /// in memory and streamed through a pipe, no plaintext temp
    /// file. The URI token plus the intent read grant are the
    /// only access path.
    /// </summary>
    public Task<bool> OpenEncryptedAttachmentAsync(
        EncryptedAttachmentOpenRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var context = Application.Context;
            if ((request.ReadPlaintextAsync is null && !System.IO.File.Exists(request.CiphertextPath))
                || !request.Session.IsUnlocked)
            {
                return Task.FromResult(false);
            }

            var uri = AndroidAttachmentContentProvider.Register(request);
            var intent = new Intent(Intent.ActionView);
            intent.SetDataAndType(uri, ResolveMimeType(request.FileName, request.ContentType));
            intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.GrantReadUriPermission);
            context.StartActivity(intent);
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }

    private static string ResolveMimeType(string localPath, string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType) && contentType != "application/octet-stream")
        {
            return contentType;
        }

        var extension = System.IO.Path.GetExtension(localPath).TrimStart('.').ToLowerInvariant();
        return MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension) ?? "*/*";
    }
}
