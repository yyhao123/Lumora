using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Reader;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One bookshelf row. The cover is a generated text cover (title's
/// first character on the theme surface) until 沈清和's cover design
/// lands in B3 — real cover art extraction is out of scope (plan D4).
/// </summary>
public sealed class ReaderBookItemViewModel
{
    public ReaderBookItemViewModel(ReaderBookRecord book, double? progressFraction)
    {
        Book = book;
        ProgressFraction = progressFraction;
    }

    public ReaderBookRecord Book { get; }

    public Guid Id => Book.Id;

    public string Title => Book.Title;

    public string Author => Book.Author;

    public bool HasAuthor => !string.IsNullOrWhiteSpace(Book.Author);

    public string CoverGlyph => Book.Title.Length > 0
        ? Book.Title[..1]
        : LocalizationService.Instance.GetString("Reader.Cover.Fallback");

    public string FormatLabel => Book.Format == ReaderFormats.Epub ? "EPUB" : "TXT";

    /// <summary>Reading position as a 0–1 fraction, null when never opened.</summary>
    public double? ProgressFraction { get; }

    public string ProgressText => ProgressFraction is { } fraction
        ? LocalizationService.Instance.GetFormatString("Reader.Progress.Read", (int)Math.Round(fraction * 100))
        : LocalizationService.Instance.GetString("Reader.Progress.Unread");

    public string MetaLine => LocalizationService.Instance.GetFormatString(
        "Reader.Meta.Line", FormatLabel, Book.ChapterCount, FormatCharCount(Book.TotalChars));

    public string DetailMetaLine
    {
        get
        {
            var localizer = LocalizationService.Instance;
            var encoding = Book.Format == ReaderFormats.Txt && Book.EncodingName is not null
                ? " · " + localizer.GetFormatString("Reader.Meta.Encoding", DisplayEncoding(Book.EncodingName))
                : string.Empty;
            var toc = Book.TocEntryCount is > 0
                ? " · " + localizer.GetFormatString("Reader.Meta.Toc", Book.TocMatchedCount ?? 0, Book.TocEntryCount)
                : string.Empty;
            var pipeline = " · " + localizer.GetFormatString("Reader.Meta.Pipeline", Book.TextPipelineVersion);
            return $"{MetaLine}{encoding}{toc}{pipeline}";
        }
    }

    public bool HasDamageWarning => !Book.TilingExact;

    public static string DisplayEncoding(string webName)
    {
        return webName.ToLowerInvariant() switch
        {
            "utf-8" => "UTF-8",
            "gbk" or "gb2312" or "gb18030" => "GBK",
            "utf-16" or "utf-16le" or "unicode" => "UTF-16",
            "utf-16be" => "UTF-16 BE",
            "big5" => "Big5",
            var other => other.ToUpperInvariant(),
        };
    }

    private static string FormatCharCount(long chars)
    {
        var localizer = LocalizationService.Instance;
        return chars >= 10_000
            ? localizer.GetFormatString("Reader.Chars.Wan", chars / 10_000d)
            : localizer.GetFormatString("Reader.Chars", chars);
    }
}
