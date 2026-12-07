using System.Collections.ObjectModel;
using System.Net;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using Shiguang.Core.Entities;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One entry card in the mobile lists, modeled on eDiary's Android card
/// stream: a date rail on the left (big day number + year-month), then a
/// white card with title, snippet, up to three image thumbnails and a
/// "周X HH:mm" footer with pin / favorite markers. Built either from a
/// timeline projection (diary tab) or from a full <see cref="DiaryEntry"/>
/// (favorites tab, tag-filtered stream, review page).
/// </summary>
public sealed class MobileEntryCardViewModel
{
    private const int SnippetLength = 90;

    private static readonly string[] WeekdayNames = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    public MobileEntryCardViewModel(TimelineEntryViewModel entry, DateOnly date)
    {
        EntryId = entry.EntryId;
        Date = date;
        SortTimestamp = entry.UpdatedAt;
        Snippet = entry.Snippet;
        Title = ResolveTitle(entry.Title, entry.Snippet);
        MetaText = entry.MetaText;
        DateText = $"{date:yyyy-MM-dd}";
        FooterText = BuildFooterText(date, entry.UpdatedAt);
        IsPinned = entry.IsPinned;
        IsFavorite = entry.IsFavorite;
    }

    public MobileEntryCardViewModel(DiaryEntry entry)
    {
        EntryId = entry.Id;
        Date = entry.DiaryDate;
        SortTimestamp = entry.UpdatedAt;
        Snippet = BuildSnippet(entry.Content);
        Title = ResolveTitle(entry.Title, Snippet);
        DateText = $"{entry.DiaryDate:yyyy-MM-dd}";
        FooterText = BuildFooterText(entry.DiaryDate, entry.UpdatedAt);
        IsPinned = entry.IsPinned;
        IsFavorite = entry.IsFavorite;

        var indicators = new List<string>();
        if (entry.IsPinned)
        {
            indicators.Add("Pinned");
        }

        if (entry.IsFavorite)
        {
            indicators.Add("★ Favorite");
        }

        if (!string.IsNullOrWhiteSpace(entry.Mood))
        {
            indicators.Add(entry.Mood);
        }

        if (!string.IsNullOrWhiteSpace(entry.Weather))
        {
            indicators.Add(entry.Weather);
        }

        MetaText = string.Join(" · ", indicators);
    }

    public Guid EntryId { get; }

    /// <summary>The diary date this entry belongs to (drives the date rail and footer weekday).</summary>
    public DateOnly Date { get; }

    /// <summary>
    /// The timestamp the diary stream sorts a day's cards by (the
    /// entry's last edit). Excerpt cards sort by their creation time;
    /// the two interleave inside a day group (excerpt-diary batch).
    /// </summary>
    public DateTimeOffset SortTimestamp { get; }

    /// <summary>Current pin state, so the long-press action sheet can offer 置顶 vs 取消置顶.</summary>
    public bool IsPinned { get; }

    /// <summary>Current favorite state, so the long-press action sheet can offer 收藏 vs 取消收藏.</summary>
    public bool IsFavorite { get; }

    public string Title { get; }

    public string Snippet { get; }

    public string MetaText { get; }

    public bool HasMeta => MetaText.Length > 0;

    public bool HasSnippet => Snippet.Length > 0;

    public string DateText { get; }

    /// <summary>Big day number on the card's date rail ("12").</summary>
    public string DayNumberText => Date.Day.ToString();

    /// <summary>Small year-month caption under the rail's day number ("2026年7月").</summary>
    public string RailMonthText => $"{Date.Year}年{Date.Month}月";

    /// <summary>Card footer: weekday of the diary date + last-edit time ("周日 19:54").</summary>
    public string FooterText { get; }

    public bool ShowPinMarker => IsPinned;

    public bool ShowFavoriteMarker => IsFavorite;

    /// <summary>
    /// Up to three image thumbnails decoded from the entry's image
    /// attachments. Filled in by the shell after the card is built (the
    /// attachment lookup is async); assigned before the card is published
    /// into a bound collection.
    /// </summary>
    public IReadOnlyList<Bitmap> Thumbnails { get; set; } = [];

    public bool HasThumbnails => Thumbnails.Count > 0;

    /// <summary>Chinese weekday name （周日 … 周六） for a day of the week.</summary>
    public static string WeekdayName(DayOfWeek dayOfWeek)
    {
        return WeekdayNames[(int)dayOfWeek];
    }

    private static string BuildFooterText(DateOnly date, DateTimeOffset updatedAt)
    {
        var weekday = WeekdayNames[(int)date.DayOfWeek];
        return $"{weekday} {updatedAt.LocalDateTime:HH:mm}";
    }

    /// <summary>
    /// eDiary-style title fallback: an entry without a real title shows the
    /// first line of its text, and only a truly empty entry shows 无标题.
    /// The timeline projection substitutes "Untitled" for blank titles, so
    /// that marker is treated as blank here.
    /// </summary>
    private static string ResolveTitle(string? title, string snippet)
    {
        if (!string.IsNullOrWhiteSpace(title) && title != "Untitled")
        {
            return title;
        }

        if (!string.IsNullOrWhiteSpace(snippet))
        {
            var firstLine = snippet.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault() ?? snippet;
            return firstLine.Length <= 24 ? firstLine : firstLine[..24] + "…";
        }

        return "无标题";
    }

