using Avalonia.Controls;
using Avalonia.Input.Platform;
using Shiguang.Core.Platform;

namespace Shiguang.App.Services;

/// <summary>
/// Shared <see cref="ISecureClipboardService"/> backed by Avalonia's
/// clipboard through the shell-registered TopLevel (the same pattern as
/// <see cref="StorageProviderFilePickerService"/>). Android registers a
/// native implementation through <see cref="PlatformServiceOverrides"/>
/// instead — it can set the OS sensitive-content flag that the Avalonia
/// clipboard API does not expose.
/// </summary>
public sealed class TopLevelSecureClipboardService : ISecureClipboardService
{
    public static TopLevel? TopLevel { get; set; }

    private int _copyVersion;

    public async Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default)
    {
        var clipboard = TopLevel?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        var version = Interlocked.Increment(ref _copyVersion);
        await clipboard.SetTextAsync(text);
        _ = ClearAfterDelayAsync(clipboard, text, version);
    }

    public async Task CopyTextAsync(string text, CancellationToken cancellationToken = default)
    {
        var clipboard = TopLevel?.Clipboard;
        if (clipboard is null)
        {
            return;
        }

        // A plain copy supersedes any pending sensitive clear: the user
        // has moved on, so the scheduled wipe must not chase new content.
        Interlocked.Increment(ref _copyVersion);
        await clipboard.SetTextAsync(text);
    }

    private async Task ClearAfterDelayAsync(IClipboard clipboard, string copiedText, int version)
    {
        try
        {
            await Task.Delay(ISecureClipboardService.SensitiveClearDelay);
            if (Volatile.Read(ref _copyVersion) != version)
            {
                return; // superseded by a newer copy
            }

            // Compare-and-clear: only wipe when the clipboard still holds
            // exactly the secret we put there.
            var current = await clipboard.TryGetTextAsync();
            if (current == copiedText)
            {
                await clipboard.ClearAsync();
            }
        }
        catch
        {
            // Clipboard housekeeping is best-effort; it must never fault
            // the vault UI.
        }
    }
}
