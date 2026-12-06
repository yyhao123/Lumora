using System.Reflection;
using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Shared <see cref="IAppVersionService"/> reading the version from an
/// assembly's informational version (which MSBuild stamps from the
/// single <c>&lt;Version&gt;</c> source in Directory.Build.props). The
/// bootstrapper passes the app assembly; a "+commit" metadata suffix, if
/// a build ever adds one, is stripped — the About page shows the release
/// version, not build provenance.
/// </summary>
public sealed class AssemblyAppVersionService : IAppVersionService
{
    private readonly Assembly _assembly;

    public AssemblyAppVersionService(Assembly assembly)
    {
        _assembly = assembly;
    }

    public string DisplayVersion
    {
        get
        {
            var informational = _assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                var plus = informational.IndexOf('+');
                return (plus >= 0 ? informational[..plus] : informational).Trim();
            }

            return _assembly.GetName().Version?.ToString(3) ?? "—";
        }
    }
}
