namespace Shiguang.Infrastructure.Options;

public sealed record StorageOptions(string DatabasePath)
{
    internal const string DefaultPackageName = "shiguang.shiguang";
    internal const string PackageSelectionFileName = "active-package";

    public bool IsPackage => Path.GetExtension(DatabasePath).Equals(".shiguang", StringComparison.OrdinalIgnoreCase);
    public string? ApplicationDirectory { get; init; }
    public string DatabaseDirectory => Path.GetDirectoryName(Path.GetFullPath(DatabasePath))!;

    /// <summary>
    /// Platform-head override for the data directory, set before the
    /// service provider is built. Android sets this to the
    /// app-specific external files directory
    /// (Android/data/com.shiguang.app/files/Shiguang) so the user can
    /// see where their data lives with a file manager; desktop leaves
    /// it null and uses LocalApplicationData/Shiguang.
    /// </summary>
    public static string? DataDirectoryOverride { get; set; }

    /// <summary>The directory for application state and pre-upgrade data.</summary>
    public string DataDirectory => ApplicationDirectory ?? DatabaseDirectory;

    /// <summary>
    /// The pre-external-storage Android location
    /// (LocalApplicationData/Shiguang inside the app-private
    /// directory). Only used as the migration source; on desktop this
    /// is also the current location.
    /// </summary>
    public static string LegacyDataDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
#if SHIGUANG_V4_CANDIDATE
            // S5 candidate builds never open the formal data
            // root: separate database, custody files and staging.
            "Shiguang-V4Test");
#else
            "Shiguang");
#endif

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

        var selection = Path.Combine(dataDirectory, PackageSelectionFileName);
        var path = File.Exists(selection)
            ? File.ReadAllText(selection)
            : DefaultPackagePath(dataDirectory);
        return new StorageOptions(path) { ApplicationDirectory = dataDirectory };
    }

    internal static string DefaultPackagePath(string applicationDirectory) =>
        Path.Combine(applicationDirectory, "DataPackage", DefaultPackageName);
}
