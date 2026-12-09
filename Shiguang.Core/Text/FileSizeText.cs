using System.Globalization;

namespace Shiguang.Core.Text;

/// <summary>
/// Human-readable file sizes for attachment cards and messages
/// (e.g. <c>1.2 MB</c>). One shared formatter so the size baked into
/// a stored card matches what dialogs and status messages show.
/// </summary>
public static class FileSizeText
{
    public static string Format(long bytes)
    {
        if (bytes < 0)
        {
            bytes = 0;
        }

        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
            : string.Create(CultureInfo.InvariantCulture, $"{value:0.0} {units[unit]}");
    }
}
