namespace Shiguang.Core.Reader;

/// <summary>
/// The versioned text pipeline (spike review condition 1). Every book's
/// normalized text is produced by exactly one pipeline run, in the
/// fixed order: decode → normalize (line endings + paragraph strategy)
/// → purify → chapter scan/index → chapter texts on disk. Anchors,
/// bookmarks, progress (and any future full-text search) are only ever
/// expressed against this normalized text — there is no second text
/// representation anywhere in the system.
///
/// <see cref="CurrentVersion"/> folds the three rule sets that shape
/// the text (normalization, paragraph strategy, purification) into ONE
/// version number, stored per book. The fold is COMPUTED from the
/// three stage versions (see <see cref="ComposeVersion"/>), never a
/// hand-maintained constant, so bumping any stage bumps the stored
/// version mechanically — a stage bump that forgets the fold is
/// impossible by construction. Books imported earlier keep their
/// stored version and are only re-run when the user explicitly
/// reprocesses them, at which point anchors relocate by title →
/// excerpt → chapter start. Applying an old offset to new text
/// directly is forbidden by design.
/// </summary>
public static class TextPipeline
{
    /// <summary>Version of the normalization rules (line endings, whitespace handling).</summary>
    public const int NormalizationVersion = 1;

    /// <summary>Version of the paragraph strategy (hard-line-break merge heuristic).</summary>
    public const int ParagraphStrategyVersion = 1;

    /// <summary>Version of the purification rule set (currently the minimal set below).</summary>
    public const int PurificationVersion = 1;

    /// <summary>
    /// Folds the three stage versions into the single stored pipeline
    /// version. Positional encoding over (stage − 1) so the all-v1
    /// composition is 1, the value books imported before this fold
    /// existed already carry. Each stage version must stay below 100.
    /// </summary>
    public static int ComposeVersion(int normalizationVersion, int paragraphStrategyVersion, int purificationVersion) =>
        (normalizationVersion - 1) * 10_000
        + (paragraphStrategyVersion - 1) * 100
        + purificationVersion;

    /// <summary>The single pipeline version stored with each book.</summary>
    public static int CurrentVersion => ComposeVersion(NormalizationVersion, ParagraphStrategyVersion, PurificationVersion);
}

/// <summary>
/// The purification stage. Deliberately a hook with a minimal rule set
/// in the MVP (the plan fixes the pipeline STAGE and its version in B1;
/// user-defined replacement rules are an enhancement batch). Rules run
/// once, at import time, over the normalized chapter text — runtime
/// (reading-time) replacement is excluded by the review's anchor
/// ruling, because it would force every anchor through a bidirectional
/// offset map.
/// </summary>
public static class ReaderTextPurifier
{
    public static string Purify(string normalizedChapterText)
    {
        // Minimal v1 set: trim the chapter's outer whitespace. Paragraph
        // separation is already canonical (single '\n' between
        // paragraphs) by the time text reaches this stage, and blank
        // paragraphs never survive normalization.
        return normalizedChapterText.Trim();
    }
}
