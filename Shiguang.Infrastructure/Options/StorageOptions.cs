namespace Shiguang.Infrastructure.Options;

public sealed record StorageOptions(string DatabasePath)
{
    /// <summary>
    /// The one database-location formula (LocalApplicationData/Shiguang/
    /// shiguang.db), shared by the app bootstrapper and by platform-head
    /// code that must reach the same database without the DI container
    /// (the Android reminder broadcast receiver, woken by the system
    /// when the app process may have been started just for it).
    /// </summary>
    public static StorageOptions CreateDefault()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var dataDirectory = Path.Combine(appData, "Shiguang");

        return new StorageOptions(Path.Combine(dataDirectory, "shiguang.db"));
    }
}
