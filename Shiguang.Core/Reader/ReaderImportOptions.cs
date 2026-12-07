namespace Shiguang.Core.Reader;

/// <summary>Source format discriminators (stored on the book record).</summary>
public static class ReaderFormats
{
    public const string Txt = "txt";
    public const string Epub = "epub";
}

/// <summary>
/// Knobs of one pipeline run, chosen on the import confirmation screen
/// (review condition 5) and stored with the book so a reprocess
/// reproduces the same shaping unless the user changes them.
/// </summary>
public sealed record ReaderImportOptions
{
    /// <summary>
    /// Force this encoding (web name) instead of auto-detection. TXT
    /// only; set by the import screen's encoding picker and by the
    /// shelf's re-identify flow.
    /// </summary>
    public string? EncodingOverride { get; init; }

    /// <summary>
    /// Apply the hard-line-break merge paragraph strategy (review
    /// ruling 4.1: heuristic merge is the default; the import screen
    /// exposes the switch, and both positions are corpus-covered).
    /// </summary>
    public bool MergeHardLineBreaks { get; init; } = true;

    /// <summary>
    /// Pseudo-chapter threshold: a chapter (titled or not) longer than
    /// this many characters is cut at a paragraph boundary so the
    /// per-chapter cost model of the paginator cannot collapse on an
    /// untitled whole-book file (review R10). Calibrated on the corpus
    /// in B1; 30k characters is the plan's initial value.
    /// </summary>
    public int PseudoChapterThreshold { get; init; } = 30_000;

    /// <summary>
    /// The user-facing file name (without extension) a TXT book takes
    /// its title from. The pipeline itself only ever sees staged or
    /// stored paths (GUID names, "source.txt"), so the library layer
    /// passes the picked file's name through here; when null, the
    /// pipeline falls back to the path's own file name.
    /// </summary>
    public string? TitleHint { get; init; }

    public static ReaderImportOptions Default { get; } = new();
}