    private static string BuildSnippet(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        // Entry content is stored as HTML (older entries may be markdown);
        // strip tags, decode entities and collapse whitespace, mirroring the
        // timeline service's plain-text snippet.
        var text = Regex.Replace(content, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        var compact = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= SnippetLength ? compact : compact[..SnippetLength] + "…";
    }
}

/// <summary>One day group in the mobile diary stream: a date plus its entry cards.</summary>
public sealed class MobileTimelineDayViewModel
{
    public MobileTimelineDayViewModel(TimelineDayViewModel day)
        : this(day.Date, day.Entries.Select(entry => new MobileEntryCardViewModel(entry, day.Date)))
    {
    }

    public MobileTimelineDayViewModel(DateOnly date, IEnumerable<MobileEntryCardViewModel> entries)
        : this(date, entries, [])
    {
    }

    public MobileTimelineDayViewModel(
        DateOnly date,
        IEnumerable<MobileEntryCardViewModel> entries,
        IEnumerable<MobileExcerptCardViewModel> excerpts)
    {
        Date = date;
        DateText = $"{date:yyyy-MM-dd}";
        Entries = new ObservableCollection<MobileEntryCardViewModel>(entries);
        Excerpts = new ObservableCollection<MobileExcerptCardViewModel>(excerpts);

        // The stream renders ONE interleaved list: entry cards and
        // excerpt cards merged by timestamp, newest first (entries by
        // last edit, excerpts by creation — excerpt-diary batch). The
        // typed collections stay for counting and thumbnail loading.
        Items = new ObservableCollection<object>(
            Entries.Cast<object>()
                .Concat(Excerpts)
                .OrderByDescending(item => item switch
                {
                    MobileEntryCardViewModel card => card.SortTimestamp,
                    MobileExcerptCardViewModel excerpt => excerpt.SortTimestamp,
                    _ => DateTimeOffset.MinValue,
                }));
    }

    public DateOnly Date { get; }

    public string DateText { get; }

    public ObservableCollection<MobileEntryCardViewModel> Entries { get; }

    /// <summary>The day's excerpt cards （书摘）, in stream order.</summary>
    public ObservableCollection<MobileExcerptCardViewModel> Excerpts { get; }

    /// <summary>Entries and excerpts interleaved by timestamp, newest first — what the stream binds.</summary>
    public ObservableCollection<object> Items { get; }
}

/// <summary>
/// One month group in the mobile diary stream (eDiary layout): a centered
/// "2026年7月（3篇）" header followed by the month's day groups, newest first.
/// </summary>
public sealed class MobileTimelineMonthViewModel
{
    public MobileTimelineMonthViewModel(int year, int month, IEnumerable<MobileTimelineDayViewModel> days)
    {
        Year = year;
        Month = month;
        Days = new ObservableCollection<MobileTimelineDayViewModel>(days);
        EntryCount = Days.Sum(day => day.Entries.Count);
        ExcerptCount = Days.Sum(day => day.Excerpts.Count);
    }

    public int Year { get; }

    public int Month { get; }

    /// <summary>Diary entries only — excerpts never count as 篇 (user ruling: statistics stay diary-only).</summary>
    public int EntryCount { get; }

    /// <summary>Excerpt cards in this month, counted separately and shown alongside （条）, never merged into 篇.</summary>
    public int ExcerptCount { get; }

    public string HeaderText => ExcerptCount > 0
        ? $"{Year}年{Month}月（{EntryCount}篇 · {ExcerptCount}条书摘）"
        : $"{Year}年{Month}月（{EntryCount}篇）";

    public ObservableCollection<MobileTimelineDayViewModel> Days { get; }
}

/// <summary>One month row on the mobile 目录 (archive) page.</summary>
public sealed class MobileArchiveMonthViewModel
{
    public MobileArchiveMonthViewModel(int year, int month, int count)
    {
        Year = year;
        Month = month;
        Count = count;
    }

    public int Year { get; }

    public int Month { get; }

    public int Count { get; }

    public string MonthText => $"{Month}月";

    public string CountText => $"{Count}篇";

    /// <summary>First day of the month, used as the stream scroll target.</summary>
    public DateOnly MonthStart => new(Year, Month, 1);
}

/// <summary>One year group on the mobile 目录 (archive) page: year header + its month rows.</summary>
public sealed class MobileArchiveYearViewModel
{
    public MobileArchiveYearViewModel(int year, IEnumerable<MobileArchiveMonthViewModel> months)
    {
        Year = year;
        Months = new ObservableCollection<MobileArchiveMonthViewModel>(months);
    }

    public int Year { get; }

    public string YearText => $"{Year}年";

    public ObservableCollection<MobileArchiveMonthViewModel> Months { get; }
}
