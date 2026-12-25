using System.Collections.ObjectModel;
using System.Net;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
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
public sealed class MobileEntryCardViewModel : ViewModelBase
{
    private const int SnippetLength = 90;

    public MobileEntryCardViewModel(TimelineEntryViewModel entry, DateOnly date)
    {
        EntryId = entry.EntryId;
        Date = date;
        SortTimestamp = entry.UpdatedAt;
        _snippet = entry.Snippet;
        NeedsSnippet = entry.NeedsSnippet;
        _title = ResolveTitle(entry.Title, entry.Snippet);
        _rawTitle = entry.Title;
        MetaText = entry.MetaText;
        DateText = UiFormat.Date(LocalizationService.Instance, date);
        FooterText = BuildFooterText(date, entry.UpdatedAt);
        IsPinned = entry.IsPinned;
        IsFavorite = entry.IsFavorite;
    }

    public MobileEntryCardViewModel(DiaryEntry entry)
    {
        EntryId = entry.Id;
        Date = entry.DiaryDate;
        SortTimestamp = entry.UpdatedAt;
        // Phase 3 B3 (§五.3): a locked encrypted row shows 「已加密」,
        // an undecryptable row shows 「无法解密」 — never a base64
        // fragment, never an empty snippet mistaken for "no content".
        // Metadata-only entry (unlock-performance fix): the body was
        // never decrypted for the list read, so there is no snippet
        // yet — NOT the 「已加密」 locked marker. The card hydrates
        // its snippet when it reaches the viewport.
        NeedsSnippet = !entry.ContentLoaded;
        _snippet = entry.DecryptionFailed
            ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.UndecryptableSnippet
            : NeedsSnippet
                ? string.Empty
                : entry.IsEncrypted && string.IsNullOrEmpty(entry.Content)
                    ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.EncryptedSnippet
                    : BuildSnippet(entry.Content);
        _title = ResolveTitle(entry.Title, _snippet);
        _rawTitle = entry.Title;
        DateText = UiFormat.Date(LocalizationService.Instance, entry.DiaryDate);
        FooterText = BuildFooterText(entry.DiaryDate, entry.UpdatedAt);
        IsPinned = entry.IsPinned;
        IsFavorite = entry.IsFavorite;

        var indicators = new List<string>();
        var localizer = LocalizationService.Instance;
        if (entry.IsPinned)
        {
            indicators.Add(localizer.GetString("Diary.Pinned"));
        }

        if (entry.IsFavorite)
        {
            indicators.Add(localizer.GetString("Diary.Editor.Favorite"));
        }

        if (!string.IsNullOrWhiteSpace(entry.Mood))
        {
            indicators.Add(UiFormat.Mood(localizer, entry.Mood));
        }

        if (!string.IsNullOrWhiteSpace(entry.Weather))
        {
            indicators.Add(UiFormat.Weather(localizer, entry.Weather));
        }

        MetaText = string.Join(" · ", indicators);
        SourceBadgeText = EntrySources.IsAi(entry.Source)
            ? localizer.GetString("Dir.SourceAiUnknown")
            : string.Empty;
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

    private string _title;
    private string _snippet;
    private readonly string? _rawTitle;

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Snippet
    {
        get => _snippet;
        private set
        {
            if (SetProperty(ref _snippet, value))
            {
                OnPropertyChanged(nameof(HasSnippet));
            }
        }
    }

    /// <summary>
    /// True until the snippet is hydrated: entries past the first
    /// screen arrive metadata-only (bodies not decrypted for the list
    /// read). The viewport hook loads just this card's body.
    /// </summary>
    public bool NeedsSnippet { get; private set; }

    internal bool SnippetRequested { get; set; }

    /// <summary>Applies a hydrated body: snippet plus title fallback, identical to the eager card.</summary>
    internal void ApplyHydratedEntry(DiaryEntry entry)
    {
        NeedsSnippet = false;
        Snippet = entry.DecryptionFailed
            ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.UndecryptableSnippet
            : entry.IsEncrypted && string.IsNullOrEmpty(entry.Content)
                ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.EncryptedSnippet
                : BuildSnippet(entry.Content);
        Title = ResolveTitle(_rawTitle, Snippet);
    }

    /// <summary>Summary text for a hydrated entry, identical to the card snippet rules.</summary>
    internal static string SnippetFor(DiaryEntry entry) =>
        entry.DecryptionFailed
            ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.UndecryptableSnippet
            : entry.IsEncrypted && string.IsNullOrEmpty(entry.Content)
                ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.EncryptedSnippet
                : BuildSnippet(entry.Content);

    internal void MarkSnippetUnavailable()
    {
        NeedsSnippet = false;
    }

    public string MetaText { get; }

    /// <summary>AI provenance badge (「AI 写入」); empty for the user's own entries.</summary>
    public string SourceBadgeText { get; } = string.Empty;

    public bool HasSourceBadge => SourceBadgeText.Length > 0;

    public bool HasMeta => MetaText.Length > 0;

    public bool HasSnippet => Snippet.Length > 0;

    public string DateText { get; }

    /// <summary>Big day number on the card's date rail ("12").</summary>
    public string DayNumberText => Date.Day.ToString();

    /// <summary>Small year-month caption under the rail's day number ("2026年7月").</summary>
    public string RailMonthText => MobileDiaryText.Month(LocalizationService.Instance, Date.Year, Date.Month);

    /// <summary>Card footer: weekday of the diary date + last-edit time ("周日 19:54").</summary>
    public string FooterText { get; }

    public bool ShowPinMarker => IsPinned;

    public bool ShowFavoriteMarker => IsFavorite;

    internal bool ThumbnailsRequested { get; set; }

    private IReadOnlyList<Bitmap> _thumbnails = [];

    public IReadOnlyList<Bitmap> Thumbnails
    {
        get => _thumbnails;
        set
        {
            if (SetProperty(ref _thumbnails, value))
            {
                OnPropertyChanged(nameof(HasThumbnails));
            }
        }
    }

    public bool HasThumbnails => Thumbnails.Count > 0;

    /// <summary>Weekday name in the current language （周日 / Sun）.</summary>
    public static string WeekdayName(DayOfWeek dayOfWeek)
    {
        return MobileDiaryText.Weekday(LocalizationService.Instance, dayOfWeek);
    }

    private static string BuildFooterText(DateOnly date, DateTimeOffset updatedAt)
    {
        return MobileDiaryText.Footer(LocalizationService.Instance, date, updatedAt);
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

        return UiFormat.Title(LocalizationService.Instance, null);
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
        DateText = UiFormat.Date(LocalizationService.Instance, date);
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
        ? MobileDiaryText.MonthWithExcerpts(LocalizationService.Instance, Year, Month, EntryCount, ExcerptCount)
        : MobileDiaryText.MonthEntries(LocalizationService.Instance, Year, Month, EntryCount);

    public ObservableCollection<MobileTimelineDayViewModel> Days { get; }
}

/// <summary>One month cell on the mobile 目录 (archive) page.</summary>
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

    public bool IsEmpty => Count == 0;

    public string MonthText => MobileDiaryText.MonthNumber(LocalizationService.Instance, Year, Month);

    public string CountText => MobileDiaryText.PieceCount(LocalizationService.Instance, Count);

    /// <summary>Cell second line: piece count, or a dash for a month with no diary.</summary>
    public string CellCountText => IsEmpty ? "—" : CountText;

    /// <summary>Single-month capsule label ("12月 · 1篇").</summary>
    public string CapsuleText => $"{MonthText} · {CountText}";

    /// <summary>First day of the month, used as the stream scroll target.</summary>
    public DateOnly MonthStart => new(Year, Month, 1);
}

/// <summary>
/// One year group on the mobile 目录 (archive) page: year header with
/// the year's total, then either a 4-column month grid (all twelve
/// months, empty ones dimmed) or — when only one month has entries —
/// a single amber capsule instead of a mostly-empty grid.
/// </summary>
public sealed class MobileArchiveYearViewModel
{
    public MobileArchiveYearViewModel(int year, IEnumerable<MobileArchiveMonthViewModel> months)
    {
        Year = year;
        var withEntries = months.Where(m => m.Count > 0).ToList();
        TotalCount = withEntries.Sum(m => m.Count);
        // Calendar order 1→12 with empty months kept as dimmed cells,
        // so the grid keeps its calendar position sense.
        Cells = new ObservableCollection<MobileArchiveMonthViewModel>(
            Enumerable.Range(1, 12).Select(month =>
                withEntries.FirstOrDefault(m => m.Month == month)
                ?? new MobileArchiveMonthViewModel(year, month, 0)));
        SingleMonth = withEntries.Count == 1 ? withEntries[0] : null;
        Months = new ObservableCollection<MobileArchiveMonthViewModel>(
            withEntries.OrderByDescending(m => m.Month));
    }

    /// <summary>Months with entries, newest first (pre-grid consumers/tests).</summary>
    public ObservableCollection<MobileArchiveMonthViewModel> Months { get; }

    public int Year { get; }

    public int TotalCount { get; }

    public string YearText => MobileDiaryText.Year(LocalizationService.Instance, Year);

    public string TotalText => string.Format(
        System.Globalization.CultureInfo.CurrentCulture,
        LocalizationService.Instance.GetString("Dir.ArchiveYearTotal"), TotalCount);

    /// <summary>All twelve month cells, January first.</summary>
    public ObservableCollection<MobileArchiveMonthViewModel> Cells { get; }

    /// <summary>The only month with entries, when the year has just one.</summary>
    public MobileArchiveMonthViewModel? SingleMonth { get; }

    public bool IsSingleMonth => SingleMonth is not null;

    public bool ShowGrid => !IsSingleMonth;
}
