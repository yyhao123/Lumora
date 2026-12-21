namespace Shiguang.Infrastructure.Options;

public sealed record StorageOptions(string DatabasePath)
{
    /// <summary>
    /// Platform-head override for the data directory, set before the
    /// service provider is built. Android sets this to the
    /// app-specific external files directory
    /// (Android/data/com.shiguang.app/files/Shiguang) so the user can
    /// see where their data lives with a file manager; desktop leaves
    /// it null and uses LocalApplicationData/Shiguang. The effective
    /// directory is shown verbatim on the settings page.
    /// </summary>
    public static string? DataDirectoryOverride { get; set; }

    /// <summary>The directory holding the database and everything beside it.</summary>
    public string DataDirectory =>
        Path.GetDirectoryName(Path.GetFullPath(DatabasePath))
        ?? throw new InvalidOperationException("The Shiguang data directory could not be resolved.");

    /// <summary>
    /// The pre-external-storage Android location
    /// (LocalApplicationData/Shiguang inside the app-private
    /// directory). Only used as the migration source; on desktop this
    /// is also the current location.
    /// </summary>
    public static string LegacyDataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Shiguang");

    /// <summary>
    /// The one database-location formula, shared by the app
    /// bootstrapper and by platform-head code that must reach the
    /// same database without the DI container (the Android reminder
    /// broadcast receiver, woken by the system when the app process
    /// may have been started just for it).
    /// </summary>
    public static StorageOptions CreateDefault()
    {
        var dataDirectory = string.IsNullOrWhiteSpace(DataDirectoryOverride)
            ? LegacyDataDirectory
            : DataDirectoryOverride;

        return new StorageOptions(Path.Combine(dataDirectory, "shiguang.db"));
    }
}
