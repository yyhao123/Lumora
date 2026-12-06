using System;
using Android.App;
using Android.Content.PM;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android <see cref="IAppVersionService"/>: the display version is the
/// package's versionName — the same string Android's own app settings
/// show — read from the package manager at runtime. It traces back to
/// <c>ApplicationDisplayVersion</c>, which binds to the single
/// <c>&lt;Version&gt;</c> source in Directory.Build.props. Any failure
/// falls back to the app-domain assembly version rather than throwing:
/// the About page must never be the thing that breaks.
/// </summary>
public sealed class AndroidAppVersionService : IAppVersionService
{
    private readonly Lazy<string> _displayVersion;

    public AndroidAppVersionService()
    {
        _displayVersion = new Lazy<string>(ReadPackageVersion);
    }

    public string DisplayVersion => _displayVersion.Value;

    private static string ReadPackageVersion()
    {
        try
        {
            var context = Application.Context;
            var packageName = context.PackageName;
            if (packageName is not null)
            {
#pragma warning disable CA1416, CS0618 // versionName read is supported on every targeted API level
                var info = context.PackageManager?.GetPackageInfo(packageName, 0);
#pragma warning restore CA1416, CS0618
                if (!string.IsNullOrWhiteSpace(info?.VersionName))
                {
                    return info.VersionName;
                }
            }
        }
        catch
        {
            // Fall through to the assembly fallback below.
        }

        return typeof(AndroidAppVersionService).Assembly.GetName().Version?.ToString(3) ?? "—";
    }
}
