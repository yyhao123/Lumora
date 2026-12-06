using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Shiguang.Core.Platform;

namespace Shiguang.App.Services;

/// <summary>
/// Shared <see cref="IExternalLinkService"/> backed by the shell
/// TopLevel's launcher (the same registration pattern as
/// <see cref="TopLevelSecureClipboardService"/>): the launcher hands
/// URLs to the system browser and mailto: URIs to the mail app on every
/// platform head, and reports false when nothing handled the request —
/// the About page's feedback flow depends on that honesty for its
/// no-mail-app fallback.
/// </summary>
public sealed class TopLevelExternalLinkService : IExternalLinkService
{
    public static TopLevel? TopLevel { get; set; }

    public async Task<bool> OpenUrlAsync(string url, CancellationToken cancellationToken = default)
    {
        var launcher = TopLevel?.Launcher;
        if (launcher is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        try
        {
            return await launcher.LaunchUriAsync(uri);
        }
        catch
        {
            // A platform with no browser must surface as "not handled",
            // never as a crash on a link tap.
            return false;
        }
    }

    public Task<bool> ComposeEmailAsync(string to, string subject, CancellationToken cancellationToken = default)
    {
        // The recipient is the app's own support-mailbox constant (no
        // escaping needed, and an escaped %40 would only confuse some
        // mail clients); the subject is free-form, so it is escaped.
        var mailto = $"mailto:{to}?subject={Uri.EscapeDataString(subject)}";
        return OpenUrlAsync(mailto, cancellationToken);
    }
}
