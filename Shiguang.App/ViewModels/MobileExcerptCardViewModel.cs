using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Entities;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One excerpt （书摘） card in the mobile diary stream (excerpt-diary
/// batch): the same shell as an entry card — date rail, card body,
/// "周X HH:mm" footer — with an excerpt core: a source line
/// （《书名》 · 章名） with an amber 书摘 badge, the quoted text in
/// quote styling, and a one-line note preview when the user has
/// annotated it. Excerpts are their own entity (evaluation route a):
/// the card wraps the <see cref="ReaderExcerptRecord"/> itself, so
/// the detail page and the jump coordination never re-query by id.
/// </summary>
public sealed class MobileExcerptCardViewModel
{
    private const int QuoteLength = 90;
    private const int NotePreviewLength = 40;

    public MobileExcerptCardViewModel(ReaderExcerptRecord excerpt)
    {
        Excerpt = excerpt;
        Date = DateOnly.FromDateTime(excerpt.CreatedAt.LocalDateTime);
        SortTimestamp = excerpt.CreatedAt;
        QuoteText = BuildQuoteText(excerpt.Text);
        NotePreview = BuildNotePreview(excerpt.Note);
        FooterText = MobileDiaryText.Footer(LocalizationService.Instance, Date, excerpt.CreatedAt);
    }

    /// <summary>The excerpt record this card renders (also the detail page's and the jump's input).</summary>
    public ReaderExcerptRecord Excerpt { get; }

    public Guid ExcerptId => Excerpt.Id;

    /// <summary>The excerpt's local calendar day （摘录日） — its date in the stream, rail and grouping.</summary>
    public DateOnly Date { get; }

    /// <summary>Creation time; the stream interleaves a day's cards by this against entries' last-edit time.</summary>
    public DateTimeOffset SortTimestamp { get; }

    /// <summary>
    /// Source line: 《书名》 · 章名. The title is the excerpt's stored
    /// snapshot; an empty snapshot (pre-v8 excerpt whose book was
    /// already gone at migration) renders as 《佚名》.
    /// </summary>
    public string SourceText
    {
        get
        {
            var localizer = LocalizationService.Instance;
            var title = string.IsNullOrWhiteSpace(Excerpt.BookTitle)
                ? localizer.GetString("Mobile.Excerpt.UnknownBook")
                : Excerpt.BookTitle.Trim();
            return string.IsNullOrWhiteSpace(Excerpt.ChapterTitle)
                ? localizer.GetFormatString("Mobile.Excerpt.TitleOnly", title)
                : localizer.GetFormatString("Mobile.Excerpt.Chapter", title, Excerpt.ChapterTitle.Trim());
        }
    }

    /// <summary>The quoted snapshot, whitespace-collapsed and truncated like an entry snippet.</summary>
    public string QuoteText { get; }

    public bool HasQuote => QuoteText.Length > 0;

    /// <summary>One-line preview of the user's note, or empty when unannotated.</summary>
    public string NotePreview { get; }

    public bool HasNote => NotePreview.Length > 0;

    public string NotePreviewText => LocalizationService.Instance.GetFormatString("Mobile.Excerpt.Note", NotePreview);

    /// <summary>True when the source book still exists; false greys the card's jump affordance semantics.</summary>
    public bool BookExists => Excerpt.BookExists;

    /// <summary>Big day number on the card's date rail ("12").</summary>
    public string DayNumberText => Date.Day.ToString();

    /// <summary>Small year-month caption under the rail's day number ("2026年7月").</summary>
    public string RailMonthText => MobileDiaryText.Month(LocalizationService.Instance, Date.Year, Date.Month);

    /// <summary>Card footer: weekday of the excerpt day + creation time ("周日 19:54").</summary>
    public string FooterText { get; }

    private static string BuildQuoteText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var compact = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= QuoteLength ? compact : compact[..QuoteLength] + "…";
    }

    private static string BuildNotePreview(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return string.Empty;
        }

        var firstLine = note.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;
        return firstLine.Length <= NotePreviewLength ? firstLine : firstLine[..NotePreviewLength] + "…";
    }
}

/// <summary>
/// Pure merge logic for the diary stream (excerpt-diary batch):
/// diary day groups plus the cross-book excerpt list become one
/// day-group list. Excerpts join the day of their creation
/// （摘录日）, days sort newest first, and a day that has only
/// excerpts still appears. Kept static and side-effect free so the
/// interleaving is unit-testable without the shell.
/// </summary>
public static class DiaryStreamMerger
{
    /// <summary>
    /// Merges excerpt records into diary day groups. Diary days keep
    /// their entry cards untouched; each day gains the excerpt cards
    /// created on it, and excerpt-only days are created. The result
    /// is newest-day first.
    /// </summary>
    public static List<MobileTimelineDayViewModel> Merge(
        IEnumerable<MobileTimelineDayViewModel> diaryDays,
        IEnumerable<ReaderExcerptRecord> excerpts)
    {
        var excerptsByDate = excerpts
            .GroupBy(excerpt => DateOnly.FromDateTime(excerpt.CreatedAt.LocalDateTime))
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(excerpt => excerpt.CreatedAt)
                    .Select(excerpt => new MobileExcerptCardViewModel(excerpt))
                    .ToList());

        var merged = new List<MobileTimelineDayViewModel>();
        var covered = new HashSet<DateOnly>();
        foreach (var day in diaryDays)
        {
            covered.Add(day.Date);
            merged.Add(excerptsByDate.TryGetValue(day.Date, out var dayExcerpts)
                ? new MobileTimelineDayViewModel(day.Date, day.Entries, dayExcerpts)
                : day);
        }

        foreach (var (date, dayExcerpts) in excerptsByDate)
        {
            if (!covered.Contains(date))
            {
                merged.Add(new MobileTimelineDayViewModel(date, [], dayExcerpts));
            }
        }

        return merged.OrderByDescending(day => day.Date).ToList();
    }
}
