namespace Shiguang.App.Diagnostics;

/// <summary>
/// Platform hook for diagnostic logging. A platform head (Android/iOS) may
/// set <see cref="DirectoryOverride"/> very early — before the Avalonia app
/// is created — to redirect the diagnostic logs to a user-retrievable
/// location, e.g. the Android app-specific external files directory
/// (Android/data/com.shiguang.app/files), which the user can read with a
/// file manager or over USB. When no override is set, logs fall back to
/// LocalApplicationData/Shiguang/logs.
/// </summary>
public static class PlatformLog
{
    public static string? DirectoryOverride { get; set; }
}
