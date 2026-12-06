using System;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="ISecureClipboardService"/> over
/// the native <see cref="ClipboardManager"/>: sensitive copies are
/// flagged with <c>android.content.extra.IS_SENSITIVE</c> (API 33+) so
/// clipboard previews and the keyboard's clipboard history do not show
/// the secret, and a 30-second compare-and-clear wipes the clip only if
/// it still holds exactly what was copied. The flag travels as a
/// literal extra key because the managed binding does not surface the
/// ClipDescription constant on every API level.
/// </summary>
public sealed class AndroidSecureClipboardService : ISecureClipboardService
{
    private const string IsSensitiveExtra = "android.content.extra.IS_SENSITIVE";

    private readonly Context _context;
    private int _copyVersion;

    public AndroidSecureClipboardService(Context context)
    {
        _context = context;
    }

    public Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_context.GetSystemService(Context.ClipboardService) is not ClipboardManager clipboard)
            {
                return Task.CompletedTask;
            }

            var clip = ClipData.NewPlainText("Shiguang", text);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && clip?.Description is not null)
            {
                var extras = clip.Description.Extras ?? new PersistableBundle();
                extras.PutBoolean(IsSensitiveExtra, true);
                clip.Description.Extras = extras;
            }

            if (clip is not null)
            {
                clipboard.PrimaryClip = clip;
            }

            var version = Interlocked.Increment(ref _copyVersion);
            new Handler(Looper.MainLooper!).PostDelayed(
                () => ClearIfUnchanged(clipboard, text, version),
                (long)ISecureClipboardService.SensitiveClearDelay.TotalMilliseconds);
        }
        catch
        {
            // Clipboard handling must never break the vault UI.
        }

        return Task.CompletedTask;
    }

    public Task CopyTextAsync(string text, CancellationToken cancellationToken = default)
    {
        try
        {
            // A plain copy supersedes any pending sensitive clear.
            Interlocked.Increment(ref _copyVersion);
            if (_context.GetSystemService(Context.ClipboardService) is ClipboardManager clipboard)
            {
                var clip = ClipData.NewPlainText("Shiguang", text);
                if (clip is not null)
                {
                    clipboard.PrimaryClip = clip;
                }
            }
        }
        catch
        {
            // Best-effort.
        }

        return Task.CompletedTask;
    }

    private void ClearIfUnchanged(ClipboardManager clipboard, string copiedText, int version)
    {
        try
        {
            if (Volatile.Read(ref _copyVersion) != version)
            {
                return; // superseded by a newer copy
            }

            var current = clipboard.PrimaryClip?.GetItemAt(0)?.Text;
            if (current != copiedText)
            {
                return; // the user has copied something else since
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.P)
            {
                clipboard.ClearPrimaryClip();
            }
            else
            {
                var empty = ClipData.NewPlainText(string.Empty, string.Empty);
                if (empty is not null)
                {
                    clipboard.PrimaryClip = empty;
                }
            }
        }
        catch
        {
            // Best-effort housekeeping.
        }
    }
}
