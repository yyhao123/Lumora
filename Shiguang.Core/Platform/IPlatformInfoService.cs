namespace Shiguang.Core.Platform;

public interface IPlatformInfoService
{
    string PlatformName { get; }

    bool IsMobile { get; }
}
