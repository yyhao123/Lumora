namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// Metric layout parameters for one pagination pass (design §2.1).
/// Theme colors deliberately do NOT live here: the metric fingerprint
/// is settings + viewport + typeface, and ink is injected separately
/// at layout-construction time (design §7.2 — the brush never
/// participates in measurement; the two-ink line-table determinism
/// test pins that).
/// </summary>
public sealed record ReaderLayoutSettings(
    double FontSize = 18,
    double LineHeightMultiplier = 1.7,
    double ParagraphSpacing = 10,
    double MarginLeft = 20,
    double MarginRight = 20,
    double MarginTop = 24,
    double MarginBottom = 24)
{
    /// <summary>
    /// The nominal line height handed to <c>TextLayout</c> as an INPUT
    /// parameter. It appears in no accounting: every cost, fill
    /// decision and draw position reads the measured
    /// <c>TextLine.Height</c> instead (design §2.2 item 1).
    /// </summary>
    public double NominalLineHeight => FontSize * LineHeightMultiplier;
}
