namespace Shiguang.Core.Platform;

/// <summary>
/// The app's display version, read at runtime from the platform's own
/// version record — the About page must never carry a hand-written
/// version string (plan §2). Android's implementation reads the package
/// info (the versionName the store and the system settings show); the
/// shared default reads the app assembly's informational version. Both
/// trace back to the single version source in Directory.Build.props.
/// </summary>
public interface IAppVersionService
{
    /// <summary>Version as the user should see it, four-segment, e.g. "1.0.0.0" (no "v" prefix; formatting is the view's job).</summary>
    string DisplayVersion { get; }
}
