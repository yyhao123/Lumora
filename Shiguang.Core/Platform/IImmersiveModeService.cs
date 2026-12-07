namespace Shiguang.Core.Platform;

/// <summary>
/// Full-screen immersion for the reading page (design §6.4): on
/// Android, hide the status bar only — the navigation (gesture)
/// bar stays visible per <see cref="ImmersiveBarsPolicy"/>, so
/// the native back gesture keeps working while reading; on
/// desktop, toggle the host window full screen (the shared
/// default implements that against the classic desktop
/// lifetime). Single-view platforms without an override simply
/// stay as they are. Best-effort: never throws.
/// </summary>
public interface IImmersiveModeService
{
    void SetImmersive(bool immersive);
}
