namespace Shiguang.Core.Platform;

/// <summary>
/// Clipboard access for vault secrets. Copying a password is the MVP's
/// substitute for autofill (plan doc §3.6), so it carries the safety
/// rails autofill would have had: a sensitive copy is automatically
/// cleared after <see cref="SensitiveClearDelay"/> — and only when the
/// clipboard still holds exactly what was copied, never wiping something
/// the user copied afterwards. Platform heads may additionally mark the
/// clip as sensitive at the OS level (Android's
/// <c>EXTRA_IS_SENSITIVE</c>) so clipboard previews do not leak it.
/// </summary>
public interface ISecureClipboardService
{
    /// <summary>How long a copied secret stays on the clipboard before the compare-and-clear fires.</summary>
    public static readonly TimeSpan SensitiveClearDelay = TimeSpan.FromSeconds(30);

    /// <summary>Copies a secret and schedules its automatic clearing.</summary>
    Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Copies non-secret text (usernames, URLs): no sensitive marking, no auto-clear.</summary>
    Task CopyTextAsync(string text, CancellationToken cancellationToken = default);
}
