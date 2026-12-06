namespace Shiguang.Core.Platform;

/// <summary>
/// Opening things outside the app: a URL in the system browser, and the
/// mail composer for the About page's feedback flow. Both report success
/// honestly — a false return means no handler exists on this device, and
/// the caller is responsible for the fallback (the feedback dialog shows
/// the support mailbox as copyable text instead of failing silently;
/// plan §3 item 5: 不许点下去没反应).
/// </summary>
public interface IExternalLinkService
{
    /// <summary>Opens an http(s) URL in the system browser. False when the platform refused.</summary>
    Task<bool> OpenUrlAsync(string url, CancellationToken cancellationToken = default);

    /// <summary>Opens the mail app with recipient and subject pre-filled (mailto:). False when no mail app is available.</summary>
    Task<bool> ComposeEmailAsync(string to, string subject, CancellationToken cancellationToken = default);
}
