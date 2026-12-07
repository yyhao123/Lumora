using Avalonia.Media;

namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// The metric identity of a layout: settings + viewport + typeface
/// family (design §2.1). It is the cache key's metric part. Theme is
/// NOT part of it (review ruling 5): a theme switch rebuilds the
/// drawable objects under the same fingerprint and never recomputes a
/// landing position.
/// </summary>
public sealed record LayoutFingerprint(
    ReaderLayoutSettings Settings,
    double ViewportWidth,
    double ViewportHeight,
    string TypefaceFamily)
{
    public static LayoutFingerprint Capture(ReaderLayoutSettings settings, double viewportWidth, double viewportHeight) =>
        new(settings, viewportWidth, viewportHeight, Typeface.Default.FontFamily.Name);

    /// <summary>Line width available to text: viewport minus the horizontal margins.</summary>
    public double TextWidth => Math.Max(40, ViewportWidth - Settings.MarginLeft - Settings.MarginRight);

    /// <summary>
    /// Usable page height for the fill criterion (design §2.4, review
    /// P2, verbatim): control height − MarginTop − MarginBottom, the
    /// SAME margin values the renderer adds to its draw origin
    /// (MarginTop + line.Y). Never the full control height.
    /// </summary>
    public double UsableHeight => Math.Max(40, ViewportHeight - Settings.MarginTop - Settings.MarginBottom);
}
