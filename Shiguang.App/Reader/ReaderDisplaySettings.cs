using Shiguang.Core.Reader.Layout;

namespace Shiguang.App.Reader;

/// <summary>Three-tier spacing choice from the settings panel (initiation addendum 1).</summary>
public enum ReaderSpacingTier
{
    Compact = 0,
    Comfortable = 1,
    Relaxed = 2,
}

/// <summary>Page-turn presentation modes (initiation addendum 1; simulation turning is excluded by the user's ruling).</summary>
public enum ReaderPageMode
{
    Slide = 0,
    Scroll = 1,
    None = 2,
}

/// <summary>
/// The reading display settings as the panel edits them, and their
/// mapping onto the engine's metric parameters (design §7.1). Font
/// size is a plain number here (stepped by the panel); the three
/// spacing groups are tiers whose metric values are single-sourced
/// in this file — the tiers ARE the product decision, the numbers
/// are its current calibration.
/// </summary>
public sealed record ReaderDisplaySettings
{
    public const double MinFontSize = 12;
    public const double MaxFontSize = 32;
    public const double DefaultFontSize = 18;

    public double FontSize { get; init; } = DefaultFontSize;
    public ReaderSpacingTier LineSpacingTier { get; init; } = ReaderSpacingTier.Comfortable;
    public ReaderSpacingTier ParagraphSpacingTier { get; init; } = ReaderSpacingTier.Comfortable;
    public ReaderSpacingTier MarginTier { get; init; } = ReaderSpacingTier.Comfortable;

    public ReaderLayoutSettings ToLayoutSettings() => new(
        FontSize: FontSize,
        LineHeightMultiplier: LineSpacingTier switch
        {
            ReaderSpacingTier.Compact => 1.45,
            ReaderSpacingTier.Relaxed => 1.95,
            _ => 1.7,
        },
        ParagraphSpacing: ParagraphSpacingTier switch
        {
            ReaderSpacingTier.Compact => 4,
            ReaderSpacingTier.Relaxed => 18,
            _ => 10,
        },
        MarginLeft: MarginTier switch
        {
            ReaderSpacingTier.Compact => 12,
            ReaderSpacingTier.Relaxed => 32,
            _ => 20,
        },
        MarginRight: MarginTier switch
        {
            ReaderSpacingTier.Compact => 12,
            ReaderSpacingTier.Relaxed => 32,
            _ => 20,
        },
        MarginTop: MarginTier switch
        {
            ReaderSpacingTier.Compact => 14,
            ReaderSpacingTier.Relaxed => 36,
            _ => 24,
        },
        MarginBottom: MarginTier switch
        {
            ReaderSpacingTier.Compact => 14,
            ReaderSpacingTier.Relaxed => 36,
            _ => 24,
        });

    public static string TierName(ReaderSpacingTier tier) => tier switch
    {
        ReaderSpacingTier.Compact => "紧凑",
        ReaderSpacingTier.Relaxed => "宽松",
        _ => "适中",
    };

    public static string PageModeName(ReaderPageMode mode) => mode switch
    {
        ReaderPageMode.Scroll => "上下滚动",
        ReaderPageMode.None => "无动画",
        _ => "平移",
    };
}
