namespace Shiguang.Android;

/// <summary>
/// The FileProvider authority shared by the manifest declaration and
/// the services that mint <c>content://</c> URIs. Must match
/// <c>android:authorities</c> in the manifest exactly.
/// </summary>
internal static class AndroidFileProviders
{
#if SHIGUANG_V4_CANDIDATE
    public const string Authority = "com.shiguang.app.v4test.fileprovider";
#else
    public const string Authority = "com.shiguang.app.fileprovider";
#endif
}
