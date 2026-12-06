namespace Shiguang.Core.Platform;

/// <summary>
/// Shares text through the platform's native share UI (Android share sheet).
/// The shared default implementation is inert and returns <c>false</c>;
/// platform heads register a real implementation through
/// <see cref="PlatformServiceOverrides"/> before the app is created.
/// </summary>
public interface IShareService
{
    /// <summary>Returns true when a share UI was actually presented.</summary>
    Task<bool> ShareTextAsync(string title, string text, CancellationToken cancellationToken = default);
}
