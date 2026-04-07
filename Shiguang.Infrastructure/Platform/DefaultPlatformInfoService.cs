using System.Runtime.InteropServices;
using Shiguang.Core.Platform;

namespace Shiguang.Infrastructure.Platform;

public sealed class DefaultPlatformInfoService : IPlatformInfoService
{
    public string PlatformName => RuntimeInformation.OSDescription;

    public bool IsMobile => OperatingSystem.IsAndroid() || OperatingSystem.IsIOS();
}
