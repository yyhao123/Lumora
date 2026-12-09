using Shiguang.Core.Entities;

namespace Shiguang.Core.Reader;

/// <summary>
/// Facade over the two format pipelines: dispatches on the file
/// extension, runs the versioned text pipeline (see
/// <see cref="TextPipeline"/>) and streams finished chapters to the
/// sink. Callers (the library service) persist chapters as they
/// arrive; analysis runs use a counting sink and discard the texts.
/// </summary>
public static class ReaderBookPipeline
{
    public static string FormatFromFileName(string fileName)
    {
        var extension = Path.GetExtension(fileName);
        if (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return ReaderFormats.Txt;
        }

        if (extension.Equals(".epub", StringComparison.OrdinalIgnoreCase))
        {
            return ReaderFormats.Epub;
        }

        throw ReaderImportException.ForKey(ReaderUserText.Unsupported);
    }

    public static async Task<ReaderPipelineResult> RunAsync(
        string path,
        ReaderImportOptions options,
        Action<ReaderChapterDraft> sink,
        CancellationToken cancellationToken = default)
    {
        var format = FormatFromFileName(path);
        var rules = ChapterHeadingRules.Default;
        return format == ReaderFormats.Txt
            ? RunTxt(path, options, rules, sink)
            : await RunEpubAsync(path, options, rules, sink, cancellationToken).ConfigureAwait(false);
    }

    private static ReaderPipelineResult RunTxt(
        string path, ReaderImportOptions options, ChapterHeadingRules rules, Action<ReaderChapterDraft> sink)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1 << 16, FileOptions.SequentialScan);
        var resolved = TxtEncodingDetector.Resolve(stream, options.EncodingOverride);
        var result = TxtBookScanner.Scan(
            stream, stream.Length, resolved.Encoding, resolved.BomLength, options, rules, sink);

        // A TXT carries no metadata block; the file name (without
        // extension) is the title, as in every local reader. The
        // library passes the picked file's name as the hint because
        // the path here is a staged/stored name, not the user's.
        var title = string.IsNullOrWhiteSpace(options.TitleHint)
            ? Path.GetFileNameWithoutExtension(path)
            : options.TitleHint;
        return new ReaderPipelineResult(
            ReaderFormats.Txt,
            title,
            string.Empty,
            resolved.WebName,
            result.TotalChars,
            result.ChapterCount,
            result.TilingExact,
            null,
            null,
            result.Warnings);
    }

    private static async Task<ReaderPipelineResult> RunEpubAsync(
        string path,
        ReaderImportOptions options,
        ChapterHeadingRules rules,
        Action<ReaderChapterDraft> sink,
        CancellationToken cancellationToken)
    {
        var result = await EpubBookExtractor.ExtractAsync(path, options, rules, sink, cancellationToken)
            .ConfigureAwait(false);
        return new ReaderPipelineResult(
            ReaderFormats.Epub,
            result.Title,
            result.Author,
            null,
            result.TotalChars,
            result.ChapterCount,
            true,
            result.TocEntryCount,
            result.TocMatchedCount,
            result.Warnings);
    }
}

/// <summary>
/// Splits a chapter's raw image references into decorative vs.
/// substantive, book-wide. Calibration (sample archive, 《黎明之剑》):
/// decorative headers/dividers are referenced from nearly every
/// chapter (970 / ~375×4 references in a 1,612-chapter book), real
/// illustrations once or twice. A reference count of
/// <see cref="DecorativeReferenceThreshold"/> sits far from both
/// clusters; anything referenced at least that often across the whole
/// book is furniture, not content.
/// </summary>
public static class ReaderImageClassifier
{
    public const int DecorativeReferenceThreshold = 10;

    public static bool IsDecorative(int bookWideReferenceCount)
    {
        return bookWideReferenceCount >= DecorativeReferenceThreshold;
    }

    /// <summary>Counts references per image path across all chapter drafts of a run.</summary>
    public static Dictionary<string, int> AggregateBookWideRefs(IEnumerable<ReaderChapterDraft> drafts)
    {
        ArgumentNullException.ThrowIfNull(drafts);
        return AggregateBookWideRefs(drafts.Select(ReaderChapterMetadata.FromDraft));
    }

    /// <summary>Counts references per image path across all retained chapter metadata of a run.</summary>
    public static Dictionary<string, int> AggregateBookWideRefs(IEnumerable<ReaderChapterMetadata> chapters)
    {
        ArgumentNullException.ThrowIfNull(chapters);
        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var chapter in chapters)
        {
            foreach (var (path, count) in chapter.ImageRefs)
            {
                totals[path] = totals.GetValueOrDefault(path) + count;
            }
        }

        return totals;
    }

    /// <summary>References in one chapter that point at non-decorative images.</summary>
    public static int SubstantiveCount(ReaderChapterDraft draft, IReadOnlyDictionary<string, int> bookWideRefs)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return SubstantiveCount(ReaderChapterMetadata.FromDraft(draft), bookWideRefs);
    }

    /// <summary>References in one chapter that point at non-decorative images.</summary>
    public static int SubstantiveCount(ReaderChapterMetadata chapter, IReadOnlyDictionary<string, int> bookWideRefs)
    {
        ArgumentNullException.ThrowIfNull(chapter);
        ArgumentNullException.ThrowIfNull(bookWideRefs);
        var substantive = 0;
        foreach (var (path, count) in chapter.ImageRefs)
        {
            if (!IsDecorative(bookWideRefs.GetValueOrDefault(path)))
            {
                substantive += count;
            }
        }

        return substantive;
    }
}
